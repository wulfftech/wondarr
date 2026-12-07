using System.Diagnostics;
using Wondarr.Sources.Slskd;
using Wondarr.Testing;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.Core;
using Xunit;

namespace Wondarr.Sources.Tests.Slskd;

/// <summary>
/// The runner's contract is as much about what it leaves behind as about what it returns: whatever
/// happens, the search is deleted from slskd and the budget's slot is handed back.
/// </summary>
public class SlskdSearchRunnerTests
{
    private const string SearchText = "daft punk get lucky";

    private static readonly DateTimeOffset Start = new(2026, 9, 29, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(500);

    [Fact]
    public async Task Reads_the_responses_once_and_deletes_the_search()
    {
        var time = new TrackingTimeProvider(Start);
        var api = Substitute.For<ISlskdSearchApi>();
        var budget = new RecordingBudget();
        using var provider = Provider(api);

        api.StartAsync(Arg.Any<SlskdSearchRequest>(), Arg.Any<CancellationToken>()).Returns(InProgress());
        api.GetAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Complete());
        api.GetResponsesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([Response()]);
        RecordsDelete(api, budget);

        var result = await RunAsync(time, Runner(provider, time, budget), budget);

        result.SearchText.Should().Be(SearchText);
        result.FinalState.Should().Be("Completed, ResponseLimitReached");
        result.StoppedByWallClock.Should().BeFalse();
        result.Responses.Should().ContainSingle();
        // Measured on the fake clock: it only moves once the runner waits on its poll delay, so the
        // search took exactly one poll step however loaded the machine is.
        result.Elapsed.Should().Be(Poll);

        await api.Received(1).GetResponsesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await api.Received(1).DeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await api.DidNotReceive().StopAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());

        // The search is gone before the slot is handed back.
        budget.Events.Should().Equal("acquire", "delete", "release");
    }

    [Fact]
    public async Task Stops_a_search_the_wall_clock_ran_out_on_and_still_deletes_it()
    {
        var time = new TrackingTimeProvider(Start);
        var api = Substitute.For<ISlskdSearchApi>();
        var budget = new RecordingBudget();
        using var provider = Provider(api);

        var stopped = false;

        api.StartAsync(Arg.Any<SlskdSearchRequest>(), Arg.Any<CancellationToken>()).Returns(InProgress());
        api.GetAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ => stopped ? Complete() : InProgress());
        api.StopAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                stopped = true;
                return Task.CompletedTask;
            });
        api.GetResponsesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([Response()]);
        RecordsDelete(api, budget);

        // The clock goes exactly to the wall-clock deadline and no further: nothing after the stop waits on
        // time, so the run then finishes on its own. Driving it with RunAsync (which keeps advancing until
        // the run completes) raced the runner's cancellation continuation on a loaded thread pool and
        // measured 30.5 s in full parallel suite runs.
        var run = Runner(provider, time, budget).RunAsync(SearchText, CancellationToken.None);
        await AdvanceToAsync(time, Start + TimeSpan.FromSeconds(new SoulseekOptions().Search.WallClockSeconds), run);
        var result = await run.WaitAsync(TimeSpan.FromSeconds(30));

        result.StoppedByWallClock.Should().BeTrue();
        result.FinalState.Should().Be("Completed, ResponseLimitReached");
        result.Responses.Should().ContainSingle();

        // The wall clock, not the network, ended this one.
        result.Elapsed.Should().Be(TimeSpan.FromSeconds(30));

        await api.Received(1).StopAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await api.Received(1).DeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        budget.Events.Should().Equal("acquire", "delete", "release");
    }

    [Fact]
    public async Task Deletes_the_search_when_the_caller_cancels_mid_poll()
    {
        var time = new TrackingTimeProvider(Start);
        var api = Substitute.For<ISlskdSearchApi>();
        var budget = new RecordingBudget();
        using var provider = Provider(api);
        using var cancellation = new CancellationTokenSource();

        var callerWasCancelled = false;
        var deleteTokenWasCancelled = true;

        var deleted = false;

        api.StartAsync(Arg.Any<SlskdSearchRequest>(), Arg.Any<CancellationToken>()).Returns(InProgress());

        // slskd still has the search until the delete has gone through.
        api.GetAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<SlskdSearch?>(deleted ? null : InProgress()));
        api.DeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                deleteTokenWasCancelled = call.Arg<CancellationToken>().IsCancellationRequested;
                callerWasCancelled = cancellation.IsCancellationRequested;
                deleted = true;
                budget.Deleted();
                return Task.CompletedTask;
            });

        var run = Runner(provider, time, budget).RunAsync(SearchText, cancellation.Token);

        time.Advance(Poll);
        await cancellation.CancelAsync();

        await FluentActions.Awaiting(() => run).Should().ThrowAsync<OperationCanceledException>();

        callerWasCancelled.Should().BeTrue();
        deleteTokenWasCancelled.Should().BeFalse("the delete must not inherit the caller's cancelled token");
        await api.Received(1).StopAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        budget.Events.Should().Equal("acquire", "delete", "release");
    }

    [Fact]
    public async Task Holds_the_budget_lease_after_a_cancel_until_slskd_reports_the_search_gone()
    {
        var time = new TrackingTimeProvider(Start);
        var api = Substitute.For<ISlskdSearchApi>();
        var budget = new RecordingBudget();
        using var provider = Provider(api);
        using var cancellation = new CancellationTokenSource();

        var deleted = false;
        var pollsAfterDelete = 0;

        api.StartAsync(Arg.Any<SlskdSearchRequest>(), Arg.Any<CancellationToken>()).Returns(InProgress());

        // After the delete, slskd still lists the search for two more reads.
        var releasedWhileListed = false;
        api.GetAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var listed = !deleted || ++pollsAfterDelete <= 2;
                releasedWhileListed |= listed && budget.Events.Contains("release");

                return Task.FromResult<SlskdSearch?>(listed ? InProgress() : null);
            });
        api.DeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                deleted = true;
                budget.Deleted();
                return Task.CompletedTask;
            });

        var run = Runner(provider, time, budget).RunAsync(SearchText, cancellation.Token);

        // The clock only moves once the runner is parked on its poll delay: a step taken before it
        // has armed the delay is lost, and the run then waits for a poll that never comes (the flake).
        await time.WaitForPendingTimerAsync();
        await time.AdvanceAndSettleAsync(Poll);
        await cancellation.CancelAsync();

        // One poll interval of fake time per re-poll, each only after the previous poll has happened
        // and the runner has armed the delay for the next one.
        for (var expected = 1; expected <= 2; expected++)
        {
            var polls = expected;
            await SlskdHostHarness.AwaitAsync(() => Volatile.Read(ref pollsAfterDelete) >= polls, "a re-poll");
            await time.WaitForPendingTimerAsync();
            await time.AdvanceAndSettleAsync(Poll);
        }

        await FluentActions.Awaiting(() => run).Should().ThrowAsync<OperationCanceledException>();
        pollsAfterDelete.Should().Be(3);
        releasedWhileListed.Should().BeFalse("the lease is held while slskd still lists the search");
        budget.Events.Should().Equal("acquire", "delete", "release");
    }

    [Fact]
    public async Task Releases_the_lease_after_the_cap_when_the_cancelled_search_cannot_be_deleted()
    {
        var time = new TrackingTimeProvider(Start);
        var api = Substitute.For<ISlskdSearchApi>();
        var budget = new RecordingBudget();
        using var provider = Provider(api);
        using var cancellation = new CancellationTokenSource();

        api.StartAsync(Arg.Any<SlskdSearchRequest>(), Arg.Any<CancellationToken>()).Returns(InProgress());
        api.GetAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<SlskdSearch?>(InProgress()));
        api.DeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                budget.Deleted();
                return Task.FromException(new HttpRequestException("slskd is gone"));
            });

        var run = Runner(provider, time, budget).RunAsync(SearchText, cancellation.Token);
        time.Advance(Poll);
        await cancellation.CancelAsync();

        await SlskdHostHarness.AwaitAsync(() => budget.Events.Contains("delete"), "the failed delete");
        budget.Events.Should().NotContain("release", "the search may still be running on slskd");

        for (var step = 0; step < 200 && !run.IsCompleted; step++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Yield();
        }

        await FluentActions.Awaiting(() => run).Should().ThrowAsync<OperationCanceledException>();
        budget.Events.Should().Equal("acquire", "delete", "release");
    }

    [Fact]
    public async Task A_request_timeout_is_a_timeout_not_a_cancellation()
    {
        var time = new TrackingTimeProvider(Start);
        var api = Substitute.For<ISlskdSearchApi>();
        var budget = new RecordingBudget();
        using var provider = Provider(api);

        // HttpClient reports its own timeout as a TaskCanceledException while the caller's token is untouched.
        api.StartAsync(Arg.Any<SlskdSearchRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<SlskdSearch>(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout")));
        RecordsDelete(api, budget);

        var run = Runner(provider, time, budget).RunAsync(SearchText, CancellationToken.None);

        var thrown = await FluentActions.Awaiting(() => run).Should().ThrowAsync<TimeoutException>();
        thrown.And.InnerException.Should().BeOfType<TaskCanceledException>();
        await api.Received(1).DeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Swallows_a_failed_delete()
    {
        var time = new TrackingTimeProvider(Start);
        var api = Substitute.For<ISlskdSearchApi>();
        var budget = new RecordingBudget();
        using var provider = Provider(api);

        api.StartAsync(Arg.Any<SlskdSearchRequest>(), Arg.Any<CancellationToken>()).Returns(InProgress());
        api.GetAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Complete());
        api.GetResponsesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([Response()]);
        api.DeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                budget.Deleted();
                return Task.FromException(new HttpRequestException("slskd is gone"));
            });

        var result = await RunAsync(time, Runner(provider, time, budget), budget);

        result.FinalState.Should().Be("Completed, ResponseLimitReached");
        await api.Received(1).DeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        budget.Events.Should().Equal("acquire", "delete", "release");
    }

    [Fact]
    public async Task Deletes_nothing_and_releases_the_slot_when_slskd_rejects_the_search()
    {
        var time = new TrackingTimeProvider(Start);
        var api = Substitute.For<ISlskdSearchApi>();
        var budget = new RecordingBudget();
        using var provider = Provider(api);

        api.StartAsync(Arg.Any<SlskdSearchRequest>(), Arg.Any<CancellationToken>())
            .Returns(Rejected());

        var run = Runner(provider, time, budget).RunAsync(SearchText, CancellationToken.None);

        await FluentActions.Awaiting(() => run).Should().ThrowAsync<SlskdSearchRejectedException>();

        await api.DidNotReceive().DeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        budget.Events.Should().Equal("acquire", "refund", "release");
    }

    [Fact]
    public async Task Refunds_the_submission_when_the_connection_to_slskd_was_never_made()
    {
        var time = new TrackingTimeProvider(Start);
        var api = Substitute.For<ISlskdSearchApi>();
        var budget = new RecordingBudget();
        using var provider = Provider(api);

        api.StartAsync(Arg.Any<SlskdSearchRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<SlskdSearch>(new HttpRequestException(
                "Connection refused",
                new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused))));

        var run = Runner(provider, time, budget).RunAsync(SearchText, CancellationToken.None);

        await FluentActions.Awaiting(() => run).Should().ThrowAsync<HttpRequestException>();

        await api.DidNotReceive().DeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        budget.Events.Should().Equal("acquire", "refund", "release");
    }

    [Fact]
    public async Task Keeps_the_submission_when_the_start_timed_out_because_slskd_may_have_accepted_it()
    {
        var time = new TrackingTimeProvider(Start);
        var api = Substitute.For<ISlskdSearchApi>();
        var budget = new RecordingBudget();
        using var provider = Provider(api);

        api.StartAsync(Arg.Any<SlskdSearchRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<SlskdSearch>(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout")));
        RecordsDelete(api, budget);

        var run = Runner(provider, time, budget).RunAsync(SearchText, CancellationToken.None);

        await FluentActions.Awaiting(() => run).Should().ThrowAsync<TimeoutException>();

        budget.Events.Should().NotContain("refund");
    }

    [Fact]
    public async Task A_failing_gone_poll_does_not_replace_the_original_cancellation()
    {
        var time = new TrackingTimeProvider(Start);
        var api = Substitute.For<ISlskdSearchApi>();
        var budget = new RecordingBudget();
        using var provider = Provider(api);
        using var cancellation = new CancellationTokenSource();

        var deleted = false;
        api.StartAsync(Arg.Any<SlskdSearchRequest>(), Arg.Any<CancellationToken>()).Returns(InProgress());
        api.GetAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ => deleted
                ? Task.FromException<SlskdSearch?>(new InvalidOperationException("slskd answered garbage"))
                : Task.FromResult<SlskdSearch?>(InProgress()));
        api.DeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                deleted = true;
                budget.Deleted();
                return Task.CompletedTask;
            });

        var run = Runner(provider, time, budget).RunAsync(SearchText, cancellation.Token);
        time.Advance(Poll);
        await cancellation.CancelAsync();

        await FluentActions.Awaiting(() => run).Should().ThrowAsync<OperationCanceledException>();
        budget.Events.Should().Equal("acquire", "delete", "release");
    }

    [Fact]
    public async Task Stop_delete_and_the_gone_poll_share_one_five_second_cap()
    {
        var time = new TrackingTimeProvider(Start);
        var api = Substitute.For<ISlskdSearchApi>();
        var budget = new RecordingBudget();
        using var provider = Provider(api);
        using var cancellation = new CancellationTokenSource();

        // slskd hangs on every call after the search was created; each call only ends when its token does.
        api.StartAsync(Arg.Any<SlskdSearchRequest>(), Arg.Any<CancellationToken>()).Returns(InProgress());
        var hanging = false;
        api.GetAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => hanging ? Hang<SlskdSearch?>(call.Arg<CancellationToken>()) : Task.FromResult<SlskdSearch?>(InProgress()));
        api.StopAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call => Hang<bool>(call.Arg<CancellationToken>()));
        api.DeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call => Hang<bool>(call.Arg<CancellationToken>()));

        var run = Runner(provider, time, budget).RunAsync(SearchText, cancellation.Token);
        time.Advance(Poll);
        hanging = true;
        await cancellation.CancelAsync();

        // The cleanup has started (the stop was sent and is hanging): five seconds of fake time in all
        // end it - not five for the stop, five for the delete and five more to poll.
        await SlskdHostHarness.AwaitAsync(
            () => api.ReceivedCalls().Any(call => call.GetMethodInfo().Name == nameof(ISlskdSearchApi.StopAsync)),
            "the stop to be sent");
        time.Advance(TimeSpan.FromSeconds(5));

        await SlskdHostHarness.AwaitAsync(() => run.IsCompleted, "the shared cap to end the cleanup");
        await FluentActions.Awaiting(() => run).Should().ThrowAsync<OperationCanceledException>();
        budget.Events.Should().Contain("release");
    }

    private static async Task<T> Hang<T>(CancellationToken token)
    {
        await Task.Delay(Timeout.Infinite, token);

        return default!;
    }

    [Fact]
    public async Task Reports_a_search_that_vanished_mid_poll_as_missing()
    {
        var time = new TrackingTimeProvider(Start);
        var api = Substitute.For<ISlskdSearchApi>();
        var budget = new RecordingBudget();
        using var provider = Provider(api);

        api.StartAsync(Arg.Any<SlskdSearchRequest>(), Arg.Any<CancellationToken>()).Returns(InProgress());
        api.GetAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((SlskdSearch?)null);
        RecordsDelete(api, budget);

        var result = await RunAsync(time, Runner(provider, time, budget), budget);

        result.FinalState.Should().Be("Missing");
        result.Responses.Should().BeEmpty();
        result.StoppedByWallClock.Should().BeFalse();
        await api.DidNotReceive().GetResponsesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await api.Received(1).DeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        budget.Events.Should().Equal("acquire", "delete", "release");
    }

    /// <summary>The exact delegate type, so the setup is not ambiguous between Task and its result.</summary>
    private static Func<CallInfo, Task<SlskdSearch>> Rejected() =>
        _ => Task.FromException<SlskdSearch>(new SlskdSearchRejectedException());

    /// <summary>
    /// Runs to completion by stepping the fake clock; the runner waits on nothing else. The clock only moves
    /// while a timer is due within the step (the runner is parked on its poll delay, or on a call only the wall clock can end), and each step waits for
    /// the runner to finish with what it fired: a blind pump moved the clock again before a starved
    /// thread pool had run the runner's continuation, so the measured elapsed time grew with the load.
    /// </summary>
    private static async Task<SlskdSearchResult> RunAsync(
        TrackingTimeProvider time,
        SlskdSearchRunner runner,
        RecordingBudget budget)
    {
        var run = runner.RunAsync(SearchText, CancellationToken.None);
        var guard = Stopwatch.StartNew();
        var idle = Stopwatch.StartNew();

        while (!run.IsCompleted && guard.Elapsed < TimeSpan.FromSeconds(60))
        {
            if (time.AnyTimerDueWithin(Poll))
            {
                await time.AdvanceAndSettleAsync(Poll, () => run.IsCompleted);
                idle.Restart();
            }
            else if (idle.Elapsed > TimeSpan.FromMilliseconds(250) && time.UntilNextTimer() is { } wait)
            {
                // Parked on a call that only a timer (the wall clock) can end: go straight to it.
                await time.AdvanceAndSettleAsync(wait, () => run.IsCompleted);
                idle.Restart();
            }
            else
            {
                await Task.Yield();
            }
        }

        run.IsCompleted.Should().BeTrue("the run must finish without waiting on real time");
        return await run;
    }

    /// <summary>
    /// Advances the fake clock in poll steps up to <paramref name="target"/> and never past it, letting the
    /// runner take its turn between steps. Unlike <see cref="RunAsync"/> it stops at the target even while
    /// the run is still going, so a measured elapsed time cannot overshoot on a slow thread pool.
    /// </summary>
    private static async Task AdvanceToAsync(TrackingTimeProvider time, DateTimeOffset target, Task run)
    {
        var guard = Stopwatch.StartNew();

        while (time.GetUtcNow() < target && !run.IsCompleted && guard.Elapsed < TimeSpan.FromSeconds(60))
        {
            var remaining = target - time.GetUtcNow();
            var step = remaining < Poll ? remaining : Poll;

            if (time.AnyTimerDueWithin(step))
            {
                await time.AdvanceAndSettleAsync(step, () => run.IsCompleted);
            }
            else
            {
                await Task.Yield();
            }
        }
    }

    [Fact]
    public async Task Deletes_the_search_when_the_start_fails_after_the_request_may_have_reached_slskd()
    {
        var time = new TrackingTimeProvider(Start);
        var api = Substitute.For<ISlskdSearchApi>();
        var budget = new RecordingBudget();
        using var provider = Provider(api);

        Guid started = default;
        api.StartAsync(Arg.Any<SlskdSearchRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<SlskdSearch>>(call =>
            {
                started = call.Arg<SlskdSearchRequest>().Id;
                throw new HttpRequestException("500 after the POST was received");
            });
        RecordsDelete(api, budget);

        var run = () => Runner(provider, time, budget).RunAsync(SearchText, CancellationToken.None);

        await run.Should().ThrowAsync<HttpRequestException>();
        await api.Received(1).DeleteAsync(started, Arg.Any<CancellationToken>());
        budget.Events.Should().Equal("acquire", "delete", "release");
    }

    [Fact]
    public async Task Deletes_the_search_and_then_releases_the_slot_when_a_poll_fails()
    {
        var time = new TrackingTimeProvider(Start);
        var api = Substitute.For<ISlskdSearchApi>();
        var budget = new RecordingBudget();
        using var provider = Provider(api);

        api.StartAsync(Arg.Any<SlskdSearchRequest>(), Arg.Any<CancellationToken>()).Returns(InProgress());
        api.GetAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns<Task<SlskdSearch?>>(_ => throw new HttpRequestException("connection reset"));
        RecordsDelete(api, budget);

        var run = () => RunAsync(time, Runner(provider, time, budget), budget);

        await run.Should().ThrowAsync<HttpRequestException>();
        await api.Received(1).DeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        budget.Events.Should().Equal("acquire", "delete", "release");
    }

    [Fact]
    public async Task The_wall_clock_also_bounds_a_poll_that_never_answers()
    {
        var time = new TrackingTimeProvider(Start);
        var api = Substitute.For<ISlskdSearchApi>();
        var budget = new RecordingBudget();
        using var provider = Provider(api);

        api.StartAsync(Arg.Any<SlskdSearchRequest>(), Arg.Any<CancellationToken>()).Returns(InProgress());

        // The first poll hangs until its token is cancelled; after the stop, slskd answers again.
        var stopped = false;
        api.GetAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => stopped
                ? Task.FromResult<SlskdSearch?>(Complete())
                : Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>()).ContinueWith<SlskdSearch?>(
                    task => throw new TaskCanceledException(task),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default));
        api.StopAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                stopped = true;
                return Task.CompletedTask;
            });
        api.GetResponsesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([Response()]);
        RecordsDelete(api, budget);

        var result = await RunAsync(time, Runner(provider, time, budget), budget);

        result.StoppedByWallClock.Should().BeTrue();
        result.Responses.Should().ContainSingle();
        budget.Events.Should().Equal("acquire", "delete", "release");
    }

    /// <summary>Records the delete in the budget's event log, so the order of the two is visible.</summary>
    private static void RecordsDelete(ISlskdSearchApi api, RecordingBudget budget) =>
        api.DeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                budget.Deleted();
                return Task.CompletedTask;
            });

    private static ServiceProvider Provider(ISlskdSearchApi api)
    {
        var services = new ServiceCollection();
        services.AddSingleton(api);
        return services.BuildServiceProvider();
    }

    private static SlskdSearchRunner Runner(
        IServiceProvider provider,
        TimeProvider time,
        ISoulseekSearchBudget budget) =>
        new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            budget,
            SlskdTestData.Monitor(new SoulseekOptions()),
            time,
            NullLogger<SlskdSearchRunner>.Instance);

    private static SlskdSearch InProgress() => new()
    {
        Id = Guid.NewGuid(),
        SearchText = SearchText,
        State = "InProgress",
        IsComplete = false,
    };

    private static SlskdSearch Complete() => new()
    {
        Id = Guid.NewGuid(),
        SearchText = SearchText,
        State = "Completed, ResponseLimitReached",
        IsComplete = true,
        ResponseCount = 1,
        FileCount = 1,
        EndedAt = Start.UtcDateTime.AddSeconds(3),
    };

    private static SlskdSearchResponse Response() => new()
    {
        Username = "peer005",
        HasFreeUploadSlot = true,
        UploadSpeed = 1146398,
        QueueLength = 17,
        FileCount = 1,
        Files = [new SlskdSearchFile { Filename = "@@qkrmw\\Music\\Get Lucky.flac", Size = 30038322 }],
    };

    /// <summary>A budget that records what the runner did with the slot it handed out.</summary>
    private sealed class RecordingBudget : ISoulseekSearchBudget
    {
        public List<string> Events { get; } = [];

        public Task<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken)
        {
            Events.Add("acquire");
            return Task.FromResult<IAsyncDisposable>(new Lease(this));
        }

        public SoulseekSearchBudgetSnapshot Snapshot() => new(0, 0, null);

        public void Deleted() => Events.Add("delete");

        private sealed class Lease : IAsyncDisposable, IRefundableSearchLease
        {
            private readonly RecordingBudget _budget;

            public void Refund() => _budget.Events.Add("refund");

            public Lease(RecordingBudget budget) => _budget = budget;

            public ValueTask DisposeAsync()
            {
                _budget.Events.Add("release");
                return ValueTask.CompletedTask;
            }
        }
    }
}
