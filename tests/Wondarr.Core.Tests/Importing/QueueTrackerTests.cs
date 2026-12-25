using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Wondarr.Core.Blocklisting;
using Wondarr.Core.Domain;
using Wondarr.Core.Importing;
using Wondarr.Core.Media;
using Wondarr.Core.Messaging;
using Wondarr.Core.Organizer;
using Wondarr.Core.Persistence;
using Wondarr.Core.Searching;
using Wondarr.Core.Sources;
using Wondarr.Core.Tests.Persistence;
using Wondarr.Core.Tests.Searching;
using Xunit;

namespace Wondarr.Core.Tests.Importing;

/// <summary>
/// The queue poll (ARCHITECTURE §5.2 step 7, §5.5): it follows a grab through the source, gives up on
/// a peer that never answers, stalls or queues us forever, grabs the next candidate after a failure,
/// hands finished files to the import service, recovers from a restart, and only ever tells the UI
/// about a change.
/// </summary>
public sealed class QueueTrackerTests
{
    [Fact]
    public async Task Updates_the_progress_of_a_downloading_grab()
    {
        await using var host = await QueueTestHost.CreateAsync();
        var seed = await host.SeedAsync();

        host.Source.Status = new DownloadStatus(DownloadState.Downloading, 0.4, 4_000, 10_000, null, null);

        await host.Tracker.RunCycleAsync(CancellationToken.None);

        var item = await host.ItemAsync(seed.QueueItemId);
        item.State.Should().Be(QueueItemState.Downloading);
        item.Progress.Should().Be(0.4);
        item.BytesTransferred.Should().Be(4_000);
        item.SizeBytes.Should().Be(10_000);

        var changed = host.Events.Of<QueueItemChangedEvent>().Should().ContainSingle().Subject;
        changed.QueueItemId.Should().Be(seed.QueueItemId);
        changed.State.Should().Be(QueueItemState.Downloading);
        changed.Progress.Should().Be(0.4);
    }

    [Fact]
    public async Task Publishes_nothing_when_a_cycle_learns_nothing_new()
    {
        await using var host = await QueueTestHost.CreateAsync();
        await host.SeedAsync();

        host.Source.Status = new DownloadStatus(DownloadState.Downloading, 0.4, 4_000);

        await host.Tracker.RunCycleAsync(CancellationToken.None);
        await host.Tracker.RunCycleAsync(CancellationToken.None);

        // The first cycle moved the item to Downloading; the second learned exactly the same bytes.
        host.Events.Of<QueueItemChangedEvent>().Should().ContainSingle();
    }

    [Theory]
    [InlineData(QueueItemState.Queued)]
    [InlineData(QueueItemState.RemotelyQueued)]
    [InlineData(QueueItemState.Downloading)]
    public async Task A_source_reporting_the_file_complete_publishes_the_change_once_with_the_state_it_left(
        QueueItemState before)
    {
        await using var host = await QueueTestHost.CreateAsync();
        var seed = await host.SeedAsync(options => options.State = before);

        host.Source.Status = new DownloadStatus(DownloadState.Completed, 1, 10_000, 10_000, null, null);

        await host.Tracker.RunCycleAsync(CancellationToken.None);
        await host.Tracker.RunCycleAsync(CancellationToken.None);

        // The second cycle finds the item Completed and only hands it to the import.
        var completed = host.Events.Of<QueueItemChangedEvent>()
            .Where(change => change.State == QueueItemState.Completed)
            .Should().ContainSingle().Subject;

        completed.QueueItemId.Should().Be(seed.QueueItemId);
        completed.PreviousState.Should().Be(before);
    }

    [Fact]
    public async Task Imports_a_finished_download_once()
    {
        await using var host = await QueueTestHost.CreateAsync();
        var seed = await host.SeedAsync(options =>
        {
            options.State = QueueItemState.Completed;
            options.Progress = 1;
            options.CreateDownload = true;
        });

        await host.Tracker.RunCycleAsync(CancellationToken.None);
        await host.Tracker.RunCycleAsync(CancellationToken.None);

        host.Import.Imports.Should().Equal(seed.QueueItemId);
    }

    [Fact]
    public async Task Waits_for_a_deferred_item_until_its_next_check()
    {
        await using var host = await QueueTestHost.CreateAsync();
        var seed = await host.SeedAsync(options =>
        {
            options.State = QueueItemState.Completed;
            options.Progress = 1;
            options.NextCheckAt = host.Time.GetUtcNow().UtcDateTime.AddMinutes(10);
        });

        var wait = await host.Tracker.RunCycleAsync(CancellationToken.None);
        host.Import.Imports.Should().BeEmpty();

        // Nothing is moving and the retry is ten minutes away, so that is what the poll sleeps for.
        wait.Should().Be(TimeSpan.FromMinutes(10));

        host.Time.Advance(TimeSpan.FromMinutes(10));

        await host.Tracker.RunCycleAsync(CancellationToken.None);

        host.Import.Imports.Should().Equal(seed.QueueItemId);
    }

    [Fact]
    public async Task Fails_a_grab_the_peer_never_acknowledged()
    {
        await using var host = await QueueTestHost.CreateAsync();
        var seed = await host.SeedAsync(options =>
        {
            options.StateChangedAt = host.Time.GetUtcNow().UtcDateTime.AddMinutes(-11);
        });

        host.Source.Status = new DownloadStatus(DownloadState.Queued, 0, 0);

        await host.Tracker.RunCycleAsync(CancellationToken.None);

        await host.ShouldHaveFailedAsync(seed, "Peer did not respond");
    }

    [Theory]
    [InlineData(DownloadState.Completed)]
    [InlineData(DownloadState.Downloading)]
    [InlineData(DownloadState.Failed)]
    [InlineData(DownloadState.Cancelled)]
    public async Task An_item_removed_while_its_source_is_asked_stays_removed(DownloadState answer)
    {
        await using var host = await QueueTestHost.CreateAsync();
        var seed = await host.SeedAsync(options => options.State = QueueItemState.RemotelyQueued);
        var other = await host.SeedAsync(options => options.State = QueueItemState.RemotelyQueued);
        host.Source.Status = new DownloadStatus(answer, 0.5, 500, CompletedPath: "/downloads/song.flac", Message: "from the source");
        host.Source.OnStatus = async () =>
        {
            host.Source.OnStatus = null;
            await host.Actions.RemoveAsync(seed.QueueItemId, blocklist: true, retry: false, CancellationToken.None);
        };

        await host.Tracker.RunCycleAsync(CancellationToken.None);

        var item = await host.ItemAsync(seed.QueueItemId);
        item.State.Should().Be(QueueItemState.Cancelled);
        item.Message.Should().Be(QueueActions.RemovedByUser);
        host.Import.Imports.Should().NotContain(seed.QueueItemId);
        host.SearchService.Grabs.Should().NotContain(grab => grab.SearchRunId == seed.SearchRunId);
        (await host.ItemAsync(other.QueueItemId)).State.Should().NotBe(QueueItemState.RemotelyQueued, "the cycle goes on with the rest");
    }

    [Fact]
    public async Task A_container_that_is_not_the_song_is_blocklisted_and_a_run_with_nothing_left_stops_counting_as_a_grab()
    {
        await using var host = await QueueTestHost.CreateAsync();
        host.SearchService.Next = null;
        host.Source.SourceType = SourceTypes.Newznab;
        var seed = await host.SeedAsync(options => options.SourceType = SourceTypes.Newznab);
        await host.SetRunOutcomeAsync(seed.SearchRunId, SearchOutcome.Grabbed);
        host.Source.Status = new DownloadStatus(
            DownloadState.Failed, 0, 0, Message: "The song is not in the downloaded post.", BlocklistCandidate: true);

        await host.Tracker.RunCycleAsync(CancellationToken.None);

        var item = await host.ItemAsync(seed.QueueItemId);
        item.State.Should().Be(QueueItemState.Failed);

        // Blocklisted for this song, for good, with the reason the user reads.
        var blocklist = (await host.BlocklistAsync()).Should().ContainSingle().Subject;
        blocklist.SongId.Should().Be(seed.SongId);
        blocklist.SourceType.Should().Be(SourceTypes.Newznab);
        blocklist.BlocklistKey.Should().Be(await host.CandidateKeyAsync(seed.CandidateId));
        blocklist.Reason.Should().Be("The song is not in the downloaded post.");
        blocklist.ExpiresAt.Should().BeNull();

        // A second search skips it: the search reads exactly these keys before it judges anything.
        (await host.ActiveBlocklistKeysAsync(SourceTypes.Newznab, seed.SongId)).Should().Contain(blocklist.BlocklistKey);

        // The one grab the run made did not find the song, and nothing else is left to try: a fruitless run,
        // not a success that would reset the song's backoff to its shortest step.
        var run = await host.SearchRunAsync(seed.SearchRunId);
        run.Outcome.Should().Be(SearchOutcome.NoAcceptableCandidate);
        run.Message.Should().Contain("The song is not in the downloaded post.");
    }

    [Fact]
    public async Task A_run_that_grabbed_a_next_candidate_after_a_container_that_was_not_the_song_is_still_a_grab()
    {
        await using var host = await QueueTestHost.CreateAsync();
        host.Source.SourceType = SourceTypes.Newznab;
        var seed = await host.SeedAsync(options => options.SourceType = SourceTypes.Newznab);
        await host.SetRunOutcomeAsync(seed.SearchRunId, SearchOutcome.Grabbed);
        host.Source.Status = new DownloadStatus(
            DownloadState.Failed, 0, 0, Message: "The song is not in this torrent.", BlocklistCandidate: true);

        await host.Tracker.RunCycleAsync(CancellationToken.None);

        (await host.BlocklistAsync()).Should().ContainSingle();
        host.SearchService.Grabs.Should().Equal((seed.SearchRunId, 2));
        (await host.SearchRunAsync(seed.SearchRunId)).Outcome.Should().Be(SearchOutcome.Grabbed, "the next candidate is on its way");
    }

    [Fact]
    public async Task A_failure_that_is_the_transfers_and_not_the_candidates_blocklists_nothing_and_a_run_with_nothing_left_is_fruitless()
    {
        await using var host = await QueueTestHost.CreateAsync();
        host.SearchService.Next = null;
        host.Source.SourceType = SourceTypes.Newznab;
        var seed = await host.SeedAsync(options => options.SourceType = SourceTypes.Newznab);
        await host.SetRunOutcomeAsync(seed.SearchRunId, SearchOutcome.Grabbed);
        host.Source.Status = new DownloadStatus(DownloadState.Failed, 0, 0, Message: "Repair failed");

        await host.Tracker.RunCycleAsync(CancellationToken.None);

        // Nothing is blocklisted, but the run brought the song nothing and has nothing left to try.
        (await host.BlocklistAsync()).Should().BeEmpty();
        (await host.SearchRunAsync(seed.SearchRunId)).Outcome.Should().Be(SearchOutcome.NoAcceptableCandidate);
    }

    [Fact]
    public async Task Does_not_fail_a_youtube_grab_that_is_still_inside_yt_dlp()
    {
        await using var host = await QueueTestHost.CreateAsync();
        host.Source.SourceType = SourceTypes.YouTube;

        // A YouTube grab has no handle until yt-dlp is done, which the longest allowed
        // youtube.ytdlp.timeout_seconds (3600 s) bounds. Well past the 10-minute start timeout, it is
        // still writing the file.
        var seed = await host.SeedAsync(options =>
        {
            options.Handle = string.Empty;
            options.SourceType = SourceTypes.YouTube;
            options.StateChangedAt = host.Time.GetUtcNow().UtcDateTime.AddMinutes(-65);
        });

        await host.Tracker.RunCycleAsync(CancellationToken.None);

        (await host.ItemAsync(seed.QueueItemId)).State.Should().Be(QueueItemState.Queued, "yt-dlp is still downloading");
        host.Source.Cancels.Should().BeEmpty();
    }

    [Fact]
    public async Task Fails_a_youtube_grab_that_never_got_a_handle_once_the_long_allowance_is_spent()
    {
        await using var host = await QueueTestHost.CreateAsync();
        host.Source.SourceType = SourceTypes.YouTube;
        var seed = await host.SeedAsync(options =>
        {
            options.Handle = string.Empty;
            options.SourceType = SourceTypes.YouTube;
            options.StateChangedAt = host.Time.GetUtcNow().UtcDateTime.AddMinutes(-(QueueOptions.HandlelessGrabTimeoutMinutes + 1));
        });

        await host.Tracker.RunCycleAsync(CancellationToken.None);

        var item = await host.ItemAsync(seed.QueueItemId);
        item.State.Should().Be(QueueItemState.Failed);
        item.Message.Should().Be("Peer did not respond");
    }

    [Fact]
    public async Task A_handle_less_soulseek_item_still_times_out_at_the_start_timeout()
    {
        await using var host = await QueueTestHost.CreateAsync();
        var seed = await host.SeedAsync(options =>
        {
            options.Handle = string.Empty;
            options.StateChangedAt = host.Time.GetUtcNow().UtcDateTime.AddMinutes(-11);
        });

        await host.Tracker.RunCycleAsync(CancellationToken.None);

        var item = await host.ItemAsync(seed.QueueItemId);
        item.State.Should().Be(QueueItemState.Failed);
        item.Message.Should().Be("Peer did not respond");
    }

    [Fact]
    public async Task The_startup_sweep_fails_a_handle_less_item_the_previous_process_left_behind()
    {
        await using var host = await QueueTestHost.CreateAsync();
        var leftBehind = await host.SeedAsync(options =>
        {
            options.Handle = string.Empty;
            options.SourceType = SourceTypes.YouTube;
            options.StateChangedAt = host.Time.GetUtcNow().UtcDateTime.AddMinutes(-5);
        });
        var live = await host.SeedAsync(options => options.Handle = "{\"username\":\"peer\",\"id\":\"transfer\"}");

        await host.Tracker.RecoverAsync(CancellationToken.None);

        var failed = await host.ItemAsync(leftBehind.QueueItemId);
        failed.State.Should().Be(QueueItemState.Failed);
        failed.Message.Should().Be("Wondarr restarted during the grab");
        failed.FinishedAt.Should().NotBeNull();
        (await host.ItemAsync(live.QueueItemId)).State.Should().Be(QueueItemState.Queued, "an item with a handle is still followed");
    }

    [Fact]
    public async Task A_handle_less_grab_of_this_process_is_never_swept_even_when_the_recovery_runs_late()
    {
        await using var host = await QueueTestHost.CreateAsync();
        host.Time.Advance(TimeSpan.FromMinutes(3));

        // Queued after the process began following the queue: yt-dlp is still downloading it.
        var live = await host.SeedAsync(options =>
        {
            options.Handle = string.Empty;
            options.SourceType = SourceTypes.YouTube;
        });

        await host.Tracker.RecoverAsync(CancellationToken.None);

        (await host.ItemAsync(live.QueueItemId)).State.Should().Be(QueueItemState.Queued);
    }

    [Fact]
    public void The_allowance_for_a_youtube_grab_without_a_handle_is_longer_than_the_longest_ytdlp_timeout()
    {
        QueueOptions.HandlelessGrabTimeoutMinutes.Should().BeGreaterThan(3600 / 60, "yt-dlp may run for up to 3600 s");
    }

    [Fact]
    public async Task Fails_a_grab_the_peer_queues_us_for()
    {
        await using var host = await QueueTestHost.CreateAsync();
        var seed = await host.SeedAsync(options =>
        {
            options.State = QueueItemState.RemotelyQueued;
            options.StateChangedAt = host.Time.GetUtcNow().UtcDateTime.AddMinutes(-31);
        });

        host.Source.Status = new DownloadStatus(DownloadState.RemotelyQueued, 0, 0, 10_000, 5);

        await host.Tracker.RunCycleAsync(CancellationToken.None);

        await host.ShouldHaveFailedAsync(seed, "Waited 30 min in the peer's queue (place 5)");
    }

    [Fact]
    public async Task Fails_a_grab_that_stalled()
    {
        await using var host = await QueueTestHost.CreateAsync();
        var seed = await host.SeedAsync(options =>
        {
            options.State = QueueItemState.Downloading;
            options.Progress = 0.42;
            options.StateChangedAt = host.Time.GetUtcNow().UtcDateTime.AddMinutes(-6);
            options.LastProgressAt = host.Time.GetUtcNow().UtcDateTime.AddMinutes(-6);
        });

        host.Source.Status = new DownloadStatus(DownloadState.Downloading, 0.42, 0);

        await host.Tracker.RunCycleAsync(CancellationToken.None);

        await host.ShouldHaveFailedAsync(seed, "Stalled at 42 %");
    }

    [Fact]
    public async Task A_download_that_leaves_the_peers_queue_is_not_stalled_on_its_first_poll()
    {
        await using var host = await QueueTestHost.CreateAsync();
        var seed = await host.SeedAsync(options =>
        {
            options.State = QueueItemState.RemotelyQueued;
            options.StateChangedAt = host.Time.GetUtcNow().UtcDateTime.AddMinutes(-20);
            options.LastProgressAt = host.Time.GetUtcNow().UtcDateTime.AddMinutes(-20);
        });

        host.Source.Status = new DownloadStatus(DownloadState.Downloading, 0, 0, 10_000_000);

        await host.Tracker.RunCycleAsync(CancellationToken.None);

        var item = await host.ItemAsync(seed.QueueItemId);
        item.State.Should().Be(QueueItemState.Downloading, "the stall clock starts when the download does");
        host.Source.Cancels.Should().BeEmpty();
    }

    [Fact]
    public async Task A_slow_download_that_moves_less_than_a_percent_per_poll_is_not_stalled()
    {
        await using var host = await QueueTestHost.CreateAsync();
        const long Size = 10_000_000; // the seed's size
        var seed = await host.SeedAsync(options =>
        {
            options.State = QueueItemState.Downloading;
            options.BytesTransferred = 1_000_000;
            options.LastProgressAt = host.Time.GetUtcNow().UtcDateTime;
        });

        // 0.1 % per 10 s poll for 8 minutes: below the broadcast threshold every single time, but
        // always moving — longer than the 5-minute stall timeout.
        var bytes = 1_000_000L;
        for (var poll = 0; poll < 48; poll++)
        {
            bytes += Size / 1000;
            host.Time.Advance(TimeSpan.FromSeconds(10));
            host.Source.Status = new DownloadStatus(DownloadState.Downloading, (double)bytes / Size, bytes, Size);

            await host.Tracker.RunCycleAsync(CancellationToken.None);
        }

        var item = await host.ItemAsync(seed.QueueItemId);
        item.State.Should().Be(QueueItemState.Downloading);
        item.BytesTransferred.Should().Be(bytes, "every poll's progress is written down");
        host.Source.Cancels.Should().BeEmpty();
    }

    [Fact]
    public async Task Stops_asking_for_candidates_once_the_attempt_budget_is_spent()
    {
        await using var host = await QueueTestHost.CreateAsync();
        var seed = await host.SeedAsync(options =>
        {
            options.Attempt = host.Search.MaxAutoAttemptsPerSearch;
            options.StateChangedAt = host.Time.GetUtcNow().UtcDateTime.AddMinutes(-11);
        });

        host.Source.Status = new DownloadStatus(DownloadState.Queued, 0, 0);

        await host.Tracker.RunCycleAsync(CancellationToken.None);

        host.SearchService.Grabs.Should().BeEmpty();

        var item = await host.ItemAsync(seed.QueueItemId);
        item.State.Should().Be(QueueItemState.Failed);
        item.Message.Should().Be("Peer did not respond (no more candidates)");
    }

    [Fact]
    public async Task Leaves_the_item_for_the_next_cycle_when_the_source_throws()
    {
        await using var host = await QueueTestHost.CreateAsync();
        var seed = await host.SeedAsync();

        host.Source.StatusFailure = new InvalidOperationException("slskd is not answering");

        await host.Tracker.RunCycleAsync(CancellationToken.None);

        var item = await host.ItemAsync(seed.QueueItemId);
        item.State.Should().Be(QueueItemState.Queued);
        item.Message.Should().BeNull();

        host.Source.Cancels.Should().BeEmpty();
        host.Import.Imports.Should().BeEmpty();
        host.Events.Of<QueueItemChangedEvent>().Should().BeEmpty();
    }

    [Fact]
    public async Task Recovers_an_item_left_mid_import_by_a_previous_run()
    {
        await using var host = await QueueTestHost.CreateAsync();
        var seed = await host.SeedAsync(options =>
        {
            options.State = QueueItemState.Importing;
            options.CreateDownload = true;
        });

        await host.Tracker.RecoverAsync(CancellationToken.None);

        var item = await host.ItemAsync(seed.QueueItemId);
        item.State.Should().Be(QueueItemState.Completed);
        item.Message.Should().Be("recovered after restart");
        item.NextCheckAt.Should().BeNull();

        var history = await host.HistoryAsync();
        history.Should().ContainSingle();
        history[0].EventType.Should().Be(HistoryEventType.Failed);
        history[0].Data.Should().Contain("recovered after restart");
    }

    [Fact]
    public async Task Records_the_file_an_interrupted_import_had_already_placed()
    {
        await using var host = await QueueTestHost.CreateAsync();
        var seed = await host.SeedAsync(options =>
        {
            options.State = QueueItemState.Importing;
            options.WithDownloadPath = true;
            options.WithAlbum = true;
        });

        // The import moved the file into the library and stopped before it saved: the download is
        // gone, and the file sits at the destination the song's template names.
        var landed = await host.LandFileAsync(seed, "flac");
        File.SetLastWriteTimeUtc(landed, host.Time.GetUtcNow().UtcDateTime.AddMinutes(1));

        await host.Tracker.RecoverAsync(CancellationToken.None);

        var item = await host.ItemAsync(seed.QueueItemId);
        item.State.Should().Be(QueueItemState.Imported, "the item must not be reset to grab the next candidate");
        item.Message.Should().Contain("already been placed");

        var file = await host.SongFileAsync(seed.SongId);
        file.Should().NotBeNull();
        file!.Path.Should().Be(landed);
        file.Codec.Should().Be("flac");

        var history = await host.HistoryAsync();
        history.Should().ContainSingle().Which.EventType.Should().Be(HistoryEventType.Imported);
    }

    [Fact]
    public async Task Records_the_placed_replacement_of_a_reference_file_and_leaves_the_users_file_alone()
    {
        await using var host = await QueueTestHost.CreateAsync();
        var seed = await host.SeedAsync(options =>
        {
            options.State = QueueItemState.Importing;
            options.WithDownloadPath = true;
            options.WithAlbum = true;
        });

        // The song was held by the user's rip (DECISIONS build session 14 #32), and the import of its
        // replacement stopped between placing the file and recording it.
        var userFile = Path.Combine(Path.GetTempPath(), $"wondarr-rip-{Guid.NewGuid():N}.mp3");
        await File.WriteAllTextAsync(userFile, "the user's rip");
        await host.AddSongFileAsync(seed.SongId, userFile, SourceTypes.Reference, SeedData.Opus160QualityId);

        try
        {
            var landed = await host.LandFileAsync(seed, "flac");
            File.SetLastWriteTimeUtc(landed, host.Time.GetUtcNow().UtcDateTime.AddMinutes(1));

            await host.Tracker.RecoverAsync(CancellationToken.None);

            (await host.ItemAsync(seed.QueueItemId)).State.Should().Be(QueueItemState.Imported);

            var file = await host.SongFileAsync(seed.SongId);
            file!.Path.Should().Be(landed);
            file.SourceType.Should().Be(SourceTypes.Soulseek);
            (await File.ReadAllTextAsync(userFile)).Should().Be("the user's rip", "recovery only rewrites the song's row");
        }
        finally
        {
            File.Delete(userFile);
        }
    }

    [Fact]
    public async Task Records_the_landed_file_over_a_reference_file_linked_after_the_queue_was_read()
    {
        await using var host = await QueueTestHost.CreateAsync();
        var seed = await host.SeedAsync(options =>
        {
            options.State = QueueItemState.Importing;
            options.WithDownloadPath = true;
            options.WithAlbum = true;
        });

        var landed = await host.LandFileAsync(seed, "flac");
        File.SetLastWriteTimeUtc(landed, host.Time.GetUtcNow().UtcDateTime.AddMinutes(1));

        // The song had no file when recovery read it; a reference scan links one before the record.
        var userFile = Path.Combine(Path.GetTempPath(), $"wondarr-rip-{Guid.NewGuid():N}.mp3");
        host.Probe.OnProbe = _ => host.AddSongFileAsync(seed.SongId, userFile, SourceTypes.Reference, SeedData.Opus160QualityId);

        await host.Tracker.RecoverAsync(CancellationToken.None);

        (await host.ItemAsync(seed.QueueItemId)).State.Should().Be(QueueItemState.Imported);

        var file = await host.SongFileAsync(seed.SongId);
        file!.Path.Should().Be(landed, "the reference file the scan linked is taken over, as any grab replaces it");
        file.SourceType.Should().Be(SourceTypes.Soulseek);

        (await host.HistoryAsync()).Should().ContainSingle().Which.EventType.Should().Be(HistoryEventType.Upgraded);
    }

    [Fact]
    public async Task One_item_failing_to_record_does_not_stop_the_next_being_recovered()
    {
        await using var host = await QueueTestHost.CreateAsync();
        var first = await host.SeedAsync(options =>
        {
            options.State = QueueItemState.Importing;
            options.WithDownloadPath = true;
            options.WithAlbum = true;
        });
        var second = await host.SeedAsync(options =>
        {
            options.State = QueueItemState.Importing;
            options.WithDownloadPath = true;
            options.WithAlbum = true;
        });

        var landed = await host.LandFileAsync(first, "flac");
        File.SetLastWriteTimeUtc(landed, host.Time.GetUtcNow().UtcDateTime.AddMinutes(1));

        // The first record breaks partway (the probe is the first thing it does); recovery must reset
        // that item and still go on to the second.
        var calls = 0;
        host.Probe.OnProbe = _ => ++calls == 1
            ? throw new IOException("the share went away")
            : Task.CompletedTask;

        await host.Tracker.RecoverAsync(CancellationToken.None);

        var failed = await host.ItemAsync(first.QueueItemId);
        failed.State.Should().Be(QueueItemState.Completed, "an item whose record failed is reset like any other");
        failed.Message.Should().Be("recovered after restart");
        (await host.SongFileAsync(first.SongId)).Should().BeNull();

        (await host.ItemAsync(second.QueueItemId)).State.Should().Be(QueueItemState.Imported);
        (await host.SongFileAsync(second.SongId))!.Path.Should().Be(landed);

        (await host.HistoryAsync()).Select(entry => entry.EventType)
            .Should().BeEquivalentTo([HistoryEventType.Failed, HistoryEventType.Imported]);
    }

    [Fact]
    public async Task Records_an_upgrade_that_landed_at_the_path_the_songs_own_file_row_names()
    {
        await using var host = await QueueTestHost.CreateAsync();
        var seed = await host.SeedAsync(options =>
        {
            options.State = QueueItemState.Importing;
            options.WithDownloadPath = true;
            options.WithAlbum = true;
        });

        // An in-place upgrade: the placer recycled the old file and put the new one at the very same
        // path, so the song's row still points at it when the import stops before recording.
        var landed = await host.LandFileAsync(seed, "flac");
        File.SetLastWriteTimeUtc(landed, host.Time.GetUtcNow().UtcDateTime.AddMinutes(1));
        await host.AddSongFileAsync(seed.SongId, landed, SourceTypes.Soulseek, SeedData.Opus160QualityId);

        await host.Tracker.RecoverAsync(CancellationToken.None);

        (await host.ItemAsync(seed.QueueItemId)).State.Should().Be(QueueItemState.Imported);

        var file = await host.SongFileAsync(seed.SongId);
        file!.Path.Should().Be(landed);
        file.Codec.Should().Be("flac");
        file.QualityId.Should().NotBe(SeedData.Opus160QualityId, "the row carries the upgraded file's quality");
    }

    [Fact]
    public async Task Does_not_record_the_songs_own_old_file_when_it_predates_the_import()
    {
        await using var host = await QueueTestHost.CreateAsync();
        var seed = await host.SeedAsync(options =>
        {
            options.State = QueueItemState.Importing;
            options.WithDownloadPath = true;
            options.WithAlbum = true;
        });

        var landed = await host.LandFileAsync(seed, "flac");
        File.SetLastWriteTimeUtc(landed, host.Time.GetUtcNow().UtcDateTime.AddMinutes(-30));
        await host.AddSongFileAsync(seed.SongId, landed, SourceTypes.Soulseek, SeedData.Opus160QualityId);

        await host.Tracker.RecoverAsync(CancellationToken.None);

        (await host.ItemAsync(seed.QueueItemId)).State.Should().Be(QueueItemState.Completed);
        (await host.SongFileAsync(seed.SongId))!.QualityId.Should().Be(SeedData.Opus160QualityId);
    }

    [Fact]
    public async Task Does_not_record_a_file_another_song_already_owns()
    {
        await using var host = await QueueTestHost.CreateAsync();
        var first = await host.SeedAsync(options =>
        {
            options.State = QueueItemState.Importing;
            options.WithDownloadPath = true;
            options.WithAlbum = true;
        });
        var other = await host.SeedAsync(options => options.WithAlbum = true);

        // A recent file at the first song's destination that the other song's row points at.
        var landed = await host.LandFileAsync(first, "flac");
        File.SetLastWriteTimeUtc(landed, host.Time.GetUtcNow().UtcDateTime.AddMinutes(1));
        await host.AddSongFileAsync(other.SongId, landed);

        await host.Tracker.RecoverAsync(CancellationToken.None);

        (await host.ItemAsync(first.QueueItemId)).State.Should().Be(QueueItemState.Completed);
        (await host.SongFileAsync(first.SongId)).Should().BeNull("the file is not this song's");
        (await host.SongFileAsync(other.SongId))!.Path.Should().Be(landed);
    }

    [Fact]
    public async Task Ranks_a_recovered_file_by_what_the_probe_measures_not_what_the_candidate_claimed()
    {
        await using var host = await QueueTestHost.CreateAsync();
        var info = new MediaInfo("mp3", "mp3", 320, 44_100, null, 2, 369_000, false, 9_000_000);
        host.Probe.Result = new MediaProbeResult(true, info, null);

        var seed = await host.SeedAsync(options =>
        {
            options.State = QueueItemState.Importing;
            options.WithDownloadPath = true;
            options.WithAlbum = true;
        });

        var landed = await host.LandFileAsync(seed, "flac");
        File.SetLastWriteTimeUtc(landed, host.Time.GetUtcNow().UtcDateTime.AddMinutes(1));

        await host.Tracker.RecoverAsync(CancellationToken.None);

        var file = await host.SongFileAsync(seed.SongId);
        file!.QualityId.Should().Be(MeasuredQuality.FromMediaInfo(info));
        file.QualityId.Should().NotBe(36, "36 is only what the candidate was thought to be");
    }

    [Fact]
    public async Task Resets_an_importing_item_when_the_download_is_gone_but_nothing_landed()
    {
        await using var host = await QueueTestHost.CreateAsync();
        var seed = await host.SeedAsync(options =>
        {
            options.State = QueueItemState.Importing;
            options.WithDownloadPath = true;
            options.WithAlbum = true;
        });

        await host.Tracker.RecoverAsync(CancellationToken.None);

        (await host.ItemAsync(seed.QueueItemId)).State.Should().Be(QueueItemState.Completed);
        (await host.SongFileAsync(seed.SongId)).Should().BeNull();
    }

    [Fact]
    public async Task Resets_an_importing_item_when_the_file_at_the_destination_is_older_than_the_import()
    {
        await using var host = await QueueTestHost.CreateAsync();
        var seed = await host.SeedAsync(options =>
        {
            options.State = QueueItemState.Importing;
            options.WithDownloadPath = true;
            options.WithAlbum = true;
        });

        // Somebody else's file with the same name was there before this import began.
        var existing = await host.LandFileAsync(seed, "flac");
        File.SetLastWriteTimeUtc(existing, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        await host.Tracker.RecoverAsync(CancellationToken.None);

        (await host.ItemAsync(seed.QueueItemId)).State.Should().Be(QueueItemState.Completed);
        (await host.SongFileAsync(seed.SongId)).Should().BeNull();
    }

    [Fact]
    public async Task A_wake_runs_a_cycle_without_the_clock_moving()
    {
        await using var host = await QueueTestHost.CreateAsync();
        await host.SeedAsync();

        host.Source.Status = new DownloadStatus(DownloadState.Downloading, 0.25, 2_500);

        // The first cycle runs on start; the second one only happens because the tracker was woken,
        // because with the clock stopped the poll's own wait never runs out.
        var first = host.Source.NextStatusCall();
        await host.Tracker.StartAsync(CancellationToken.None);
        await first.WaitAsync(TimeSpan.FromSeconds(10));

        var second = host.Source.NextStatusCall();
        host.Tracker.Wake();
        await second.WaitAsync(TimeSpan.FromSeconds(10));

        await host.Tracker.StopAsync(CancellationToken.None);

        host.Source.StatusCalls.Should().Be(2);
    }
}

/// <summary>
/// One test's worth of queue polling: a real SQLite database, a fake clock, a scripted source, a
/// scripted import service and a scripted search, next to the real queue and peer-reputation services.
/// </summary>
internal sealed class QueueTestHost : IAsyncDisposable
{
    private readonly SqliteTestDatabase _database;
    private readonly ServiceProvider _services;
    private readonly string _downloads;

    private QueueTestHost(SqliteTestDatabase database, ServiceProvider services, FakeTimeProvider time, string downloads)
    {
        _database = database;
        _services = services;
        _downloads = downloads;
        Time = time;
    }

    /// <summary>The temp database the host runs on.</summary>
    public SqliteTestDatabase Database => _database;

    /// <summary>The fake clock the tracker and the database read; it starts at 2026-09-29T12:00Z.</summary>
    public FakeTimeProvider Time { get; }

    /// <summary>The probe the restart check measures a landed file with.</summary>
    public FakeMediaProbe Probe { get; private init; } = null!;

    /// <summary>The default library's root, inside the test's own temp folder.</summary>
    public string LibraryRoot { get; private init; } = string.Empty;

    /// <summary>The poll intervals and timeouts every test runs with.</summary>
    public QueueOptions Options { get; private init; } = new();

    /// <summary>The attempt budget.</summary>
    public SearchOptions Search { get; private init; } = new();

    /// <summary>The import options the queue actions read (<c>import.clean_leftover_folders</c>); a test may change them.</summary>
    public ImportOptions ImportOptions { get; private init; } = null!;

    /// <summary>The scripted source.</summary>
    public FakeQueueSourceProvider Source { get; private init; } = null!;

    /// <summary>The scripted import service.</summary>
    public FakeQueueImportService Import { get; private init; } = null!;

    /// <summary>The scripted search.</summary>
    public FakeQueueSearchService SearchService { get; private init; } = null!;

    /// <summary>The event aggregator, which records what was published.</summary>
    public RecordingEventAggregator Events { get; private init; } = null!;

    /// <summary>The poll under test.</summary>
    public QueueTracker Tracker => _services.GetRequiredService<QueueTracker>();

    /// <summary>What the user can do to the queue.</summary>
    public IQueueActions Actions => _services.GetRequiredService<IQueueActions>();

    /// <summary>
    /// Has <see cref="Actions"/>' own context read the item now, so that it still believes what it read
    /// when something else has changed the row since.
    /// </summary>
    /// <param name="queueItemId">The item to read.</param>
    public Task ReadForActionsAsync(long queueItemId) =>
        _services.GetRequiredService<WondarrDbContext>().QueueItems.SingleAsync(item => item.Id == queueItemId);

    /// <summary>Writes one item's state, as another scope would.</summary>
    /// <param name="queueItemId">The item to change.</param>
    /// <param name="state">Its new state.</param>
    public async Task SetStateAsync(long queueItemId, QueueItemState state)
    {
        await using var context = _database.CreateContext(Time);

        await context.QueueItems
            .Where(item => item.Id == queueItemId)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.State, state));
    }

    /// <summary>Builds a host over a fresh database and a fresh downloads folder.</summary>
    /// <param name="configure">Changes the poll intervals and timeouts.</param>
    /// <param name="configureSearch">Changes the attempt budget.</param>
    public static async Task<QueueTestHost> CreateAsync(
        Action<QueueOptions>? configure = null,
        Action<SearchOptions>? configureSearch = null)
    {
        var database = new SqliteTestDatabase();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 9, 29, 12, 0, 0, TimeSpan.Zero));
        await database.MigrateAsync(time);

        var options = new QueueOptions();
        configure?.Invoke(options);

        var search = new SearchOptions();
        configureSearch?.Invoke(search);

        var downloads = Path.Combine(Path.GetTempPath(), "wondarr-queue-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(downloads);

        var libraryRoot = Path.Combine(downloads, "library").Replace('\\', '/');
        Directory.CreateDirectory(libraryRoot);

        await using (var seedContext = database.CreateContext(time))
        {
            var seeded = await seedContext.Libraries.SingleAsync(entry => entry.Id == SeedData.DefaultLibraryId);
            seeded.RootPath = libraryRoot;
            await seedContext.SaveChangesAsync();
        }

        var source = new FakeQueueSourceProvider();
        var import = new FakeQueueImportService();
        var searchService = new FakeQueueSearchService { Next = 99 };
        var events = new RecordingEventAggregator();
        var importOptions = new ImportOptions();

        // The import service under test is a fake, but what it does to the item is not: it marks the
        // row Imported, which is what takes the item out of the queue.
        import.OnImport = async queueItemId =>
        {
            await using var context = database.CreateContext(time);

            var item = await context.QueueItems.FirstOrDefaultAsync(entry => entry.Id == queueItemId);

            if (item is not null)
            {
                item.State = QueueItemState.Imported;
                item.StateChangedAt = time.GetUtcNow().UtcDateTime;
                item.FinishedAt = time.GetUtcNow().UtcDateTime;
            }

            await context.SaveChangesAsync();

            return ImportOutcome.Imported;
        };

        var services = new ServiceCollection();

        services.AddLogging();
        services.AddSingleton<TimeProvider>(time);
        services.AddSingleton<IOptionsMonitor<QueueOptions>>(new TestOptionsMonitor<QueueOptions>(options));
        services.AddSingleton<IOptionsMonitor<SearchOptions>>(new TestOptionsMonitor<SearchOptions>(search));
        services.AddSingleton<IOptionsMonitor<ImportOptions>>(new TestOptionsMonitor<ImportOptions>(importOptions));
        services.AddSingleton<ISourceProvider>(source);
        services.AddSingleton<IImportService>(import);
        services.AddSingleton<ISongSearchService>(searchService);
        services.AddSingleton<IEventAggregator>(events);
        var probe = new FakeMediaProbe();
        services.AddSingleton<IMediaProbe>(probe);
        services.AddSingleton<ISongFileLock>(new SongFileLock());
        services.AddDbContext<WondarrDbContext>(builder => builder
            .UseSqlite($"Data Source={database.FilePath}")
            .UseSnakeCaseNamingConvention());
        services.AddScoped<IQueueService, QueueService>();
        services.AddScoped<IQueueActions, QueueActions>();
        services.AddScoped<ISoulseekUserService, SoulseekUserService>();
        services.AddScoped<IBlocklistService, BlocklistService>();
        services.AddSingleton<QueueTracker>();
        services.AddSingleton<IQueueTracker>(provider => provider.GetRequiredService<QueueTracker>());

        var host = new QueueTestHost(database, services.BuildServiceProvider(), time, downloads)
        {
            LibraryRoot = libraryRoot,
            Probe = probe,
            Options = options,
            Search = search,
            ImportOptions = importOptions,
            Source = source,
            Import = import,
            SearchService = searchService,
            Events = events,
        };

        return host;
    }

    /// <summary>Inserts one grab, and - when asked - the file it downloaded.</summary>
    /// <param name="configure">Changes what the grab looks like.</param>
    public async Task<QueueSeed> SeedAsync(Action<QueueSeedOptions>? configure = null)
    {
        var options = new QueueSeedOptions();
        configure?.Invoke(options);

        await using var context = _database.CreateContext(Time);

        var artist = new Artist { Name = "Daft Punk", SortName = "Daft Punk" };
        context.Artists.Add(artist);
        await context.SaveChangesAsync();

        var song = new Song
        {
            Title = "Get Lucky",
            ArtistCredit = artist.Name,
            PrimaryArtistId = artist.Id,
            QualityProfileId = SeedData.StandardProfileId,
            LibraryId = SeedData.DefaultLibraryId,
            AddedBy = "api",
        };

        context.Songs.Add(song);
        await context.SaveChangesAsync();

        if (options.WithAlbum)
        {
            context.SongArtists.Add(new SongArtist
            {
                SongId = song.Id,
                ArtistId = artist.Id,
                Role = ArtistRole.Main,
                Position = 1,
            });

            context.AlbumContexts.Add(new AlbumContext
            {
                SongId = song.Id,
                Kind = AlbumContextKind.Album,
                AlbumTitle = "Random Access Memories",
                AlbumArtist = artist.Name,
                AlbumKey = "album-" + song.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                TrackNo = 8,
                TotalTracks = 13,
                Date = "2013-05-17",
            });

            await context.SaveChangesAsync();
        }

        var run = new SearchRun
        {
            SongId = song.Id,
            Trigger = SearchTrigger.Automatic,
            StartedAt = Time.GetUtcNow().UtcDateTime,
        };

        context.SearchRuns.Add(run);
        await context.SaveChangesAsync();

        var candidate = new CandidateRecord
        {
            SearchRunId = run.Id,
            SongId = song.Id,
            SourceType = options.SourceType,
            BlocklistKey = BlocklistKeys.Soulseek(options.Provider, options.RemotePath),
            DisplayName = "08 - Get Lucky.flac",
            RemotePath = options.RemotePath,
            Provider = options.Provider,
            QualityId = 36,
            SizeBytes = 10_000_000,
            DurationMs = 369_000,
            Score = 900,
            Accepted = true,
            Grabbed = true,
        };

        context.Candidates.Add(candidate);
        await context.SaveChangesAsync();

        var directory = Path.Combine(_downloads, "wondarr", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        var downloadPath = Path.Combine(directory, options.DownloadName);

        if (options.CreateDownload)
        {
            await File.WriteAllBytesAsync(downloadPath, new byte[64]);
        }

        var now = Time.GetUtcNow().UtcDateTime;

        var item = new QueueItem
        {
            SongId = song.Id,
            CandidateId = candidate.Id,
            SearchRunId = run.Id,
            SourceType = options.SourceType,
            Handle = options.Handle,
            Destination = "wondarr/" + Path.GetFileName(directory),
            State = options.State,
            Progress = options.Progress,
            BytesTransferred = options.BytesTransferred,
            Attempt = options.Attempt,
            SizeBytes = 10_000_000,
            DownloadPath = options.CreateDownload || options.WithDownloadPath ? downloadPath : null,
            StateChangedAt = options.StateChangedAt ?? now,
            LastProgressAt = options.LastProgressAt ?? now,
            NextCheckAt = options.NextCheckAt,
        };

        context.QueueItems.Add(item);
        await context.SaveChangesAsync();

        return new QueueSeed(song.Id, item.Id, run.Id, candidate.Id, directory, downloadPath);
    }

    /// <summary>Gives one item a destination (and, when given, a download path) of the test's choosing.</summary>
    /// <param name="queueItemId">The item's id.</param>
    /// <param name="destination">The destination to store.</param>
    /// <param name="downloadPath">The download path to store, or <see langword="null"/> to leave it as it is.</param>
    public async Task SetDestinationAsync(long queueItemId, string destination, string? downloadPath = null)
    {
        await using var context = _database.CreateContext(Time);

        var item = await context.QueueItems.SingleAsync(entry => entry.Id == queueItemId);
        item.Destination = destination;

        if (downloadPath is not null)
        {
            item.DownloadPath = downloadPath;
        }

        await context.SaveChangesAsync();
    }

    /// <summary>Reads one item back, untracked.</summary>
    /// <param name="queueItemId">The item's id.</param>
    public async Task<QueueItem> ItemAsync(long queueItemId)
    {
        await using var context = _database.CreateContext(Time);

        return await context.QueueItems.AsNoTracking().SingleAsync(item => item.Id == queueItemId);
    }

    /// <summary>
    /// Writes a file where the song's naming template puts it, as an import that moved the file and
    /// stopped would have left it, and returns its path.
    /// </summary>
    /// <param name="seed">The grab whose song the file is for.</param>
    /// <param name="extension">The extension the file lands under.</param>
    public async Task<string> LandFileAsync(QueueSeed seed, string extension)
    {
        await using var context = _database.CreateContext(Time);

        var song = await context.Songs
            .Include(candidate => candidate.AlbumContext)
            .Include(candidate => candidate.Artists).ThenInclude(credit => credit.Artist)
            .SingleAsync(candidate => candidate.Id == seed.SongId);
        var library = await context.Libraries.SingleAsync(candidate => candidate.Id == song.LibraryId);
        var quality = await context.Qualities.SingleAsync(candidate => candidate.Id == 36);

        var relative = LibraryOrganizer.RelativePathFor(
            song,
            song.AlbumContext!,
            song.Artists[0].Artist,
            new MediaInfo(extension, extension, null, null, null, null, 0, true, 0),
            quality,
            SourceTypes.Soulseek,
            library,
            extension);

        var path = Path.GetFullPath(
            Path.Combine(library.RootPath, relative.Replace('/', Path.DirectorySeparatorChar) + "." + extension));

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, new byte[64]);

        return path;
    }

    /// <summary>Gives a song a file row at <paramref name="path"/>, as if it owned that file.</summary>
    /// <param name="songId">The song's id.</param>
    /// <param name="path">The file the song owns.</param>
    public async Task AddSongFileAsync(long songId, string path, string sourceType = SourceTypes.Soulseek, long qualityId = 36)
    {
        await using var context = _database.CreateContext(Time);

        context.SongFiles.Add(new SongFile
        {
            SongId = songId,
            Path = path,
            Codec = "flac",
            Container = "flac",
            QualityId = qualityId,
            SourceType = sourceType,
            ImportedAt = Time.GetUtcNow().UtcDateTime,
        });

        await context.SaveChangesAsync();
    }

    /// <summary>The song's file row, or <see langword="null"/> when it has none.</summary>
    /// <param name="songId">The song's id.</param>
    public async Task<SongFile?> SongFileAsync(long songId)
    {
        await using var context = _database.CreateContext(Time);

        return await context.SongFiles.AsNoTracking().FirstOrDefaultAsync(file => file.SongId == songId);
    }

    /// <summary>Reads the item back, or <see langword="null"/> when the row is gone.</summary>
    /// <param name="queueItemId">The item's id.</param>
    public async Task<QueueItem?> FindItemAsync(long queueItemId)
    {
        await using var context = _database.CreateContext(Time);

        return await context.QueueItems.AsNoTracking().FirstOrDefaultAsync(item => item.Id == queueItemId);
    }

    /// <summary>Every history row, oldest first.</summary>
    public async Task<List<HistoryItem>> HistoryAsync()
    {
        await using var context = _database.CreateContext(Time);

        return await context.History.AsNoTracking().OrderBy(item => item.Id).ToListAsync();
    }

    /// <summary>Every blocklist row.</summary>
    public async Task<List<BlocklistItem>> BlocklistAsync()
    {
        await using var context = _database.CreateContext(Time);

        return await context.Blocklist.AsNoTracking().ToListAsync();
    }

    /// <summary>The blocklist key a candidate row carries.</summary>
    /// <param name="candidateId">The candidate's id.</param>
    public async Task<string> CandidateKeyAsync(long candidateId)
    {
        await using var context = _database.CreateContext(Time);

        return (await context.Candidates.AsNoTracking().SingleAsync(candidate => candidate.Id == candidateId)).BlocklistKey;
    }

    /// <summary>One search run, read back.</summary>
    /// <param name="searchRunId">The run's id.</param>
    public async Task<SearchRun> SearchRunAsync(long searchRunId)
    {
        await using var context = _database.CreateContext(Time);

        return await context.SearchRuns.AsNoTracking().SingleAsync(run => run.Id == searchRunId);
    }

    /// <summary>Gives a seeded run the outcome its search ended with.</summary>
    /// <param name="searchRunId">The run's id.</param>
    /// <param name="outcome">How the run ended.</param>
    public async Task SetRunOutcomeAsync(long searchRunId, SearchOutcome outcome)
    {
        await using var context = _database.CreateContext(Time);

        var run = await context.SearchRuns.SingleAsync(entry => entry.Id == searchRunId);
        run.Outcome = outcome;
        run.Message = "Grabbed candidate.";
        await context.SaveChangesAsync();
    }

    /// <summary>The keys a search for this song reads as blocked, as the search service asks for them.</summary>
    /// <param name="sourceType">The source the keys belong to.</param>
    /// <param name="songId">The song being searched for.</param>
    public async Task<IReadOnlySet<string>> ActiveBlocklistKeysAsync(string sourceType, long songId)
    {
        await using var scope = _services.CreateAsyncScope();

        return await scope.ServiceProvider.GetRequiredService<IBlocklistService>()
            .GetActiveKeysAsync(sourceType, songId, CancellationToken.None);
    }

    /// <summary>The peer rows, keyed by username.</summary>
    /// <param name="username">The peer's name.</param>
    public async Task<SoulseekUser?> PeerAsync(string username)
    {
        await using var context = _database.CreateContext(Time);

        return await context.SoulseekUsers.AsNoTracking().FirstOrDefaultAsync(user => user.Username == username);
    }

    /// <summary>Asserts everything a failed grab has to leave behind.</summary>
    /// <param name="seed">The grab that failed.</param>
    /// <param name="message">The message the user reads.</param>
    public async Task ShouldHaveFailedAsync(QueueSeed seed, string message)
    {
        var item = await ItemAsync(seed.QueueItemId);
        item.State.Should().Be(QueueItemState.Failed);
        item.Message.Should().Be(message);
        item.FinishedAt.Should().NotBeNull();

        Source.Cancels.Should().ContainSingle(handle => handle.SourceType == SourceTypes.Soulseek);
        Source.Cancels.Should().NotContain(handle => handle.Value.Length == 0);

        var history = await HistoryAsync();
        history.Should().ContainSingle();
        history[0].EventType.Should().Be(HistoryEventType.Failed);

        var data = JsonDocument.Parse(history[0].Data).RootElement;
        data.GetProperty("message").GetString().Should().Be(item.Message);
        data.GetProperty("provider").GetString().Should().Be("peer");
        data.GetProperty("attempt").GetInt32().Should().Be(1);
        data.GetProperty("nextQueueItemId").GetString().Should().Be("99");

        var peer = await PeerAsync("peer");
        peer.Should().NotBeNull();
        peer!.Failures.Should().Be(1);

        // The peer is at fault, not the file: nothing is blocklisted, and the next candidate is tried.
        (await BlocklistAsync()).Should().BeEmpty();
        SearchService.Grabs.Should().Equal((seed.SearchRunId, 2));
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        _database.Dispose();

        if (Directory.Exists(_downloads))
        {
            Directory.Delete(_downloads, recursive: true);
        }
    }
}

/// <summary>What one <see cref="QueueTestHost.SeedAsync"/> produced.</summary>
/// <param name="SongId">The song's id.</param>
/// <param name="QueueItemId">The queue item's id.</param>
/// <param name="SearchRunId">The run the grab belongs to.</param>
/// <param name="CandidateId">The grabbed candidate's id.</param>
/// <param name="DownloadDirectory">The folder the source downloaded into.</param>
/// <param name="DownloadPath">Where the file landed.</param>
internal sealed record QueueSeed(
    long SongId,
    long QueueItemId,
    long SearchRunId,
    long CandidateId,
    string DownloadDirectory,
    string DownloadPath);

/// <summary>The knobs one seeded grab can be given.</summary>
internal sealed class QueueSeedOptions
{
    /// <summary>The state the grab is in.</summary>
    public QueueItemState State { get; set; } = QueueItemState.Queued;

    /// <summary>How far the download has got.</summary>
    public double Progress { get; set; }

    /// <summary>How many bytes have arrived.</summary>
    public long BytesTransferred { get; set; }

    /// <summary>Which automatic attempt this grab is.</summary>
    public int Attempt { get; set; } = 1;

    /// <summary>The source's opaque handle for the grab.</summary>
    public string Handle { get; set; } = "{\"username\":\"peer\",\"id\":\"transfer\"}";

    /// <summary>The peer that served the file.</summary>
    public string Provider { get; set; } = "peer";

    /// <summary>The file's path at the peer.</summary>
    public string RemotePath { get; set; } = "Music\\Daft Punk\\08 - Get Lucky.flac";

    /// <summary>The downloaded file's name.</summary>
    public string DownloadName { get; set; } = "08 - Get Lucky.flac";

    /// <summary>The source the grab went through.</summary>
    public string SourceType { get; set; } = SourceTypes.Soulseek;

    /// <summary>When the state last changed; "now" unless the test says otherwise.</summary>
    public DateTime? StateChangedAt { get; set; }

    /// <summary>When progress was last seen; "now" unless the test says otherwise.</summary>
    public DateTime? LastProgressAt { get; set; }

    /// <summary>When the poll should look again, when the item is waiting on something.</summary>
    public DateTime? NextCheckAt { get; set; }

    /// <summary>Whether the downloaded file exists on disk.</summary>
    public bool CreateDownload { get; set; }

    /// <summary>Whether the item carries a download path even without a file.</summary>
    public bool WithDownloadPath { get; set; }

    /// <summary>Whether the song gets an album context and a credit, so its library path can be worked out.</summary>
    public bool WithAlbum { get; set; }
}

/// <summary>A source that answers every status question the same way, and records what it was asked.</summary>
internal sealed class FakeQueueSourceProvider : ISourceProvider
{
    private readonly Queue<TaskCompletionSource> _waiters = new();

    /// <summary>What every status call returns.</summary>
    public DownloadStatus Status { get; set; } = new(DownloadState.Downloading, 0.1, 1_000);

    /// <summary>Thrown by every status call when set.</summary>
    public Exception? StatusFailure { get; set; }

    /// <summary>Thrown by every cancel call when set.</summary>
    public Exception? CancelFailure { get; set; }

    /// <summary>How many times the status was asked for.</summary>
    public int StatusCalls { get; private set; }

    /// <summary>Every handle that was cancelled.</summary>
    public List<GrabHandle> Cancels { get; } = [];

    /// <summary>Runs inside every status call, while the source is being asked.</summary>
    public Func<Task>? OnStatus { get; set; }

    /// <summary>Runs inside every cancel call, while the source is being asked.</summary>
    public Func<Task>? OnCancel { get; set; }

    /// <inheritdoc />
    public string SourceType { get; set; } = SourceTypes.Soulseek;

    /// <summary>Waits for the next status call.</summary>
    public Task NextStatusCall()
    {
        var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_waiters)
        {
            _waiters.Enqueue(waiter);
        }

        return waiter.Task;
    }

    /// <inheritdoc />
    public Task<(bool Available, string? Reason)> GetAvailabilityAsync(CancellationToken cancellationToken) =>
        Task.FromResult((true, (string?)null));

    /// <inheritdoc />
    public Task<SourceSearchResult> SearchAsync(SongSearchRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The queue poll does not search.");

    /// <inheritdoc />
    public Task<GrabHandle> GrabAsync(Candidate candidate, string destination, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The queue poll does not grab.");

    /// <inheritdoc />
    public async Task<DownloadStatus> GetStatusAsync(GrabHandle handle, CancellationToken cancellationToken)
    {
        StatusCalls++;

        lock (_waiters)
        {
            while (_waiters.Count > 0)
            {
                _waiters.Dequeue().TrySetResult();
            }
        }

        if (OnStatus is { } hook)
        {
            await hook();
        }

        return StatusFailure is { } failure ? throw failure : Status;
    }

    /// <inheritdoc />
    public Task CancelAsync(GrabHandle handle, CancellationToken cancellationToken)
    {
        Cancels.Add(handle);

        return CancelFailure is { } failure
            ? Task.FromException(failure)
            : OnCancel is { } hook ? hook()
            : Task.CompletedTask;
    }
}

/// <summary>An import service that records what it was handed and can act like the real one.</summary>
internal sealed class FakeQueueImportService : IImportService
{
    /// <summary>Every queue item the import was asked for.</summary>
    public List<long> Imports { get; } = [];

    /// <summary>What the import does with the item it was handed.</summary>
    public Func<long, Task<ImportOutcome>>? OnImport { get; set; }

    /// <inheritdoc />
    public Task<ImportOutcome> ImportAsync(long queueItemId, CancellationToken cancellationToken)
    {
        Imports.Add(queueItemId);

        return OnImport is { } hook
            ? hook(queueItemId)
            : Task.FromResult(ImportOutcome.Imported);
    }
}

/// <summary>A search service that records the next-attempt asks and returns scripted answers.</summary>
internal sealed class FakeQueueSearchService : ISongSearchService
{
    /// <summary>What <see cref="GrabBestAsync"/> returns.</summary>
    public long? Next { get; set; }

    /// <summary>Thrown by every <see cref="GrabBestAsync"/> call when set.</summary>
    public Exception? GrabFailure { get; set; }

    /// <summary>Every next-attempt ask, as the run and the attempt it was given.</summary>
    public List<(long SearchRunId, int Attempt)> Grabs { get; } = [];

    /// <inheritdoc />
    public Task<long?> GrabBestAsync(long searchRunId, int attempt, CancellationToken cancellationToken)
    {
        Grabs.Add((searchRunId, attempt));

        return GrabFailure is { } failure
            ? Task.FromException<long?>(failure)
            : Task.FromResult(Next);
    }

    /// <inheritdoc />
    public Task<SongSearchResult> SearchAsync(
        long songId,
        SearchTrigger trigger,
        bool grab,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("The queue poll does not search.");

    /// <inheritdoc />
    public Task<long> GrabCandidateAsync(long candidateRecordId, int attempt, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The queue poll grabs through the next attempt only.");

    /// <inheritdoc />
    public Task<SongSearchResult> JudgeAsync(
        long songId,
        IReadOnlyList<Candidate> candidates,
        SearchTrigger trigger,
        bool grab,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("Pushed releases are not part of this test.");
}
