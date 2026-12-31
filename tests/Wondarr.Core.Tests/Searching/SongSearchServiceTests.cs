using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Wondarr.Core.Decisions;
using Wondarr.Core.Domain;
using Wondarr.Core.Jobs;
using Wondarr.Core.Metadata;
using Wondarr.Core.Searching;
using Wondarr.Core.Sources;
using Xunit;

namespace Wondarr.Core.Tests.Searching;

public sealed class SongSearchServiceTests
{
    private static readonly CancellationToken Token = CancellationToken.None;

    /// <summary>The shape the service stores its JSON columns in: camelCase, enums as strings.</summary>
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    [Fact]
    public async Task Grabs_the_clean_candidate_and_records_the_live_and_radio_edit_rejections()
    {
        await using var host = await SearchTestHost.CreateAsync();
        var songId = await host.SeedSongAsync();

        host.Provider.Candidates.Add(SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha.flac"));
        host.Provider.Candidates.Add(SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha (Live).flac", VersionFlags.Live));
        host.Provider.Candidates.Add(SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha (Radio Edit).flac", VersionFlags.RadioEdit));

        var result = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: true, Token);

        result.Outcome.Should().Be(SearchOutcome.Grabbed);
        result.Decisions.Should().HaveCount(3);
        result.QueueItemId.Should().NotBeNull();

        var stored = await host.Runs.GetCandidatesAsync(result.SearchRunId, Token);
        stored.Should().HaveCount(3);
        stored.Count(record => record.Accepted).Should().Be(1);

        var grabbed = stored.Single(record => record.Grabbed);
        grabbed.DisplayName.Should().Be("Alpha.flac");
        grabbed.Accepted.Should().BeTrue();
        grabbed.Score.Should().BeGreaterThanOrEqualTo(850);

        stored
            .Where(record => !record.Accepted)
            .Should()
            .OnlyContain(record => record.Rejections.Contains("versionMismatch"))
            .And.HaveCount(2);

        host.Provider.Grabs.Should().ContainSingle();
        host.Provider.Grabs[0].Candidate.DisplayName.Should().Be("Alpha.flac");

        var item = (await host.Queue.GetActiveAsync(Token)).Single();
        item.Id.Should().Be(result.QueueItemId!.Value);
        item.State.Should().Be(QueueItemState.Queued);
        // The folder is named after a fresh guid, not the row id: the item and its folder are
        // written in one save, so a grab can never leave a queue item with no folder.
        item.Destination.Should().StartWith("wondarr/").And.HaveLength("wondarr/".Length + 32);
        item.Handle.Should().NotBeNull();

        var history = await host.Context.History.AsNoTracking().ToListAsync(Token);
        history.Should().ContainSingle();
        history[0].EventType.Should().Be(HistoryEventType.Grabbed);
        history[0].SongId.Should().Be(songId);
        history[0].QualityId.Should().Be(36);
        history[0].Data.Should().Contain("\"destination\"");

        var run = await host.Runs.GetLatestAsync(songId, Token);
        run!.Outcome.Should().Be(SearchOutcome.Grabbed);
        run.Queries.Should().Equal("aphex twin alpha");
        run.Sources.Should().Equal(SourceTypes.Soulseek);
    }

    [Fact]
    public async Task A_song_a_reference_file_identifies_is_never_grabbed()
    {
        await using var host = await SearchTestHost.CreateAsync();
        var songId = await host.SeedSongAsync();
        await host.SeedReferenceFileAsync(songId, ReferenceFileState.Identified);

        host.Provider.Candidates.Add(SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha.flac"));

        var result = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: true, Token);

        result.Outcome.Should().Be(SearchOutcome.Cancelled);
        result.QueueItemId.Should().BeNull();
        result.Message.Should().Contain("reference library");
        host.Provider.Requests.Should().BeEmpty();
        host.Provider.Grabs.Should().BeEmpty();
        (await host.Context.QueueItems.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_song_whose_reference_file_may_be_replaced_is_searched_for_and_grabbed()
    {
        await using var host = await SearchTestHost.CreateAsync();
        var byLibrary = await host.SeedSongAsync("Alpha");
        var byReplace = await host.SeedSongAsync("Beta");
        var owned = await host.SeedSongAsync("Gamma");

        await host.SeedHeldReferenceFileAsync(byLibrary, libraryReplaces: true);
        await host.SeedHeldReferenceFileAsync(byReplace, replace: true);
        await host.SeedHeldReferenceFileAsync(owned);

        host.Provider.Candidates.Add(SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha.flac"));

        (await host.Search.SearchAsync(byLibrary, SearchTrigger.Automatic, grab: true, Token)).Outcome
            .Should().Be(SearchOutcome.Grabbed, "its library replaces files below the cutoff");

        host.Provider.Candidates.Clear();
        host.Provider.Candidates.Add(SearchTestHost.Candidate("Music\\Aphex Twin\\Beta.flac"));

        (await host.Search.SearchAsync(byReplace, SearchTrigger.Upgrade, grab: true, Token)).Outcome
            .Should().Be(SearchOutcome.Grabbed, "the file was settled with Replace");

        var refused = await host.Search.SearchAsync(owned, SearchTrigger.Automatic, grab: true, Token);

        refused.Outcome.Should().Be(SearchOutcome.Cancelled, "nobody asked for this reference file to be replaced");
        refused.Message.Should().Be(SongSearchService.ReferenceOwnedMessage);
    }

    [Fact]
    public async Task A_song_that_got_a_managed_file_after_its_reference_row_was_identified_is_still_upgraded()
    {
        await using var host = await SearchTestHost.CreateAsync();
        var songId = await host.SeedSongAsync();
        await host.SeedReferenceFileAsync(songId, ReferenceFileState.Identified);
        await host.SeedFileAsync(songId, qualityId: 23);

        host.Provider.Candidates.Add(SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha.flac"));

        var result = await host.Search.SearchAsync(songId, SearchTrigger.Upgrade, grab: true, Token);

        result.SearchRunId.Should().BeGreaterThan(0, "the managed file is Wondarr's to upgrade");
        host.Provider.Requests.Should().NotBeEmpty();
    }

    [Fact]
    public async Task A_song_whose_reference_file_went_missing_is_searched_for_again()
    {
        await using var host = await SearchTestHost.CreateAsync();
        var songId = await host.SeedSongAsync();
        // The state a scan leaves once the grace period is over: the row is Missing and owns nothing,
        // and the song has no file.
        await host.SeedReferenceFileAsync(songId, ReferenceFileState.Missing, released: true);

        host.Provider.Candidates.Add(SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha.flac"));

        var result = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: true, Token);

        result.Outcome.Should().Be(SearchOutcome.Grabbed);
    }

    [Fact]
    public async Task A_song_a_reference_scan_linked_while_the_search_waited_for_a_slot_is_not_grabbed()
    {
        await using var host = await SearchTestHost.CreateAsync();
        var songId = await host.SeedSongAsync();

        host.Provider.Candidates.Add(SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha.flac"));
        var search = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: false, Token);
        search.SearchRunId.Should().BeGreaterThan(0);

        // The run is over and holds an accepted candidate; the user's own file shows up before the grab.
        await host.SeedReferenceFileAsync(songId, ReferenceFileState.Identified, withSongFile: true);

        (await host.Search.GrabBestAsync(search.SearchRunId, 1, Token)).Should().BeNull();
        host.Provider.Grabs.Should().BeEmpty();
        (await host.Context.QueueItems.CountAsync(Token)).Should().Be(0);
    }

    [Fact]
    public async Task A_song_whose_missing_reference_file_is_inside_the_grace_period_is_not_searched_for()
    {
        await using var host = await SearchTestHost.CreateAsync();
        var songId = await host.SeedSongAsync();

        // An unmounted share: the row is Missing, but the song still holds its reference file.
        await host.SeedReferenceFileAsync(songId, ReferenceFileState.Missing, withSongFile: true);

        host.Provider.Candidates.Add(SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha.flac"));

        var result = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: true, Token);

        result.Outcome.Should().Be(SearchOutcome.Cancelled);
        result.Message.Should().Contain("reference library");
        host.Provider.Grabs.Should().BeEmpty();
    }

    [Fact]
    public async Task A_successful_grab_announces_itself_once()
    {
        await using var host = await SearchTestHost.CreateAsync();
        var songId = await host.SeedSongAsync();

        host.Provider.Candidates.Add(SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha.flac"));

        var result = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: true, Token);

        host.Events.Grabs.Should().ContainSingle();
        host.Events.Grabs[0].SongId.Should().Be(songId);
        host.Events.Grabs[0].QueueItemId.Should().Be(result.QueueItemId!.Value);
    }

    [Fact]
    public async Task A_failed_grab_announces_nothing()
    {
        await using var host = await SearchTestHost.CreateAsync();
        var songId = await host.SeedSongAsync();

        var candidate = SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha.flac");
        host.Provider.Candidates.Add(candidate);
        host.Provider.FailingKeys.Add(candidate.BlocklistKey);

        var result = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: true, Token);

        result.Outcome.Should().NotBe(SearchOutcome.Grabbed);
        host.Events.Grabs.Should().BeEmpty();
    }

    [Fact]
    public async Task An_automatic_search_asks_for_the_pool_check_and_a_manual_one_does_not()
    {
        await using var host = await SearchTestHost.CreateAsync();
        var songId = await host.SeedSongAsync();
        host.Provider.Candidates.Add(SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha.flac"));

        await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: false, Token);

        host.Provider.Requests.Should().ContainSingle();
        host.Provider.Requests[0].IsPoolGoodEnough.Should().NotBeNull();
        host.Provider.PoolVerdict.Should().BeTrue("the only candidate is a clean, fast, accepted one");

        host.Provider.Requests.Clear();

        await host.Search.SearchAsync(songId, SearchTrigger.Manual, grab: false, Token);

        host.Provider.Requests.Should().ContainSingle();
        host.Provider.Requests[0].IsPoolGoodEnough.Should().BeNull("an interactive search runs every query");
        host.Provider.PoolVerdict.Should().BeNull();
    }

    [Fact]
    public async Task A_search_with_no_available_source_finishes_as_source_unavailable()
    {
        await using var host = await SearchTestHost.CreateAsync();
        var songId = await host.SeedSongAsync();
        host.Provider.Available = false;
        host.Provider.UnavailableReason = "Soulseek: not logged in";

        var result = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: true, Token);

        result.Outcome.Should().Be(SearchOutcome.SourceUnavailable);
        result.Message.Should().Be("Soulseek: not logged in");
        result.Decisions.Should().BeEmpty();
        result.QueueItemId.Should().BeNull();
        host.Provider.Requests.Should().BeEmpty();

        var run = await host.Runs.GetLatestAsync(songId, Token);
        run!.Outcome.Should().Be(SearchOutcome.SourceUnavailable);
        run.Message.Should().Be("Soulseek: not logged in");
    }

    [Fact]
    public async Task A_song_that_is_already_downloading_is_not_searched_again()
    {
        await using var host = await SearchTestHost.CreateAsync();
        var songId = await host.SeedSongAsync();
        await SeedActiveQueueItemAsync(host, songId);

        var result = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: true, Token);

        result.Outcome.Should().Be(SearchOutcome.Cancelled);
        result.Message.Should().Be("Already downloading");
        result.SearchRunId.Should().Be(0, "no run is opened when there is nothing to do");
        host.Provider.Requests.Should().BeEmpty();

        var runs = await host.Context.SearchRuns.AsNoTracking().ToListAsync(Token);
        runs.Should().ContainSingle();
    }

    [Fact]
    public async Task A_failed_grab_falls_through_to_the_next_candidate_and_records_the_failure()
    {
        await using var host = await SearchTestHost.CreateAsync();
        var songId = await host.SeedSongAsync();

        var best = SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha.flac");
        var second = SearchTestHost.Candidate(
            "Music\\Aphex Twin\\Alpha.mp3",
            qualityId: 29,
            sizeBytes: 8_000_000,
            extension: "mp3",
            freeSlot: false,
            speed: 100_000);

        host.Provider.Candidates.Add(best);
        host.Provider.Candidates.Add(second);
        host.Provider.FailingKeys.Add(best.BlocklistKey);

        var result = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: true, Token);

        result.Outcome.Should().Be(SearchOutcome.Grabbed);
        host.Provider.Grabs.Should().HaveCount(2);

        var items = await host.Context.QueueItems.AsNoTracking().OrderBy(item => item.Id).ToListAsync(Token);
        items.Should().HaveCount(2);
        items[0].State.Should().Be(QueueItemState.Failed);
        items[0].Message.Should().Be("The peer went offline.");
        items[1].State.Should().Be(QueueItemState.Queued);
        items[1].Handle.Should().NotBeNull();
        result.QueueItemId.Should().Be(items[1].Id);

        var stored = await host.Runs.GetCandidatesAsync(result.SearchRunId, Token);
        stored.Should().OnlyContain(record => record.Grabbed, "a failed candidate is not retried");
    }

    [Fact]
    public async Task A_timeout_during_a_grab_is_a_failed_grab_and_the_next_candidate_is_tried()
    {
        await using var host = await SearchTestHost.CreateAsync();
        var songId = await host.SeedSongAsync();

        var best = SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha.flac");
        var second = SearchTestHost.Candidate(
            "Music\\Aphex Twin\\Alpha.mp3",
            qualityId: 29,
            sizeBytes: 8_000_000,
            extension: "mp3",
            freeSlot: false,
            speed: 100_000);

        host.Provider.Candidates.Add(best);
        host.Provider.Candidates.Add(second);
        host.Provider.TimingOutKeys.Add(best.BlocklistKey);

        var result = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: true, Token);

        result.Outcome.Should().Be(SearchOutcome.Grabbed, "a timeout is a failed grab, not a cancelled run");

        var items = await host.Context.QueueItems.AsNoTracking().OrderBy(item => item.Id).ToListAsync(Token);
        items[0].State.Should().Be(QueueItemState.Failed);
    }

    [Fact]
    public async Task A_provider_timeout_during_the_search_fails_the_run_instead_of_cancelling_it()
    {
        await using var host = await SearchTestHost.CreateAsync();
        var songId = await host.SeedSongAsync("Slow");
        host.Provider.TimingOutTitles.Add("Slow");

        var act = () => host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: true, Token);

        await act.Should().ThrowAsync<TaskCanceledException>();

        var run = await host.Context.SearchRuns.AsNoTracking().SingleAsync(Token);
        run.Outcome.Should().Be(SearchOutcome.Failed);
    }

    [Fact]
    public async Task Blocklisted_keys_for_this_song_and_for_no_song_are_rejected_and_another_songs_are_not()
    {
        await using var host = await SearchTestHost.CreateAsync();
        var songId = await host.SeedSongAsync();
        var otherSongId = await host.SeedSongAsync("Beta");

        var thisSong = SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha.flac");
        var noSong = SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha 2.flac");
        var otherSong = SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha 3.flac");

        await using (var context = host.Database.CreateContext(host.Time))
        {
            context.Blocklist.Add(new BlocklistItem
            {
                SongId = songId,
                SourceType = SourceTypes.Soulseek,
                BlocklistKey = thisSong.BlocklistKey,
                Reason = "failed verification",
            });

            context.Blocklist.Add(new BlocklistItem
            {
                SongId = null,
                SourceType = SourceTypes.Soulseek,
                BlocklistKey = noSong.BlocklistKey,
                Reason = "not the right file for anything",
            });

            context.Blocklist.Add(new BlocklistItem
            {
                SongId = otherSongId,
                SourceType = SourceTypes.Soulseek,
                BlocklistKey = otherSong.BlocklistKey,
                Reason = "another song's problem",
            });

            await context.SaveChangesAsync();
        }

        host.Provider.Candidates.Add(thisSong);
        host.Provider.Candidates.Add(noSong);

        var result = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: false, Token);

        result.Decisions.Should().HaveCount(2);
        result.Decisions.Should().OnlyContain(decision =>
            decision.Rejections.Any(rejection => rejection.Reason == RejectionReason.Blocklisted));

        // The same file for another song is nobody's business but that song's.
        host.Provider.Candidates.Clear();
        host.Provider.Candidates.Add(otherSong);

        var other = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: true, Token);

        other.Outcome.Should().Be(SearchOutcome.Grabbed, other.Message);
        host.Provider.Grabs.Should().ContainSingle();
        host.Provider.Grabs[0].Candidate.BlocklistKey.Should().Be(otherSong.BlocklistKey);
    }

    [Fact]
    public async Task Stored_candidates_are_capped_at_the_configured_maximum()
    {
        await using var host = await SearchTestHost.CreateAsync(options => options.MaxStoredCandidates = 20);
        var songId = await host.SeedSongAsync();

        for (var index = 0; index < 25; index++)
        {
            host.Provider.Candidates.Add(
                SearchTestHost.Candidate($"Music\\Aphex Twin\\Alpha {index:00}.flac", (VersionFlags)(1 << 20)));
        }

        var result = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: false, Token);

        result.Decisions.Should().HaveCount(25);

        var stored = await host.Runs.GetCandidatesAsync(result.SearchRunId, Token);
        stored.Should().HaveCount(20);

        var run = await host.Runs.GetLatestAsync(songId, Token);
        run!.CandidateCount.Should().Be(20);
    }

    [Fact]
    public async Task A_source_that_scores_below_the_cap_keeps_its_best_candidates()
    {
        await using var host = await SearchTestHost.CreateAsync(options => options.MaxStoredCandidates = 20);
        var songId = await host.SeedSongAsync();

        for (var index = 0; index < 25; index++)
        {
            host.Provider.Candidates.Add(SearchTestHost.Candidate($"Music\\Aphex Twin\\{index:00} Alpha.flac"));
        }

        for (var index = 0; index < 6; index++)
        {
            host.Provider.Candidates.Add(SearchTestHost.Candidate($"Someone Else\\{index:00} Other.flac") with
            {
                SourceType = SourceTypes.Torznab,
                BlocklistKey = $"torrent-{index}",
            });
        }

        var result = await host.Search.SearchAsync(songId, SearchTrigger.Manual, grab: false, Token);
        var stored = await host.Runs.GetCandidatesAsync(result.SearchRunId, Token);

        // The torrents all rank below the 25 files, so without a share of their own none would be stored.
        result.Decisions.Take(25).Should().OnlyContain(decision => decision.Candidate.SourceType == SourceTypes.Soulseek);
        stored.Should().HaveCount(20);
        stored.Where(candidate => candidate.SourceType == SourceTypes.Soulseek).Select(candidate => candidate.BlocklistKey)
            .Should().BeEquivalentTo(result.Decisions.Take(16).Select(decision => decision.Candidate.BlocklistKey));
        stored.Where(candidate => candidate.SourceType == SourceTypes.Torznab).Select(candidate => candidate.BlocklistKey)
            .Should().BeEquivalentTo(result.Decisions.Skip(25).Take(4).Select(decision => decision.Candidate.BlocklistKey));
    }

    [Fact]
    public async Task The_stored_normalised_candidate_round_trips_to_an_equal_candidate()
    {
        await using var host = await SearchTestHost.CreateAsync();
        var songId = await host.SeedSongAsync();
        var candidate = SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha.flac");
        host.Provider.Candidates.Add(candidate);

        var result = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: true, Token);

        var stored = (await host.Runs.GetCandidatesAsync(result.SearchRunId, Token)).Single();

        var restored = JsonSerializer.Deserialize<Candidate>(stored.Normalised, Json);

        restored.Should().NotBeNull();
        restored.Should().BeEquivalentTo(candidate);

        var decision = result.Decisions.Single(decision => decision.Candidate.BlocklistKey == candidate.BlocklistKey);
        JsonSerializer.Deserialize<ScoreBreakdown>(stored.ScoreBreakdown, Json)
            .Should()
            .BeEquivalentTo(decision.Score);
    }

    [Fact]
public async Task A_search_whose_source_throws_finishes_the_run_as_failed()
{
    await using var host = await SearchTestHost.CreateAsync();
    var songId = await host.SeedSongAsync();
    host.Provider.FailingTitles.Add("Alpha");

    var thrown = await Assert.ThrowsAsync<InvalidOperationException>(
        () => host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: true, Token));

    var run = await host.Runs.GetLatestAsync(songId, Token);

    run!.Outcome.Should().Be(SearchOutcome.Failed, "a run that errored must not be left open");
    run.Message.Should().Be(thrown.Message);
    run.FinishedAt.Should().NotBeNull();
}

[Fact]
public async Task A_cancelled_search_finishes_the_run_as_cancelled()
{
    await using var host = await SearchTestHost.CreateAsync();
    var songId = await host.SeedSongAsync();
    host.Provider.SearchFailure = new OperationCanceledException("The search was stopped.");

    // The caller's own token is what makes it a cancellation; a bare OperationCanceledException is a timeout.
    using var caller = new CancellationTokenSource();
    host.Provider.CallerToCancel = caller;

    await Assert.ThrowsAsync<OperationCanceledException>(
        () => host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: true, caller.Token));

    var run = await host.Runs.GetLatestAsync(songId, Token);

    run!.Outcome.Should().Be(SearchOutcome.Cancelled);
    run.FinishedAt.Should().NotBeNull("the cancelled token must not leave the run open");
}

[Fact]
public async Task Two_grabs_for_one_song_leave_one_queue_item_and_the_loser_is_told()
{
    await using var host = await SearchTestHost.CreateAsync();
    var songId = await host.SeedSongAsync();
    host.Provider.Candidates.Add(SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha.flac"));

    var search = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: false, Token);
    var candidateId = (await host.Runs.GetCandidatesAsync(search.SearchRunId, Token)).Single().Id;

    using var first = host.CreateScope();
    using var second = host.CreateScope();

    var outcomes = await Task.WhenAll(
        AttemptAsync(first.ServiceProvider.GetRequiredService<ISongSearchService>(), candidateId),
        AttemptAsync(second.ServiceProvider.GetRequiredService<ISongSearchService>(), candidateId));

    outcomes.Count(outcome => outcome is null).Should().Be(1, "only one grab may win");
    outcomes.Single(outcome => outcome is not null).Should().BeOfType<AlreadyDownloadingException>();

    await using var context = host.Database.CreateContext(host.Time);
    var items = await context.QueueItems.AsNoTracking().Where(item => item.SongId == songId).ToListAsync(Token);

    items.Should().ContainSingle("the database, not the pre-check, decides who wins");
    items[0].State.Should().Be(QueueItemState.Queued);
}

[Fact]
public async Task A_container_grab_takes_the_other_wanted_songs_of_the_same_artist_in_it_along()
{
    await using var host = await SearchTestHost.CreateAsync();
    var alpha = await host.SeedSongAsync("Alpha");
    long artistId;

    await using (var seed = host.Database.CreateContext(host.Time))
    {
        artistId = (await seed.Songs.SingleAsync(song => song.Id == alpha, Token)).PrimaryArtistId;
    }

    var beta = await host.SeedSongAsync("Beta", artistId: artistId);
    var gamma = await host.SeedSongAsync("Gamma", artistId: artistId);
    var stranger = await host.SeedSongAsync("Delta");
    ContainerFile[] files =
    [
        new(0, "Selected Ambient Works/01 - Alpha.flac", 30_000_000),
        new(1, "Selected Ambient Works/02 - Beta.flac", 30_000_000),
        new(2, "Selected Ambient Works/03 - Gamma.flac", 30_000_000),
        new(3, "Selected Ambient Works/04 - Delta.flac", 30_000_000),
    ];
    var container = SearchTestHost.Candidate("Selected Ambient Works/01 - Alpha.flac") with
    {
        Container = CandidateContainer.AlbumContainer,
        BlocklistKey = BlocklistKeys.Torrent("0123456789abcdef0123456789abcdef01234567", files[0].Path),
        Release = new ContainerRelease
        {
            IndexerId = 1,
            IndexerName = "Indexer",
            Title = "Aphex Twin - Selected Ambient Works [FLAC]",
            ReleaseId = "guid-1",
            DownloadUrl = "https://tracker.example/download/1",
            InfoHash = "0123456789abcdef0123456789abcdef01234567",
            FileIndex = 0,
            Files = files,
        },
    };
    host.Provider.Candidates.Add(container);

    var search = await host.Search.SearchAsync(alpha, SearchTrigger.Automatic, grab: false, Token);
    var candidateId = (await host.Runs.GetCandidatesAsync(search.SearchRunId, Token)).Single().Id;

    await host.Search.GrabCandidateAsync(candidateId, 1, Token);

    host.Provider.Grabs.Should().HaveCount(3);
    host.Provider.Grabs[0].Candidate.Release!.AlsoWanted.Should().Equal(files[1].Path, files[2].Path);
    host.Provider.Grabs.Skip(1).Select(grab => grab.Candidate.RemotePath).Should().Equal(files[1].Path, files[2].Path);
    host.Provider.Grabs.Skip(1).Should().OnlyContain(grab => grab.Candidate.Release!.InfoHash == container.Release.InfoHash);

    await using var context = host.Database.CreateContext(host.Time);
    var items = await context.QueueItems.AsNoTracking().OrderBy(item => item.Id).ToListAsync(Token);

    items.Select(item => item.SongId).Should().Equal(alpha, beta, gamma);
    items.Select(item => item.UserPicked).Should().Equal([true, false, false], "the user picked the file of the first song only");
    items.Should().NotContain(item => item.SongId == stranger, "another artist's song is never bundled");
    var bundled = await context.Candidates.AsNoTracking().Where(candidate => candidate.SongId == beta).SingleAsync(Token);
    bundled.BlocklistKey.Should().Be(BlocklistKeys.Torrent("0123456789abcdef0123456789abcdef01234567", files[1].Path));

    // Every song's own Grabbed event names the other songs in the bundle, itself excluded.
    var titles = new Dictionary<long, string>
    {
        [alpha] = (await context.Songs.AsNoTracking().SingleAsync(song => song.Id == alpha, Token)).Title,
        [beta] = "Beta",
        [gamma] = "Gamma",
    };

    foreach (var songId in new[] { alpha, beta, gamma })
    {
        var grabbed = await context.History.AsNoTracking().Where(row => row.SongId == songId).SingleAsync(Token);
        using var data = JsonDocument.Parse(grabbed.Data);

        data.RootElement.GetProperty("bundledWith").GetInt32().Should().Be(2);
        data.RootElement.GetProperty("bundledSongs").EnumerateArray()
            .Select(entry => (entry.GetProperty("songId").GetInt64(), entry.GetProperty("title").GetString()))
            .Should().BeEquivalentTo(titles.Where(pair => pair.Key != songId).Select(pair => (pair.Key, (string?)pair.Value)));
    }
}

[Theory]
[InlineData(QueueItemState.Completed)]
[InlineData(QueueItemState.Importing)]
public async Task A_song_waiting_for_or_in_its_import_is_not_pulled_into_a_bundle(QueueItemState state)
{
    await using var host = await SearchTestHost.CreateAsync();
    var (alpha, beta) = await SeedTwoSongsOfOneArtistAsync(host);
    await SeedActiveQueueItemAsync(host, beta);

    await using (var seed = host.Database.CreateContext(host.Time))
    {
        (await seed.QueueItems.SingleAsync(item => item.SongId == beta, Token)).State = state;
        await seed.SaveChangesAsync(Token);
    }

    var candidate = SearchTestHost.Candidate("Selected Ambient Works/01 - Alpha.flac") with
    {
        Container = CandidateContainer.AlbumContainer,
        Release = new ContainerRelease
        {
            IndexerId = 1,
            IndexerName = "Indexer",
            Title = "Aphex Twin - Selected Ambient Works [FLAC]",
            ReleaseId = "guid-1",
            FileIndex = 0,
            Files =
            [
                new(0, "Selected Ambient Works/01 - Alpha.flac", 30_000_000),
                new(1, "Selected Ambient Works/02 - Beta.flac", 30_000_000),
            ],
        },
    };

    await using var context = host.Database.CreateContext(host.Time);
    var bundle = await ContainerBundler.FindAsync(context, alpha, candidate, Token);

    bundle.Should().BeEmpty();
}

[Fact]
public async Task Another_songs_leftover_candidate_does_not_decide_which_blocklist_the_run_is_judged_by()
{
    await using var host = await SearchTestHost.CreateAsync();
    var (alpha, beta) = await SeedTwoSongsOfOneArtistAsync(host);
    var blocked = SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha.flac");
    host.Provider.Candidates.Add(blocked);
    var search = await host.Search.SearchAsync(alpha, SearchTrigger.Automatic, grab: false, Token);

    await host.Blocklist.AddAsync(
        new BlocklistItem { SongId = alpha, SourceType = blocked.SourceType, BlocklistKey = blocked.BlocklistKey, Reason = "Wrong recording" },
        Token);

    // What a bundled song that could not be grabbed leaves behind: a top-scored record of its own.
    await using (var seed = host.Database.CreateContext(host.Time))
    {
        seed.Candidates.Add(new CandidateRecord
        {
            SearchRunId = search.SearchRunId,
            SongId = beta,
            SourceType = SourceTypes.Soulseek,
            BlocklistKey = "peer\u001fMusic\\Beta.flac",
            DisplayName = "Beta.flac",
            RemotePath = "Music\\Beta.flac",
            Normalised = JsonSerializer.Serialize(SearchTestHost.Candidate("Music\\Beta.flac"), SongSearchService.Json),
            Score = 100_000,
            Accepted = true,
        });
        await seed.SaveChangesAsync(Token);
    }

    var grabbed = await host.Search.GrabBestAsync(search.SearchRunId, 1, Token);

    grabbed.Should().BeNull("the song's only release is blocklisted and the other record is not this song's");
    host.Provider.Grabs.Should().BeEmpty();
}

private static async Task<(long Alpha, long Beta)> SeedTwoSongsOfOneArtistAsync(SearchTestHost host)
{
    var alpha = await host.SeedSongAsync("Alpha");

    await using var context = host.Database.CreateContext(host.Time);
    var artistId = (await context.Songs.SingleAsync(song => song.Id == alpha, Token)).PrimaryArtistId;

    return (alpha, await host.SeedSongAsync("Beta", artistId: artistId));
}

[Fact]
public async Task Judging_pushed_candidates_records_a_push_run_and_grabs_the_accepted_one()
{
    await using var host = await SearchTestHost.CreateAsync();
    var songId = await host.SeedSongAsync();
    var pushed = SearchTestHost.Candidate(@"Music\Aphex Twin\Alpha.flac") with { Query = "Aphex Twin - Alpha [FLAC]" };

    var result = await host.Search.JudgeAsync(songId, [pushed], SearchTrigger.Push, grab: true, Token);

    result.Outcome.Should().Be(SearchOutcome.Grabbed);
    host.Provider.Grabs.Should().ContainSingle().Which.Candidate.RemotePath.Should().Be(pushed.RemotePath);
    host.Provider.Requests.Should().BeEmpty("a pushed release is judged, not searched for");

    await using var context = host.Database.CreateContext(host.Time);
    var run = await context.SearchRuns.AsNoTracking().SingleAsync(Token);
    run.Trigger.Should().Be(SearchTrigger.Push);
    run.Queries.Should().Equal("Aphex Twin - Alpha [FLAC]");
}

[Fact]
public async Task A_grab_whose_source_fails_leaves_one_failed_item_and_no_orphan()
{
    await using var host = await SearchTestHost.CreateAsync();
    var songId = await host.SeedSongAsync();
    var candidate = SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha.flac");
    host.Provider.Candidates.Add(candidate);
    host.Provider.FailingKeys.Add(candidate.BlocklistKey);

    var search = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: false, Token);
    var candidateId = (await host.Runs.GetCandidatesAsync(search.SearchRunId, Token)).Single().Id;

    await Assert.ThrowsAsync<GrabFailedException>(
        () => host.Search.GrabCandidateAsync(candidateId, 1, Token));

    await using var context = host.Database.CreateContext(host.Time);
    var items = await context.QueueItems.AsNoTracking().ToListAsync(Token);

    items.Should().ContainSingle("a failed grab leaves the item it created, and nothing else");
    items[0].State.Should().Be(QueueItemState.Failed);
    items[0].Message.Should().Be("The peer went offline.");
    items[0].Destination.Should().StartWith("wondarr/");

    (await host.Runs.GetCandidatesAsync(search.SearchRunId, Token))
        .Single()
        .Grabbed.Should()
        .BeTrue("the failed candidate is not retried");
}

[Fact]
public async Task A_grab_cancelled_by_the_peer_leaves_the_item_failed_and_not_queued()
{
    await using var host = await SearchTestHost.CreateAsync();
    var songId = await host.SeedSongAsync();
    var candidate = SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha.flac");
    host.Provider.Candidates.Add(candidate);
    host.Provider.CancellingKeys.Add(candidate.BlocklistKey);

    var search = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: false, Token);
    var candidateId = (await host.Runs.GetCandidatesAsync(search.SearchRunId, Token)).Single().Id;

    // The caller (a shutdown, a stopped command) cancels while the peer is being asked.
    using var caller = new CancellationTokenSource();
    host.Provider.CallerToCancel = caller;

    await Assert.ThrowsAsync<OperationCanceledException>(
        () => host.Search.GrabCandidateAsync(candidateId, 1, caller.Token));

    await using var context = host.Database.CreateContext(host.Time);
    var items = await context.QueueItems.AsNoTracking().ToListAsync(Token);

    items.Should().ContainSingle();
    items[0].State.Should().Be(QueueItemState.Failed, "a queued row would look like a live download");
    items[0].Message.Should().Be("Cancelled before the peer answered");
}

[Fact]
public async Task With_best_quality_first_the_better_file_is_tried_before_the_higher_score()
{
    await using var host = await SearchTestHost.CreateAsync(options => options.BestQualityFirst = true);
    var songId = await host.SeedSongAsync();

    // MP3-192 with a free slot scores above MP3-320 without one; the profile's cutoff is MP3-320.
    var poorer = SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha 192.mp3", qualityId: 23, extension: "mp3", sizeBytes: null);
    var better = SearchTestHost.Candidate(
        "Music\\Aphex Twin\\Alpha 320.mp3", qualityId: 29, extension: "mp3", sizeBytes: null, freeSlot: false, speed: 0);
    host.Provider.Candidates.AddRange([poorer, better]);
    host.Provider.FailingKeys.Add(better.BlocklistKey);

    var result = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: true, Token);

    result.Outcome.Should().Be(SearchOutcome.Grabbed, "the poorer file is the next try when the better one fails");
    result.Decisions[0].Score.Total.Should().BeLessThan(result.Decisions[1].Score.Total);
    host.Provider.Grabs.Select(grab => grab.Candidate.BlocklistKey)
        .Should().Equal(better.BlocklistKey, poorer.BlocklistKey);
}

[Theory]
[InlineData(1, 1)]
[InlineData(3, 2)]
public async Task With_best_quality_first_the_last_of_several_tries_goes_to_the_highest_score(int tries, int betterFilesTried)
{
    await using var host = await SearchTestHost.CreateAsync(options =>
    {
        options.BestQualityFirst = true;
        options.MaxAutoAttemptsPerSearch = tries;
    });
    var songId = await host.SeedSongAsync();
    var ready = SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha 192.mp3", qualityId: 23, extension: "mp3", sizeBytes: null);
    host.Provider.Candidates.Add(ready);

    for (var index = 0; index < 5; index++)
    {
        var better = SearchTestHost.Candidate(
            $"Music\\Aphex Twin\\Alpha 320 {index}.mp3", qualityId: 29, extension: "mp3", sizeBytes: null, freeSlot: false, speed: 0);
        host.Provider.Candidates.Add(better);
        host.Provider.FailingKeys.Add(better.BlocklistKey);
    }

    var result = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: true, Token);

    var tried = host.Provider.Grabs.Select(grab => grab.Candidate.QualityId).ToList();
    tried.Count(quality => quality == 29).Should().Be(betterFilesTried);
    tried.Should().HaveCount(tries);
    (result.Outcome == SearchOutcome.Grabbed).Should().Be(tries > 1);
}

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task With_best_quality_first_a_blocklisted_file_does_not_take_the_stored_place_of_the_highest_score(bool blocklisted)
    {
        await using var host = await SearchTestHost.CreateAsync(options =>
        {
            options.BestQualityFirst = true;
            options.MaxAutoAttemptsPerSearch = 3;
        });
        var songId = await host.SeedSongAsync();
        var ready = SearchTestHost.Candidate(
            "Music\\Aphex Twin\\Alpha 192.mp3", qualityId: 23, extension: "mp3", sizeBytes: null, speed: 500_000);
        host.Provider.Candidates.Add(ready);

        if (blocklisted)
        {
            var bad = SearchTestHost.Candidate(
                "Music\\Aphex Twin\\Alpha 192 bad.mp3", qualityId: 23, extension: "mp3", sizeBytes: null);
            host.Provider.Candidates.Add(bad);
            await using var context = host.Database.CreateContext(host.Time);
            context.Blocklist.Add(new BlocklistItem
            {
                SongId = songId,
                SourceType = SourceTypes.Soulseek,
                BlocklistKey = bad.BlocklistKey,
                Reason = "failed verification",
            });
            await context.SaveChangesAsync();
        }

        for (var index = 0; index < 250; index++)
        {
            var better = SearchTestHost.Candidate(
                $"Music\\Aphex Twin\\Alpha 320 {index:000}.mp3", qualityId: 29, extension: "mp3", sizeBytes: null, freeSlot: false, speed: 0);
            host.Provider.Candidates.Add(better);
            host.Provider.FailingKeys.Add(better.BlocklistKey);
        }

        var result = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: true, Token);
        var stored = await host.Runs.GetCandidatesAsync(result.SearchRunId, Token);

        stored.Should().HaveCount(200);
        stored.Should().Contain(candidate => candidate.BlocklistKey == ready.BlocklistKey);
        result.Outcome.Should().Be(SearchOutcome.Grabbed);
    }

[Fact]
public async Task With_best_quality_first_the_highest_score_is_stored_past_two_hundred_candidates()
{
    await using var host = await SearchTestHost.CreateAsync(options => options.BestQualityFirst = true);
    var songId = await host.SeedSongAsync();

    // A free slot puts this above the MP3-320s. Quality order stores those first, past the cap of 200.
    var ready = SearchTestHost.Candidate(
        "Music\\Aphex Twin\\Alpha 192.mp3", qualityId: 23, extension: "mp3", sizeBytes: null);
    host.Provider.Candidates.Add(ready);

    for (var index = 0; index < 250; index++)
    {
        host.Provider.Candidates.Add(SearchTestHost.Candidate(
            $"Music\\Aphex Twin\\Alpha 320 {index:000}.mp3",
            qualityId: 29,
            extension: "mp3",
            sizeBytes: null,
            freeSlot: false,
            speed: 0));
    }

    var result = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: false, Token);
    var stored = await host.Runs.GetCandidatesAsync(result.SearchRunId, Token);

    result.Decisions.MaxBy(decision => decision.Score.Total)!.Candidate.BlocklistKey
        .Should().Be(ready.BlocklistKey);
    stored.Should().HaveCount(200);
    stored.Should().Contain(candidate => candidate.BlocklistKey == ready.BlocklistKey);
}

[Theory]
[InlineData(false, 23, true)]
[InlineData(true, 23, false)]
[InlineData(true, 29, true)]
public async Task With_best_quality_first_a_source_stops_early_only_at_a_file_that_meets_the_cutoff(
    bool bestQualityFirst,
    long qualityId,
    bool stops)
{
    await using var host = await SearchTestHost.CreateAsync(options => options.BestQualityFirst = bestQualityFirst);
    var songId = await host.SeedSongAsync();
    host.Provider.Candidates.Add(
        SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha.mp3", qualityId: qualityId, extension: "mp3", sizeBytes: null));

    await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: false, Token);

    host.Provider.PoolVerdict.Should().Be(stops);
}

[Fact]
public async Task The_grab_fall_through_stops_at_the_attempt_budget()
{
    await using var host = await SearchTestHost.CreateAsync(options => options.MaxAutoAttemptsPerSearch = 3);
    var songId = await host.SeedSongAsync();

    for (var index = 0; index < 6; index++)
    {
        var candidate = SearchTestHost.Candidate($"Music\\Aphex Twin\\Alpha {index:00}.flac");
        host.Provider.Candidates.Add(candidate);
        host.Provider.FailingKeys.Add(candidate.BlocklistKey);
    }

    var search = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: false, Token);

    var grabbed = await host.Search.GrabBestAsync(search.SearchRunId, 1, Token);

    grabbed.Should().BeNull();
    host.Provider.Grabs.Should().HaveCount(3, "the budget is the attempts left of the configured maximum");

    await using var context = host.Database.CreateContext(host.Time);
    (await context.QueueItems.AsNoTracking().ToListAsync(Token))
        .Should()
        .HaveCount(3)
        .And.OnlyContain(item => item.State == QueueItemState.Failed);
}

[Fact]
public async Task The_attempt_budget_covers_the_whole_run_across_calls()
{
    await using var host = await SearchTestHost.CreateAsync(options => options.MaxAutoAttemptsPerSearch = 3);
    var songId = await host.SeedSongAsync();

    for (var index = 0; index < 6; index++)
    {
        var candidate = SearchTestHost.Candidate($"Music\\Aphex Twin\\Alpha {index:00}.flac");
        host.Provider.Candidates.Add(candidate);
        host.Provider.FailingKeys.Add(candidate.BlocklistKey);
    }

    // The first try fails to start and the second is taken; its download fails later.
    host.Provider.GrabHook = candidate =>
    {
        if (host.Provider.Grabs.Count == 2)
        {
            host.Provider.FailingKeys.Remove(candidate.BlocklistKey);
        }

        return Task.CompletedTask;
    };

    var search = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: false, Token);
    var first = await host.Search.GrabBestAsync(search.SearchRunId, 1, Token);

    int attempt;

    await using (var context = host.Database.CreateContext(host.Time))
    {
        var item = await context.QueueItems.SingleAsync(entry => entry.Id == first, Token);
        attempt = item.Attempt;
        item.State = QueueItemState.Failed;
        await context.SaveChangesAsync(Token);
    }

    await host.Search.GrabBestAsync(search.SearchRunId, attempt + 1, Token);

    host.Provider.Grabs.Should().HaveCount(3, "the run has three attempts, however many calls make them");
    attempt.Should().Be(2, "it was the run's second try");
}

[Fact]
public async Task A_retry_asked_for_past_the_budget_still_gets_one_try()
{
    await using var host = await SearchTestHost.CreateAsync(options => options.MaxAutoAttemptsPerSearch = 1);
    var songId = await host.SeedSongAsync();

    for (var index = 0; index < 3; index++)
    {
        var candidate = SearchTestHost.Candidate($"Music\\Aphex Twin\\Alpha {index:00}.flac");
        host.Provider.Candidates.Add(candidate);
        host.Provider.FailingKeys.Add(candidate.BlocklistKey);
    }

    var search = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: false, Token);
    await host.Search.GrabBestAsync(search.SearchRunId, 1, Token);

    await host.Search.GrabBestAsync(search.SearchRunId, 2, Token);

    host.Provider.Grabs.Should().HaveCount(2);
}

[Fact]
public async Task An_interactive_search_with_an_acceptable_candidate_finishes_cancelled()
{
    await using var host = await SearchTestHost.CreateAsync();
    var songId = await host.SeedSongAsync("Alpha");
    var rejected = await host.SeedSongAsync("Beta");

    host.Provider.Candidates.Add(SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha.flac"));

    var acceptable = await host.Search.SearchAsync(songId, SearchTrigger.Manual, grab: false, Token);

    acceptable.Outcome.Should().Be(SearchOutcome.Cancelled, "an interactive search did its job");
    acceptable.Message.Should().Be("1 acceptable of 1 results");
    acceptable.QueueItemId.Should().BeNull();
    host.Provider.Grabs.Should().BeEmpty();

    // Nothing acceptable is still nothing acceptable: the interactive search is not exempt.
    host.Provider.Candidates.Clear();
    host.Provider.Candidates.Add(
        SearchTestHost.Candidate("Music\\Aphex Twin\\Beta (Live).flac", VersionFlags.Live));

    var nothing = await host.Search.SearchAsync(rejected, SearchTrigger.Manual, grab: false, Token);

    nothing.Outcome.Should().Be(SearchOutcome.NoAcceptableCandidate);
}

[Fact]
public async Task A_candidate_the_reputation_rejects_does_not_stop_the_search_and_does_not_fail_the_run()
{
    await using var host = await SearchTestHost.CreateAsync();
    var songId = await host.SeedSongAsync();

    var rejectedLater = SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha (bad peer).flac", provider: "badpeer");
    var grabbed = SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha (good peer).flac", provider: "goodpeer");

    host.Provider.Candidates.Add(rejectedLater);
    host.Provider.Candidates.Add(grabbed);

    // The early-stop callback only sees the bad peer's file. The peer is on cooldown, so the pool
    // is not good enough and the source keeps asking.
    host.Provider.PoolCandidates = [rejectedLater];

    for (var failure = 0; failure < 2; failure++)
    {
        await host.Users.RecordFailureAsync("badpeer", Token);
    }

    var result = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: true, Token);

    host.Provider.PoolVerdict.Should().BeFalse("the pool was judged with the reputation known");
    result.Outcome.Should().Be(SearchOutcome.Grabbed, "the final evaluation keeps the candidate it accepts");
    host.Provider.Grabs.Should().ContainSingle();
    host.Provider.Grabs[0].Candidate.BlocklistKey.Should().Be(grabbed.BlocklistKey);

    result
        .Decisions.Single(decision => decision.Candidate.BlocklistKey == rejectedLater.BlocklistKey)
        .Rejections.Should()
        .Contain(rejection => rejection.Reason == RejectionReason.UserOnCooldown);
}

[Fact]
public async Task The_search_now_command_reports_an_already_downloading_song_as_a_result()
{
    await using var host = await SearchTestHost.CreateAsync();
    var songId = await host.SeedSongAsync();
    await SeedActiveQueueItemAsync(host, songId);

    var handler = new SongSearchCommandHandler(host.Search, new SlotWaitContext(), NullLogger<SongSearchCommandHandler>.Instance);
    var context = new CommandContext(
        1,
        $"{{\"songId\":{songId}}}",
        CommandTrigger.Manual,
        _ => Task.CompletedTask);

    var message = await handler.ExecuteAsync(context, Token);

    message.Should().Be($"Song {songId}: Cancelled — Already downloading");
    host.Provider.Requests.Should().BeEmpty();
}

/// <summary>Grabs a candidate on its own service, reporting what stopped it instead of throwing.</summary>
private static async Task<Exception?> AttemptAsync(ISongSearchService search, long candidateId)
{
    try
    {
        await search.GrabCandidateAsync(candidateId, 1, Token);
        return null;
    }
    catch (Exception exception)
    {
        return exception;
    }
}

/// <summary>Seeds a run, a candidate and one active queue item for the song.</summary>
internal static async Task SeedActiveQueueItemAsync(SearchTestHost host, long songId)
    {
        await using var context = host.Database.CreateContext(host.Time);

        var run = new SearchRun
        {
            SongId = songId,
            Trigger = SearchTrigger.Automatic,
            StartedAt = host.Time.GetUtcNow().UtcDateTime,
        };

        context.SearchRuns.Add(run);
        await context.SaveChangesAsync();

        var candidate = new CandidateRecord
        {
            SearchRunId = run.Id,
            SongId = songId,
            SourceType = SourceTypes.Soulseek,
            BlocklistKey = "peer\u001fMusic\\one.flac",
            DisplayName = "one.flac",
            RemotePath = "Music\\one.flac",
            Provider = "peer",
        };

        context.Candidates.Add(candidate);
        await context.SaveChangesAsync();

        context.QueueItems.Add(new QueueItem
        {
            SongId = songId,
            CandidateId = candidate.Id,
            SearchRunId = run.Id,
            SourceType = SourceTypes.Soulseek,
            State = QueueItemState.Queued,
            Destination = $"wondarr/{run.Id}",
            Attempt = 1,
        });

        await context.SaveChangesAsync();
    }
}
