using FluentAssertions;
using Wondarr.Core.Songs.ArtistImages;
using Xunit;

namespace Wondarr.Core.Tests.Songs;

/// <summary>The app-wide limit on disk searches: a hung share cannot pile up threads.</summary>
public sealed class ArtistDiskGateTests
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Runs_the_work_and_returns_its_result()
    {
        var gate = new ArtistDiskGate(2);

        (await gate.RunAsync(() => "found", Long, Long, CancellationToken.None)).Should().Be("found");
    }

    [Fact]
    public async Task A_request_that_cannot_get_a_slot_in_time_has_no_art()
    {
        var gate = new ArtistDiskGate(1);
        using var release = new ManualResetEventSlim();

        var first = gate.RunAsync(() => { release.Wait(); return "first"; }, Long, Long, CancellationToken.None);
        await Task.Delay(100);

        (await gate.RunAsync(() => "second", Short, Long, CancellationToken.None)).Should().BeNull();

        release.Set();

        (await first).Should().Be("first");
    }

    [Fact]
    public async Task A_slot_stays_taken_until_the_thread_really_ends_not_when_the_caller_gives_up()
    {
        var gate = new ArtistDiskGate(1);
        using var release = new ManualResetEventSlim();
        using var ended = new ManualResetEventSlim();

        // The caller stops waiting after 150 ms, but the work is still stuck on the dead share.
        var hung = await gate.RunAsync<string>(
            () =>
            {
                release.Wait();
                ended.Set();

                return "late";
            },
            Long,
            Short,
            CancellationToken.None);

        hung.Should().BeNull();

        // So the one slot is still in use, and the next search cannot start.
        (await gate.RunAsync(() => "next", Short, Long, CancellationToken.None)).Should().BeNull();

        release.Set();
        ended.Wait(Long).Should().BeTrue();

        // Once the thread has ended the slot is free again.
        (await gate.RunAsync(() => "next", Long, Long, CancellationToken.None)).Should().Be("next");
    }

    [Fact]
    public async Task Never_more_than_the_limit_run_at_once()
    {
        var gate = new ArtistDiskGate(2);
        var running = 0;
        var peak = 0;

        string? Work()
        {
            var now = Interlocked.Increment(ref running);

            InterlockedMax(ref peak, now);
            Thread.Sleep(50);
            Interlocked.Decrement(ref running);

            return "ok";
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => gate.RunAsync(Work, Long, Long, CancellationToken.None)));

        results.Should().OnlyContain(result => result == "ok");
        peak.Should().BeLessThanOrEqualTo(2);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;

        while (value > (current = Volatile.Read(ref target)))
        {
            Interlocked.CompareExchange(ref target, value, current);
        }
    }
}
