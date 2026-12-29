using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wondarr.Core.Blocklisting;
using Wondarr.Core.Decisions;
using Wondarr.Core.Domain;
using Wondarr.Core.History;
using Wondarr.Core.Importing;
using Wondarr.Core.Messaging;
using Wondarr.Core.Metadata;
using Wondarr.Core.Persistence;
using Wondarr.Core.Searching;
using Wondarr.Core.Sources;
using FluentAssertions;
using Xunit;

namespace Wondarr.Core.Tests.Searching;

/// <summary>
/// The source-tier ordering (MATCHING_ENGINE §6.4): Soulseek first, YouTube only when Soulseek found
/// nothing the engine accepts, torrents last; a manual search fans out over every tier.
/// </summary>
public class SourceTierOrderingTests
{
    // The seeded song's profile is Standard 320: MP3-192 is allowed, MP3-320 is the cutoff.
    private const long BelowCutoff = 23;
    private const long AtCutoff = 29;

    private static readonly CancellationToken Token = CancellationToken.None;

    [Fact]
    public async Task Soulseek_first_youtube_only_when_soulseek_yields_nothing_acceptable()
    {
        // Soulseek answers with one accepted candidate: the YouTube tier is never asked.
        await using var host = await TierTestHost.CreateAsync(soulseekAccepted: true);
        var songId = await host.SeedSongAsync();

        await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: false, Token);

        host.Soulseek.Requests.Should().ContainSingle();
        host.YouTube.Searches.Should().Be(0, "Soulseek's accepted candidate stops the tier sequence");

        // Soulseek answers with only rejected candidates: the YouTube tier runs.
        await using var second = await TierTestHost.CreateAsync(soulseekAccepted: false);
        songId = await second.SeedSongAsync();

        await second.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: false, Token);

        second.Soulseek.Requests.Should().ContainSingle();
        second.YouTube.Searches.Should().Be(1, "nothing Soulseek found was accepted, so YouTube runs");
    }

    [Fact]
    public async Task Asks_youtube_when_every_soulseek_candidate_is_from_a_peer_on_cooldown()
    {
        await using var host = await TierTestHost.CreateAsync(soulseekAccepted: true, youtubeAccepts: true);
        var songId = await host.SeedSongAsync();
        await host.FailTwiceAsync("peer");

        var result = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: false, Token);

        host.YouTube.Searches.Should().Be(1, "every Soulseek candidate is rejected for the peer's cooldown");
        result.Outcome.Should().NotBe(SearchOutcome.NoAcceptableCandidate);

        // grab: false only judges, which the run records as Cancelled with "N acceptable of M".
        result.Outcome.Should().Be(SearchOutcome.Cancelled);
        result.Message.Should().StartWith("1 acceptable of 2 results");
        result.Decisions.Where(decision => decision.Accepted).Should().ContainSingle()
            .Which.Candidate.SourceType.Should().Be(SourceTypes.YouTube);
    }

    [Fact]
    public async Task Stops_at_soulseek_when_its_candidate_is_from_a_peer_in_good_standing()
    {
        await using var host = await TierTestHost.CreateAsync(soulseekAccepted: true, youtubeAccepts: true);
        var songId = await host.SeedSongAsync();
        await host.FailOnceAsync("peer");

        await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: false, Token);

        host.YouTube.Searches.Should().Be(0, "one failure is not a cooldown");
    }

    [Fact]
    public async Task Manual_search_fans_out()
    {
        await using var host = await TierTestHost.CreateAsync(soulseekAccepted: true);
        var songId = await host.SeedSongAsync();

        await host.Search.SearchAsync(songId, SearchTrigger.Manual, grab: false, Token);

        host.Soulseek.Requests.Should().ContainSingle();
        host.YouTube.Searches.Should().Be(1, "a manual search shows the user the whole pool");
    }

    [Theory]
    [InlineData(SourceTypes.Torznab)]
    [InlineData(SourceTypes.Newznab)]
    public async Task By_default_youtube_stops_the_search_before_torrents_and_usenet(string indexerType)
    {
        await using var host = await TierTestHost.CreateAsync(
            soulseekAccepted: false, youtubeAccepts: true, indexerType: indexerType, indexerAccepts: true);
        var songId = await host.SeedSongAsync();

        await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: false, Token);

        host.YouTube.Searches.Should().Be(1);
        host.Indexer!.Searches.Should().Be(0);
    }

    [Theory]
    [InlineData(SourceTypes.Torznab)]
    [InlineData(SourceTypes.Newznab)]
    public async Task With_torrents_first_an_accepted_release_means_youtube_is_never_asked(string indexerType)
    {
        await using var host = await TierTestHost.CreateAsync(
            soulseekAccepted: false,
            youtubeAccepts: true,
            indexerType: indexerType,
            indexerAccepts: true,
            torrentsBeforeYouTube: true);
        var songId = await host.SeedSongAsync();

        var result = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: false, Token);

        host.Indexer!.Searches.Should().Be(1);
        host.YouTube.Searches.Should().Be(0);
        result.Decisions.Single(decision => decision.Accepted).Score.SourcePreference.Should().Be(60);
    }

    [Fact]
    public async Task With_torrents_first_youtube_is_asked_when_no_release_is_acceptable()
    {
        await using var host = await TierTestHost.CreateAsync(
            soulseekAccepted: false,
            youtubeAccepts: true,
            indexerType: SourceTypes.Torznab,
            indexerAccepts: false,
            torrentsBeforeYouTube: true);
        var songId = await host.SeedSongAsync();

        var result = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: false, Token);

        host.Indexer!.Searches.Should().Be(1);
        host.YouTube.Searches.Should().Be(1);
        result.Decisions.Single(decision => decision.Accepted).Score.SourcePreference.Should().Be(30);
    }

    [Fact]
    public async Task With_torrents_first_an_accepted_soulseek_candidate_stops_before_both()
    {
        await using var host = await TierTestHost.CreateAsync(
            soulseekAccepted: true,
            youtubeAccepts: true,
            indexerType: SourceTypes.Torznab,
            indexerAccepts: true,
            torrentsBeforeYouTube: true);
        var songId = await host.SeedSongAsync();

        await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: false, Token);

        host.Indexer!.Searches.Should().Be(0);
        host.YouTube.Searches.Should().Be(0);
    }

    [Fact]
    public async Task With_torrents_first_a_manual_search_still_asks_every_source()
    {
        await using var host = await TierTestHost.CreateAsync(
            soulseekAccepted: true,
            youtubeAccepts: true,
            indexerType: SourceTypes.Torznab,
            indexerAccepts: true,
            torrentsBeforeYouTube: true);
        var songId = await host.SeedSongAsync();

        await host.Search.SearchAsync(songId, SearchTrigger.Manual, grab: false, Token);

        host.Soulseek.Requests.Should().ContainSingle();
        host.Indexer!.Searches.Should().Be(1);
        host.YouTube.Searches.Should().Be(1);
    }

    [Theory]
    [InlineData(false, "Alpha.mp3", BelowCutoff, 0)]
    [InlineData(true, "Alpha.mp3", BelowCutoff, 1)]
    [InlineData(true, "Alpha.mp3", AtCutoff, 0)]
    [InlineData(true, "Alpha (Reprise).mp3", AtCutoff, 1)]
    [InlineData(true, "Alpha (From Selected Ambient Works).mp3", AtCutoff, 0)]
    public async Task With_best_quality_first_only_a_file_of_the_song_that_meets_the_cutoff_ends_the_search(
        bool bestQualityFirst,
        string fileName,
        long qualityId,
        int youtubeSearches)
    {
        await using var host = await TierTestHost.CreateAsync(
            soulseekAccepted: true,
            bestQualityFirst: bestQualityFirst,
            soulseekFile: SearchTestHost.Candidate(
                "Music\\Aphex Twin\\" + fileName, qualityId: qualityId, extension: "mp3", sizeBytes: null) with
            {
                Parsed = SoulseekFilenameParser.Parse("Music\\Aphex Twin\\" + fileName).Parsed,
            });
        var songId = await host.SeedSongAsync();

        var result = await host.Search.SearchAsync(songId, SearchTrigger.Automatic, grab: false, Token);

        host.YouTube.Searches.Should().Be(youtubeSearches);
        result.Decisions.Should().ContainSingle().Which.Accepted.Should().BeTrue("a lesser file is kept, not refused");
    }
}

/// <summary>
/// One test's worth of searching with two sources in different tiers: a Soulseek fake and a YouTube
/// fake, both scripted from the test. The search service is built over the inner host's database with
/// the two fakes as its providers.
/// </summary>
internal sealed class TierTestHost : IAsyncDisposable
{
    private readonly SearchTestHost _inner;
    private readonly ServiceProvider _services;
    private readonly IServiceScope _scope;

    private TierTestHost(
        SearchTestHost inner,
        ServiceProvider services,
        IServiceScope scope,
        TierFakeSoulseek soulseek,
        TierFakeYouTube youtube)
    {
        _inner = inner;
        _services = services;
        _scope = scope;
        Soulseek = soulseek;
        YouTube = youtube;
    }

    public TierFakeSoulseek Soulseek { get; }

    public TierFakeYouTube YouTube { get; }

    public TierFakeIndexer? Indexer { get; private init; }

    public ISongSearchService Search => _scope.ServiceProvider.GetRequiredService<ISongSearchService>();

    public Task<long> SeedSongAsync() => _inner.SeedSongAsync();

    public Task FailTwiceAsync(string username) => FailAsync(username, 2);

    public Task FailOnceAsync(string username) => FailAsync(username, 1);

    private async Task FailAsync(string username, int times)
    {
        var users = _scope.ServiceProvider.GetRequiredService<ISoulseekUserService>();
        for (var i = 0; i < times; i++)
        {
            await users.RecordFailureAsync(username, CancellationToken.None);
        }
    }

    public static async Task<TierTestHost> CreateAsync(
        bool soulseekAccepted,
        bool youtubeAccepts = false,
        string? indexerType = null,
        bool indexerAccepts = false,
        bool torrentsBeforeYouTube = false,
        bool bestQualityFirst = false,
        Candidate? soulseekFile = null)
    {
        var inner = await SearchTestHost.CreateAsync();
        inner.Monitor.CurrentValue.TorrentsBeforeYouTube = torrentsBeforeYouTube;
        inner.Monitor.CurrentValue.BestQualityFirst = bestQualityFirst;
        var indexer = indexerType is null ? null : new TierFakeIndexer(indexerType, indexerAccepts);
        var soulseek = new TierFakeSoulseek(soulseekAccepted, soulseekFile);
        var youtube = new TierFakeYouTube(youtubeAccepts);

        // A second service collection over the same database, with the two tier fakes as its
        // providers — the inner host's own single scripted source is not used for searching.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(inner.Time);
        services.AddSingleton(inner.Monitor);
        services.AddSingleton<DecisionEngine>();
        services.AddSingleton<ISourceProvider>(soulseek);
        services.AddSingleton<ISourceProvider>(youtube);

        if (indexer is not null)
        {
            services.AddSingleton<ISourceProvider>(indexer);
        }

        services.AddDbContext<WondarrDbContext>(builder => builder
            .UseSqlite($"Data Source={inner.Database.FilePath}")
            .UseSnakeCaseNamingConvention());
        services.AddScoped<ISearchRunService, SearchRunService>();
        services.AddScoped<IQueueService, QueueService>();
        services.AddScoped<IBlocklistService, BlocklistService>();
        services.AddScoped<ISoulseekUserService, SoulseekUserService>();
        services.AddScoped<IHistoryService, HistoryService>();
        services.AddSingleton<IEventAggregator, EventAggregator>();
        services.AddScoped<SlotWaitContext>();
        services.AddSingleton<SlotWaiters>();
        services.AddScoped<ISongSearchService, SongSearchService>();
        var built = services.BuildServiceProvider();
        var scope = built.CreateScope();

        return new TierTestHost(inner, built, scope, soulseek, youtube) { Indexer = indexer };
    }

    public async ValueTask DisposeAsync()
    {
        _scope.Dispose();
        await _services.DisposeAsync();
        await _inner.DisposeAsync();
    }
}

/// <summary>A Soulseek-shaped fake whose search answers with one accepted or one rejected candidate.</summary>
internal sealed class TierFakeSoulseek(bool accepted, Candidate? file = null) : ISourceProvider
{
    public List<SongSearchRequest> Requests { get; } = [];

    public string SourceType => SourceTypes.Soulseek;

    public Task<(bool Available, string? Reason)> GetAvailabilityAsync(CancellationToken cancellationToken) =>
        Task.FromResult<(bool, string?)>((true, null));

    public Task<SourceSearchResult> SearchAsync(SongSearchRequest request, CancellationToken cancellationToken)
    {
        Requests.Add(request);

        // One candidate: a clean fast peer when accepted, a live radio edit when not.
        var candidate = accepted
            ? file ?? SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha.flac")
            : SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha (Live).flac", VersionFlags.Live);

        return Task.FromResult(new SourceSearchResult([candidate], ["aphex twin alpha"]));
    }

    public Task<GrabHandle> GrabAsync(Candidate candidate, string destination, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The tier tests never grab.");

    public Task<DownloadStatus> GetStatusAsync(GrabHandle handle, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The tier tests never grab.");

    public Task CancelAsync(GrabHandle handle, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>A YouTube-shaped fake that records whether it was searched.</summary>
internal sealed class TierFakeYouTube(bool accepts = false) : ISourceProvider
{
    public int Searches { get; private set; }

    public string SourceType => SourceTypes.YouTube;

    public Task<(bool Available, string? Reason)> GetAvailabilityAsync(CancellationToken cancellationToken) =>
        Task.FromResult<(bool, string?)>((true, null));

    public Task<SourceSearchResult> SearchAsync(SongSearchRequest request, CancellationToken cancellationToken)
    {
        Searches++;

        IReadOnlyList<Candidate> found = accepts
            ? [SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha.flac", provider: "tube") with { SourceType = SourceTypes.YouTube }]
            : [];

        return Task.FromResult(new SourceSearchResult(found, ["aphex twin alpha"]));
    }

    public Task<GrabHandle> GrabAsync(Candidate candidate, string destination, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The tier tests never grab.");

    public Task<DownloadStatus> GetStatusAsync(GrabHandle handle, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The tier tests never grab.");

    public Task CancelAsync(GrabHandle handle, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>A torrent- or usenet-shaped fake with one accepted or one rejected candidate.</summary>
internal sealed class TierFakeIndexer(string sourceType, bool accepts) : ISourceProvider
{
    public int Searches { get; private set; }

    public string SourceType => sourceType;

    public Task<(bool Available, string? Reason)> GetAvailabilityAsync(CancellationToken cancellationToken) =>
        Task.FromResult<(bool, string?)>((true, null));

    public Task<SourceSearchResult> SearchAsync(SongSearchRequest request, CancellationToken cancellationToken)
    {
        Searches++;

        var candidate = accepts
            ? SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha.flac", provider: "indexer")
            : SearchTestHost.Candidate("Music\\Aphex Twin\\Alpha (Live).flac", VersionFlags.Live, provider: "indexer");

        return Task.FromResult(new SourceSearchResult(
            [candidate with { SourceType = sourceType, BlocklistKey = sourceType + ":alpha" }],
            ["aphex twin alpha"]));
    }

    public Task<GrabHandle> GrabAsync(Candidate candidate, string destination, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The tier tests never grab.");

    public Task<DownloadStatus> GetStatusAsync(GrabHandle handle, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The tier tests never grab.");

    public Task CancelAsync(GrabHandle handle, CancellationToken cancellationToken) => Task.CompletedTask;
}
