using System.Net;
using Wondarr.Core.HealthCheck;
using Wondarr.Sources.Slskd;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Wondarr.Sources.Tests.Slskd;

/// <summary>
/// A bundled slskd that stays up and answering but logged out of Soulseek (issue #126): reconnect
/// once after the grace, restart after five minutes, space the restarts, never retry a login
/// problem.
/// </summary>
public class SlskdHostLoggedOutTests
{
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_logged_out_slskd_gets_one_reconnect_at_two_minutes_and_a_restart_at_five()
    {
        await using var harness = new SlskdHostHarness(Credentials());
        var start = await StartRunningAsync(harness);

        await AdvanceToAsync(harness, start, TimeSpan.FromSeconds(90));
        await harness.Client.DidNotReceive().ConnectAsync(Arg.Any<CancellationToken>());
        harness.Launcher.Count.Should().Be(1);

        await AdvanceToAsync(harness, start, TimeSpan.FromMinutes(2));
        await harness.Client.Received(1).ConnectAsync(Arg.Any<CancellationToken>());

        await AdvanceToAsync(harness, start, TimeSpan.FromSeconds(285));
        await harness.Client.Received(1).ConnectAsync(Arg.Any<CancellationToken>());
        harness.Launcher.Count.Should().Be(1, "the restart is not due before five minutes");

        await AdvanceToAsync(harness, start, TimeSpan.FromMinutes(5));
        await SlskdHostHarness.AwaitAsync(() => harness.Launcher.Count == 2, "the logged-out restart");

        var first = harness.Launcher.Launches[0].Process;
        first.StopRequestCount.Should().Be(1, "stopped through SIGTERM like any other restart");
        first.KillCount.Should().Be(0);

        harness.Logs.Records.Should().Contain(record =>
            record.Level == LogLevel.Warning
            && record.Message == "slskd logged out of Soulseek for 5 min; restarting it");

        // No crash backoff: the replacement starts on the same tick, not five seconds later.
        harness.Launcher.Launches[1].At.Should().Be(harness.Launcher.Launches[0].At + TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task Successive_logged_out_restarts_wait_five_ten_and_twenty_minutes()
    {
        await using var harness = new SlskdHostHarness(Credentials());
        var start = await StartRunningAsync(harness);

        await AdvanceToAsync(harness, start, TimeSpan.FromMinutes(5));
        await SlskdHostHarness.AwaitAsync(() => harness.Launcher.Count == 2, "the first restart");

        await AdvanceToAsync(harness, start, TimeSpan.FromSeconds(9 * 60 + 30));
        harness.Launcher.Count.Should().Be(2);

        await AdvanceToAsync(harness, start, TimeSpan.FromMinutes(10));
        await SlskdHostHarness.AwaitAsync(() => harness.Launcher.Count == 3, "the second restart");

        // The ladder is now ten minutes from the previous restart, not the five a fresh spell needs.
        await AdvanceToAsync(harness, start, TimeSpan.FromSeconds(19 * 60 + 30));
        harness.Launcher.Count.Should().Be(3);

        await AdvanceToAsync(harness, start, TimeSpan.FromMinutes(20));
        await SlskdHostHarness.AwaitAsync(() => harness.Launcher.Count == 4, "the third restart");

        // Then twenty.
        await AdvanceToAsync(harness, start, TimeSpan.FromSeconds(39 * 60 + 30));
        harness.Launcher.Count.Should().Be(4);

        await AdvanceToAsync(harness, start, TimeSpan.FromMinutes(40));
        await SlskdHostHarness.AwaitAsync(() => harness.Launcher.Count == 5, "the fourth restart");
    }

    [Fact]
    public async Task The_ladder_resets_once_slskd_is_seen_logged_in()
    {
        await using var harness = new SlskdHostHarness(Credentials());
        var start = await StartRunningAsync(harness);

        await AdvanceToAsync(harness, start, TimeSpan.FromMinutes(5));
        await SlskdHostHarness.AwaitAsync(() => harness.Launcher.Count == 2, "the first restart");
        await AdvanceToAsync(harness, start, TimeSpan.FromMinutes(10));
        await SlskdHostHarness.AwaitAsync(() => harness.Launcher.Count == 3, "the second restart");

        // The third child logs in for a poll, then drops again.
        harness.ApplicationState = LoggedIn();
        await AdvanceToAsync(harness, start, TimeSpan.FromMinutes(11));
        harness.Status.Current.LoggedOutSince.Should().BeNull();

        harness.ApplicationState = LoggedOut();
        await AdvanceToAsync(harness, start, TimeSpan.FromMinutes(12));
        harness.Launcher.Count.Should().Be(3);

        // Five minutes after the new spell began, not ten after the last restart.
        await AdvanceToAsync(harness, start, TimeSpan.FromSeconds(16 * 60 + 30));
        await SlskdHostHarness.AwaitAsync(() => harness.Launcher.Count == 4, "a restart on the reset ladder");
    }

    [Fact]
    public async Task A_logged_in_poll_inside_the_grace_clears_the_spell_and_nothing_happens()
    {
        await using var harness = new SlskdHostHarness(Credentials());
        var start = await StartRunningAsync(harness);

        harness.Status.Current.LoggedOutSince.Should().Be(start);

        await AdvanceToAsync(harness, start, TimeSpan.FromSeconds(60));
        harness.ApplicationState = LoggedIn();
        await AdvanceToAsync(harness, start, TimeSpan.FromSeconds(90));

        harness.Status.Current.LoggedOutSince.Should().BeNull();

        await AdvanceToAsync(harness, start, TimeSpan.FromMinutes(12));

        await harness.Client.DidNotReceive().ConnectAsync(Arg.Any<CancellationToken>());
        harness.Launcher.Count.Should().Be(1);
    }

    [Theory]
    [InlineData("[23:00:14 ERR] Disconnected from the Soulseek server: invalid username or password", SlskdLoginProblem.InvalidCredentials)]
    [InlineData("[23:00:14 ERR] Disconnected from the Soulseek server: another client logged in using the same username", SlskdLoginProblem.DuplicateLogin)]
    public async Task A_login_problem_is_never_retried(string line, SlskdLoginProblem problem)
    {
        await using var harness = new SlskdHostHarness(Credentials());
        var start = await StartRunningAsync(harness);

        harness.Launcher.Latest.Emit(line);
        await SlskdHostHarness.AwaitAsync(() => harness.Status.Current.LoginProblem == problem, "the login problem");

        await AdvanceToAsync(harness, start, TimeSpan.FromMinutes(12));

        await harness.Client.DidNotReceive().ConnectAsync(Arg.Any<CancellationToken>());
        harness.Launcher.Count.Should().Be(1);
    }

    [Fact]
    public async Task Without_credentials_nothing_happens()
    {
        await using var harness = new SlskdHostHarness(new SoulseekOptions { Username = null, Password = null });
        var start = await StartRunningAsync(harness);

        await AdvanceToAsync(harness, start, TimeSpan.FromMinutes(12));

        await harness.Client.DidNotReceive().ConnectAsync(Arg.Any<CancellationToken>());
        harness.Launcher.Count.Should().Be(1);
    }

    [Fact]
    public async Task External_mode_is_left_alone()
    {
        var options = Credentials();
        options.Mode = SoulseekMode.External;
        options.External = new SoulseekExternalOptions { Url = "http://slskd.example:5030", ApiKey = "external-key-0123456789abcdef" };
        await using var harness = new SlskdHostHarness(options);

        await harness.StartAsync();

        // The supervisor idles on a settings change and arms no timer, so there is nothing to step
        // through; one jump and a short real-time pause is enough to see that nothing was started.
        harness.Time.Advance(TimeSpan.FromMinutes(30));
        await Task.Delay(200);

        await harness.Client.DidNotReceive().ConnectAsync(Arg.Any<CancellationToken>());
        harness.Launcher.Count.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failing_reconnect_call_does_not_stop_the_monitor(bool throws)
    {
        await using var harness = new SlskdHostHarness(Credentials());
        harness.Client.ConnectAsync(Arg.Any<CancellationToken>()).Returns(_ => throws
            ? Task.FromException(new InvalidOperationException("boom"))
            : Task.FromException(new HttpRequestException("forbidden", null, HttpStatusCode.Forbidden)));
        var start = await StartRunningAsync(harness);

        await AdvanceToAsync(harness, start, TimeSpan.FromMinutes(3));
        await harness.Client.Received(1).ConnectAsync(Arg.Any<CancellationToken>());
        harness.Logs.Records.Should().Contain(record =>
            record.Level == LogLevel.Warning && record.Message.StartsWith("Could not ask slskd to reconnect", StringComparison.Ordinal));

        await AdvanceToAsync(harness, start, TimeSpan.FromMinutes(5));
        await SlskdHostHarness.AwaitAsync(() => harness.Launcher.Count == 2, "the restart after a failed reconnect");
        await harness.Client.Received(1).ConnectAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Health_keeps_counting_the_whole_outage_across_logged_out_restarts()
    {
        await using var harness = new SlskdHostHarness(Credentials());
        var start = await StartRunningAsync(harness);

        await AdvanceToAsync(harness, start, TimeSpan.FromMinutes(5));
        await SlskdHostHarness.AwaitAsync(() => harness.Launcher.Count == 2, "the first restart");

        // The new child's own first poll is not the start of a new outage.
        await AdvanceToAsync(harness, start, TimeSpan.FromSeconds(330));
        harness.Status.Current.LoggedOutSince.Should().Be(start);

        var health = await harness.HealthCheck.CheckAsync(CancellationToken.None);
        health.Type.Should().Be(HealthCheckResult.Warning);
        health.Message.Should().Be("Soulseek logged out for 5 min");

        await AdvanceToAsync(harness, start, TimeSpan.FromMinutes(10));
        await SlskdHostHarness.AwaitAsync(() => harness.Launcher.Count == 3, "the second restart");
        await AdvanceToAsync(harness, start, TimeSpan.FromSeconds(870));

        health = await harness.HealthCheck.CheckAsync(CancellationToken.None);
        health.Type.Should().Be(HealthCheckResult.Warning);
        health.Message.Should().Be("Soulseek logged out for 14 min");

        await AdvanceToAsync(harness, start, TimeSpan.FromMinutes(15));

        health = await harness.HealthCheck.CheckAsync(CancellationToken.None);
        health.Type.Should().Be(HealthCheckResult.Error);
        health.Message.Should().Be("Soulseek logged out for 15 min");
    }

    [Fact]
    public async Task A_child_started_by_a_logged_out_restart_gets_its_own_grace_before_a_reconnect()
    {
        await using var harness = new SlskdHostHarness(Credentials());
        var start = await StartRunningAsync(harness);

        await AdvanceToAsync(harness, start, TimeSpan.FromMinutes(3));
        await harness.Client.Received(1).ConnectAsync(Arg.Any<CancellationToken>());

        await AdvanceToAsync(harness, start, TimeSpan.FromMinutes(5));
        await SlskdHostHarness.AwaitAsync(() => harness.Launcher.Count == 2, "the restart");

        await AdvanceToAsync(harness, start, TimeSpan.FromSeconds(6 * 60 + 30));
        await harness.Client.Received(1).ConnectAsync(Arg.Any<CancellationToken>());

        await AdvanceToAsync(harness, start, TimeSpan.FromMinutes(7));
        await harness.Client.Received(2).ConnectAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_logged_in_poll_clears_the_carried_outage_start()
    {
        await using var harness = new SlskdHostHarness(Credentials());
        var start = await StartRunningAsync(harness);

        await AdvanceToAsync(harness, start, TimeSpan.FromMinutes(5));
        await SlskdHostHarness.AwaitAsync(() => harness.Launcher.Count == 2, "the restart");

        harness.ApplicationState = LoggedIn();
        await AdvanceToAsync(harness, start, TimeSpan.FromSeconds(360));
        harness.Status.Current.LoggedOutSince.Should().BeNull();

        harness.ApplicationState = LoggedOut();
        await AdvanceToAsync(harness, start, TimeSpan.FromSeconds(420));

        harness.Status.Current.LoggedOutSince.Should().BeAfter(start + TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task A_settings_restart_clears_the_carried_outage_start()
    {
        await using var harness = new SlskdHostHarness(Credentials());
        var start = await StartRunningAsync(harness);

        await AdvanceToAsync(harness, start, TimeSpan.FromMinutes(5));
        await SlskdHostHarness.AwaitAsync(() => harness.Launcher.Count == 2, "the restart");
        await AdvanceToAsync(harness, start, TimeSpan.FromSeconds(330));
        harness.Status.Current.LoggedOutSince.Should().Be(start);

        var next = Credentials();
        next.Password = "another-not-a-real-password";
        next.BinaryPath = harness.Options.BinaryPath;
        next.DownloadsDir = harness.Options.DownloadsDir;
        next.IncompleteDir = harness.Options.IncompleteDir;
        next.SharedFolders = [.. harness.Options.SharedFolders];
        harness.CurrentOptions = next;

        await harness.Host.ApplySettingsAsync(next, CancellationToken.None);
        harness.Launcher.Count.Should().Be(3);

        await AdvanceToAsync(harness, start, TimeSpan.FromSeconds(390));
        harness.Status.Current.LoggedOutSince.Should().BeAfter(start + TimeSpan.FromMinutes(5));
    }

    private static SoulseekOptions Credentials() => new()
    {
        Username = "wondarr-soulseek",
        Password = "hunter2-not-a-real-password",
    };

    private static SlskdApplicationState LoggedOut() => new()
    {
        Version = new SlskdVersion { Current = "0.26.0.0" },
        Server = new SlskdServer { IsLoggedIn = false },
        User = new SlskdUser { Username = string.Empty },
    };

    private static SlskdApplicationState LoggedIn() => new()
    {
        Version = new SlskdVersion { Current = "0.26.0.0" },
        Server = new SlskdServer { IsLoggedIn = true },
        User = new SlskdUser { Username = "wondarr-soulseek" },
    };

    /// <summary>Starts the host and waits for its first answered poll; returns the fake time of it.</summary>
    private static async Task<DateTimeOffset> StartRunningAsync(SlskdHostHarness harness)
    {
        harness.ApplicationState = LoggedOut();

        await harness.StartAsync();
        await SlskdHostHarness.AwaitAsync(
            () => harness.Status.Current.State == SlskdState.Running && harness.Status.Current.LoggedOutSince is not null,
            "slskd to answer, logged out");

        return harness.Time.GetUtcNow();
    }

    /// <summary>Moves the fake clock to <paramref name="start"/> + <paramref name="offset"/> in poll-sized steps.</summary>
    private static Task AdvanceToAsync(SlskdHostHarness harness, DateTimeOffset start, TimeSpan offset)
    {
        var target = start + offset;

        return harness.AdvanceUntilAsync(() => harness.Time.GetUtcNow() >= target, Step, 400, $"the clock to reach {offset}");
    }
}
