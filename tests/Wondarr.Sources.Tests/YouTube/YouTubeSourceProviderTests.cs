using Wondarr.Core.Sources;
using Wondarr.Sources.YouTube;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Wondarr.Sources.Tests.YouTube;

/// <summary>
/// The provider over stubbed client and runner: the query strategy (ISRC first, then songs, then
/// videos only when allowed), the availability toggle and the grab-handle round-trip. No network, no
/// process — the interfaces are stubbed.
/// </summary>
public class YouTubeSourceProviderTests
{
    private static readonly string[] NoIsrcs = [];

    [Fact]
    public async Task Availability_follows_the_toggle()
    {
        var provider = Build(options: new YouTubeOptions { Enabled = false });

        var (available, reason) = await provider.GetAvailabilityAsync(CancellationToken.None);

        available.Should().BeFalse();
        reason.Should().Be("YouTube is not enabled");

        provider = Build(options: new YouTubeOptions { Enabled = true });

        (available, reason) = await provider.GetAvailabilityAsync(CancellationToken.None);

        available.Should().BeTrue();
        reason.Should().BeNull();
    }

    [Fact]
    public async Task A_429_on_the_first_query_skips_the_remaining_queries_for_the_song_and_reports_the_rate_limit()
    {
        var search = new StubInnertubeClient()
            .Fail(
                InnertubeSearchFilter.None,
                new InnertubeException(System.Net.HttpStatusCode.TooManyRequests, "slow down", "search", TimeSpan.FromSeconds(90)));

        var provider = Build(
            search: search,
            isrcs: ["USWB19901214", "GBAYE0000001"],
            options: new YouTubeOptions { Enabled = true, AllowVideos = true });

        var result = await provider.SearchAsync(Request(), CancellationToken.None);

        search.Requests.Should().ContainSingle("the rest of the queries for the song would only meet the same wait");
        result.Candidates.Should().BeEmpty();
        result.Queries.Should().BeEmpty();
        result.Message.Should().Contain("rate limiting").And.Contain("90 s").And.NotContain("no results");
    }

    [Fact]
    public async Task A_503_on_the_songs_shelf_keeps_what_the_earlier_query_found_and_skips_the_videos_shelf()
    {
        var card = Card("HzdD8kbDzZA", "Take on Me", ["a-ha"], 226_000);
        var search = new StubInnertubeClient()
            .Respond(InnertubeSearchFilter.None, new InnertubeSearchResult("USWB19901214", InnertubeSearchFilter.None, TopResult: null, [card]))
            .Fail(
                InnertubeSearchFilter.Songs,
                new InnertubeException(System.Net.HttpStatusCode.ServiceUnavailable, "later", "search", TimeSpan.FromSeconds(60)));

        var provider = Build(
            search: search,
            isrcs: ["USWB19901214"],
            options: new YouTubeOptions { Enabled = true, AllowVideos = true });

        var result = await provider.SearchAsync(Request(), CancellationToken.None);

        search.Requests.Select(request => request.Filter).Should().Equal(InnertubeSearchFilter.None, InnertubeSearchFilter.Songs);
        result.Candidates.Should().ContainSingle().Which.RemotePath.Should().Be("HzdD8kbDzZA");
        result.Message.Should().Contain("rate limiting");
    }

    [Fact]
    public async Task While_paused_no_query_is_sent_and_the_source_is_reported_unavailable_for_the_song()
    {
        var search = new StubInnertubeClient { PausedFor = TimeSpan.FromSeconds(42) };
        var provider = Build(search: search, isrcs: ["USWB19901214"]);

        var (available, reason) = await provider.GetAvailabilityAsync(CancellationToken.None);

        available.Should().BeFalse();
        reason.Should().Contain("rate limiting").And.Contain("42 s");

        var result = await provider.SearchAsync(Request(), CancellationToken.None);

        search.Requests.Should().BeEmpty();
        result.Candidates.Should().BeEmpty();
        result.Message.Should().Contain("rate limiting");
    }

    [Fact]
    public async Task Searches_isrc_then_songs()
    {
        // YouTube Music answers some ISRCs with a card for something else, so the songs query still runs.
        var card = Card("junkCard000", "Christmas at home", ["Family videos"], 5_363_000);
        var search = new StubInnertubeClient()
            .Respond(InnertubeSearchFilter.None, new InnertubeSearchResult(
                "USWB19901214",
                InnertubeSearchFilter.None,
                TopResult: card,
                [card]))
            .Respond(InnertubeSearchFilter.Songs, Shelf("4D7u5KF7SP8", "Get Lucky", ["Daft Punk"], 370_000));

        var provider = Build(search: search, isrcs: ["USWB19901214", "GBAYE0000001"]);

        var result = await provider.SearchAsync(Request(), CancellationToken.None);

        // One card is enough: the song's other ISRCs are not asked.
        search.Requests.Select(request => request.Filter).Should().Equal(InnertubeSearchFilter.None, InnertubeSearchFilter.Songs);
        result.Candidates.Select(candidate => candidate.RemotePath).Should().Equal("junkCard000", "4D7u5KF7SP8");
    }

    [Fact]
    public async Task Runs_the_songs_query_when_the_isrc_query_returned_nothing()
    {
        var search = new StubInnertubeClient()
            .Respond(InnertubeSearchFilter.None, InnertubeSearchResult.Empty("USWB19901214", InnertubeSearchFilter.None))
            .Respond(InnertubeSearchFilter.Songs, Shelf("4D7u5KF7SP8", "Get Lucky", ["Daft Punk"], 370_000));

        var provider = Build(search: search, isrcs: ["USWB19901214"]);

        var result = await provider.SearchAsync(Request(), CancellationToken.None);

        search.Requests.Should().HaveCount(2);
        search.Requests[0].Filter.Should().Be(InnertubeSearchFilter.None);
        search.Requests[1].Filter.Should().Be(InnertubeSearchFilter.Songs);
        search.Requests[1].Query.Should().Contain("Aphex Twin").And.Contain("Alpha");
        result.Candidates.Should().ContainSingle().Which.RemotePath.Should().Be("4D7u5KF7SP8");
    }

    [Fact]
    public async Task Videos_query_only_when_allowed()
    {
        // allow_videos false: the videos query is never sent.
        var search = new StubInnertubeClient()
            .Respond(InnertubeSearchFilter.None, InnertubeSearchResult.Empty("USWB19901214", InnertubeSearchFilter.None))
            .Respond(InnertubeSearchFilter.Songs, InnertubeSearchResult.Empty("aphex twin alpha", InnertubeSearchFilter.Songs))
            .Respond(InnertubeSearchFilter.Videos, Shelf("CCHdMIEGaaM", "Alpha", ["convar HUN"], 248_000));

        var provider = Build(search: search, isrcs: NoIsrcs, options: new YouTubeOptions { Enabled = true, AllowVideos = false });

        var result = await provider.SearchAsync(Request(), CancellationToken.None);

        // No ISRCs were served, so exactly one query ran: the songs shelf. The videos query is never
        // sent while allow_videos is false.
        search.Requests.Should().ContainSingle().Which.Filter.Should().Be(InnertubeSearchFilter.Songs);
        result.Candidates.Should().BeEmpty();

        // allow_videos true: the videos query runs after songs.
        var allowedSearch = new StubInnertubeClient()
            .Respond(InnertubeSearchFilter.Songs, InnertubeSearchResult.Empty("aphex twin alpha", InnertubeSearchFilter.Songs))
            .Respond(InnertubeSearchFilter.Videos, Shelf("CCHdMIEGaaM", "Alpha", ["convar HUN"], 248_000));

        provider = Build(search: allowedSearch, isrcs: NoIsrcs, options: new YouTubeOptions { Enabled = true, AllowVideos = true });

        result = await provider.SearchAsync(Request(), CancellationToken.None);

        allowedSearch.Requests.Should().HaveCount(2);
        allowedSearch.Requests[1].Filter.Should().Be(InnertubeSearchFilter.Videos);
        result.Candidates.Should().ContainSingle().Which.RemotePath.Should().Be("CCHdMIEGaaM");
    }

    [Fact]
    public async Task Honours_the_pool_callback_between_queries()
    {
        // The songs query's pool is good enough: the videos query never runs even though videos are allowed.
        var search = new StubInnertubeClient()
            .Respond(InnertubeSearchFilter.Songs, Shelf("4D7u5KF7SP8", "Get Lucky", ["Daft Punk"], 370_000))
            .Respond(InnertubeSearchFilter.Videos, Shelf("CCHdMIEGaaM", "Alpha", ["convar HUN"], 248_000));

        var provider = Build(search: search, isrcs: NoIsrcs, options: new YouTubeOptions { Enabled = true, AllowVideos = true });

        var request = Request();
        request = request with { IsPoolGoodEnough = _ => true };

        var result = await provider.SearchAsync(request, CancellationToken.None);

        search.Requests.Should().ContainSingle().Which.Filter.Should().Be(InnertubeSearchFilter.Songs);
        result.Candidates.Should().ContainSingle();
    }

    [Fact]
    public async Task An_innertube_timeout_fails_that_query_and_the_next_one_still_runs()
    {
        // HttpClient reports its 20 s timeout as a TaskCanceledException while the caller's token is untouched.
        var search = new StubInnertubeClient()
            .Fail(InnertubeSearchFilter.Songs, new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"))
            .Respond(InnertubeSearchFilter.Videos, Shelf("CCHdMIEGaaM", "Alpha", ["convar HUN"], 248_000));

        var provider = Build(search: search, isrcs: NoIsrcs, options: new YouTubeOptions { Enabled = true, AllowVideos = true });

        var result = await provider.SearchAsync(Request(), CancellationToken.None);

        search.Requests.Should().HaveCount(2);
        result.Candidates.Should().ContainSingle().Which.RemotePath.Should().Be("CCHdMIEGaaM");
    }

    [Fact]
    public async Task A_cancelled_caller_still_stops_the_search()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var search = new StubInnertubeClient()
            .Fail(InnertubeSearchFilter.Songs, new TaskCanceledException("cancelled", null, cancellation.Token));

        var provider = Build(search: search, isrcs: NoIsrcs);

        var act = () => provider.SearchAsync(Request(), cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_disabled_source_answers_no_candidates_with_the_reason()
    {
        var provider = Build(options: new YouTubeOptions { Enabled = false });

        var result = await provider.SearchAsync(Request(), CancellationToken.None);

        result.Candidates.Should().BeEmpty();
        result.Message.Should().Be("YouTube is not enabled");
    }

    [Fact]
    public async Task The_grab_round_trips_through_the_handle()
    {
        var downloads = new StubYtDlpRunner();
        var provider = Build(downloads: downloads, options: new YouTubeOptions { DownloadsDir = Path.GetTempPath() });

        var candidate = YouTubeCandidateMapper.Map(
            Card("4D7u5KF7SP8", "Get Lucky", ["Daft Punk"], 370_000),
            "aphex twin alpha");

        var handle = await provider.GrabAsync(candidate, "queue-1", CancellationToken.None);

        handle.SourceType.Should().Be(SourceTypes.YouTube);
        downloads.Downloads.Should().ContainSingle().Which.DestinationDir
            .Should().EndWith("queue-1");

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Completed);
        status.CompletedPath.Should().NotBeNull();

        // Nothing to cancel: the download finished inside GrabAsync.
        await provider.CancelAsync(handle, CancellationToken.None);
    }

    private static SongSearchRequest Request() => new(
        1,
        "Alpha",
        "Aphex Twin",
        ["Aphex Twin"],
        "Selected Ambient Works",
        200_000,
        Wondarr.Core.Metadata.VersionFlags.None);

    private static InnertubeResult Card(
        string videoId,
        string title,
        string[] artists,
        int? durationMs = null) => new(
        videoId,
        title,
        artists,
        Album: null,
        durationMs,
        MusicVideoType: InnertubeVideoTypes.ArtTrack,
        IsExplicit: false);

    private static InnertubeSearchResult Shelf(
        string videoId,
        string title,
        string[] artists,
        int? durationMs = null) => new(
        "aphex twin alpha",
        InnertubeSearchFilter.Songs,
        TopResult: null,
        [new InnertubeResult(
            videoId,
            title,
            artists,
            Album: null,
            durationMs,
            MusicVideoType: InnertubeVideoTypes.ArtTrack,
            IsExplicit: false)]);

    private static YouTubeSourceProvider Build(
        StubInnertubeClient? search = null,
        StubYtDlpRunner? downloads = null,
        IReadOnlyList<string>? isrcs = null,
        YouTubeOptions? options = null) => new(
        search ?? new StubInnertubeClient(),
        downloads ?? new StubYtDlpRunner(),
        new StubIsrcSource(isrcs ?? []),
        new TestOptionsMonitor<YouTubeOptions>(options ?? new YouTubeOptions { Enabled = true }),
        NullLogger<YouTubeSourceProvider>.Instance);
}

/// <summary>Serves one scripted response per filter, in order; records every request.</summary>
internal sealed class StubInnertubeClient : IInnertubeClient
{
    private readonly Queue<(InnertubeSearchFilter Filter, InnertubeSearchResult? Result, Exception? Failure)> _responses = new();

    public List<InnertubeSearchRequest> Requests { get; } = [];

    public TimeSpan? PausedFor { get; set; }

    public StubInnertubeClient Respond(InnertubeSearchFilter filter, InnertubeSearchResult result)
    {
        _responses.Enqueue((filter, result, null));
        return this;
    }

    /// <summary>Scripts the next search to fail with <paramref name="failure"/>.</summary>
    public StubInnertubeClient Fail(InnertubeSearchFilter filter, Exception failure)
    {
        _responses.Enqueue((filter, null, failure));
        return this;
    }

    public Task<InnertubeSearchResult> SearchAsync(InnertubeSearchRequest request, CancellationToken cancellationToken)
    {
        Requests.Add(request);

        if (_responses.Count == 0)
        {
            throw new InvalidOperationException($"Nothing was scripted for '{request.Query}'.");
        }

        var (_, result, failure) = _responses.Dequeue();

        return failure is not null ? Task.FromException<InnertubeSearchResult>(failure) : Task.FromResult(result!);
    }

    public Task<InnertubePlaylist> BrowsePlaylistAsync(string playlistId, CancellationToken cancellationToken) =>
        Task.FromResult(new InnertubePlaylist([]));
}

/// <summary>Records every download; answers with the file it was asked to place.</summary>
internal sealed class StubYtDlpRunner : IYtDlpRunner
{
    public List<(string VideoId, string DestinationDir)> Downloads { get; } = [];

    public Task<YtDlpDownload> DownloadAsync(string videoId, string destinationDir, CancellationToken cancellationToken)
    {
        Downloads.Add((videoId, destinationDir));

        var path = Path.Combine(destinationDir, $"{videoId}.opus");
        var directory = Directory.CreateDirectory(destinationDir);
        File.WriteAllText(path, "opus");

        return Task.FromResult(new YtDlpDownload(videoId, path, "opus"));
    }

    public Task<YtDlpVideoDownload> DownloadVideoAsync(
        string videoId,
        string destinationDir,
        int? maxHeight,
        CancellationToken cancellationToken,
        Func<Task>? started = null) =>
        throw new NotSupportedException("The provider never downloads a music video.");

    public Task<int?> ReadBestHeightAsync(string videoId, int? maxHeight, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The provider never checks a music video's height.");

    public Task<YtDlpFormats> ProbeFormatsAsync(string videoId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The provider never probes formats.");

    public Task<YtDlpVideo> ReadVideoAsync(string videoId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The provider never reads a video's details.");
}

/// <summary>Serves the ISRCs it was built with.</summary>
internal sealed class StubIsrcSource(IReadOnlyList<string> isrcs) : ISongIsrcSource
{
    public Task<IReadOnlyList<string>> GetIsrcsAsync(long songId, CancellationToken cancellationToken) =>
        Task.FromResult(isrcs);
}
