using System.Collections.Concurrent;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Wondarr.Core.Decisions;
using Wondarr.Core.Domain;
using Wondarr.Core.Logging;
using Wondarr.Core.DownloadClients;
using Wondarr.Core.Indexers;
using Wondarr.Core.Metadata;
using Wondarr.Core.Metadata.MusicBrainz;
using Wondarr.Core.Organizer;
using Wondarr.Core.Sources;
using Wondarr.Sources.Tests.Torznab.Indexers;
using Wondarr.Sources.Tests.Torznab.Parsing;
using Wondarr.Sources.Torznab.Clients;
using Wondarr.Sources.Torznab.Indexers;
using Wondarr.Sources.Torznab.Searching;
using Xunit;

namespace Wondarr.Sources.Tests.Torznab.Searching;

/// <summary>
/// The indexer sources' search (P7-04): the releases asked for, the budget, de-duplication, the file
/// lists, the matcher's candidates. Every indexer, client and MusicBrainz answer is a fake.
/// </summary>
public sealed partial class IndexerSourceProviderTests
{
    private const string Recording = "rec-digital-love";
    private const string AlbumRelease = "rel-discovery";
    private const int DurationMs = 301_000;

    /// <summary>About 900 kbps for 301 s: a plausible FLAC track.</summary>
    private const long FlacTrackSize = 33_000_000;

    private static readonly string[] DiscoveryTracks =
    [
        "One More Time", "Aerodynamic", "Digital Love", "Harder, Better, Faster, Stronger", "Crescendolls",
        "Nightvision", "Superheroes", "High Life", "Something About Us", "Voyager", "Veridis Quo", "Short Circuit",
    ];

    [Fact]
    public async Task Asks_for_the_album_context_first_then_albums_singles_and_compilations()
    {
        var indexer = new FakeIndexerClient();
        var provider = Provider(indexer, out _);

        var result = await provider.SearchAsync(Request(), CancellationToken.None);

        result.Queries.Should().Equal(
            "Daft Punk Discovery",
            "Daft Punk Digital Love",
            "Various Artists Musique Club Hits");
        indexer.Queries.Select(query => query.Album).Should().Equal("Discovery", "Digital Love", "Musique Club Hits");
        indexer.Queries[0].Year.Should().Be(2001);
    }

    [Fact]
    public async Task Finds_the_wanted_file_in_a_torrent_and_carries_the_container()
    {
        var torrent = AlbumTorrent("Daft Punk - Discovery (2001) [FLAC]");
        var indexer = new FakeIndexerClient
        {
            Answer = query => query.Album == "Discovery"
                ? [Release("Daft Punk - Discovery (2001) [FLAC]", "guid-1", seeders: 12, downloadUrl: "https://indexer.example/dl/1")]
                : [],
            Download = _ => new IndexerDownload(torrent, null),
        };
        var provider = Provider(indexer, out _);

        var result = await provider.SearchAsync(Request(), CancellationToken.None);

        var candidate = result.Candidates.Should().ContainSingle().Subject;
        candidate.SourceType.Should().Be(SourceTypes.Torznab);
        candidate.RemotePath.Should().Be("Daft Punk - Discovery (2001) [FLAC]/03 - Digital Love.flac");
        candidate.DisplayName.Should().Be("03 - Digital Love.flac");
        candidate.Container.Should().Be(CandidateContainer.AlbumContainer);
        candidate.QualityId.Should().Be(QualityId("FLAC"));
        candidate.SizeBytes.Should().Be(FlacTrackSize);
        candidate.Parsed.Artist.Should().Be("Daft Punk");
        candidate.Availability.Seeders.Should().Be(12);
        candidate.Availability.FileListKnown.Should().BeTrue();
        candidate.Release!.FileIndex.Should().Be(2);
        candidate.Release.Files.Should().HaveCount(13);
        candidate.Release.InfoHash.Should().MatchRegex("^[0-9a-f]{40}$");
        candidate.BlocklistKey.Should().Be(BlocklistKeys.Torrent(candidate.Release.InfoHash!, candidate.RemotePath));
    }

    [Fact]
    public async Task A_release_without_the_song_gives_no_candidate_and_is_counted()
    {
        var torrent = AlbumTorrent("Daft Punk - Homework (1997) [FLAC]", ["Daftendirekt", "WDPK 83.7 FM", "Revolution 909"]);
        var indexer = new FakeIndexerClient
        {
            Answer = query => query.Album == "Discovery"
                ? [Release("Daft Punk - Homework (1997) [FLAC]", "guid-2", seeders: 3, downloadUrl: "https://indexer.example/dl/2")]
                : [],
            Download = _ => new IndexerDownload(torrent, null),
        };
        var provider = Provider(indexer, out _);

        var result = await provider.SearchAsync(Request(), CancellationToken.None);

        result.Candidates.Should().BeEmpty();
        result.Message.Should().Contain("1 release(s) did not contain the song");
    }

    [Fact]
    public async Task A_release_on_two_indexers_is_read_once()
    {
        var torrent = AlbumTorrent("Daft Punk - Discovery (2001) [FLAC]");
        const string hash = "0123456789abcdef0123456789abcdef01234567";
        var indexer = new FakeIndexerClient
        {
            Answer = query => query.Album == "Discovery"
                ? [Release("Daft Punk - Discovery (2001) [FLAC]", "guid-a", seeders: 5, downloadUrl: "https://a.example/1", infoHash: hash)]
                : [],
            Download = _ => new IndexerDownload(torrent, null),
        };
        var provider = Provider(indexer, out _, indexerCount: 2);

        var result = await provider.SearchAsync(Request(), CancellationToken.None);

        indexer.Downloads.Should().Be(1);
        result.Candidates.Should().ContainSingle();
    }

    [Fact]
    public async Task A_magnet_without_a_file_list_is_a_file_list_unknown_candidate()
    {
        const string magnet = "magnet:?xt=urn:btih:0123456789ABCDEF0123456789ABCDEF01234567&dn=Discovery";
        var indexer = new FakeIndexerClient
        {
            Answer = query => query.Album == "Discovery"
                ? [Release("Daft Punk - Discovery (2001) [FLAC]", "guid-m", seeders: 40, downloadUrl: magnet, magnetUrl: magnet)]
                : [],
        };
        var provider = Provider(indexer, out _);

        var result = await provider.SearchAsync(Request(), CancellationToken.None);

        indexer.Downloads.Should().Be(0);
        var candidate = result.Candidates.Should().ContainSingle().Subject;
        candidate.RemotePath.Should().Be("Daft Punk - Discovery (2001) [FLAC]");
        candidate.Availability.FileListKnown.Should().BeFalse();
        candidate.Release!.FileIndex.Should().BeNull();
        candidate.Release.Files.Should().BeNull();
        candidate.Release.InfoHash.Should().Be("0123456789abcdef0123456789abcdef01234567");
        candidate.QualityId.Should().Be(QualityId("FLAC"));
    }

    [Fact]
    public async Task The_budget_stops_a_slow_indexer_and_keeps_what_the_others_found()
    {
        var torrent = AlbumTorrent("Daft Punk - Discovery (2001) [FLAC]");
        var indexer = new FakeIndexerClient
        {
            Answer = query => query.Album == "Discovery"
                ? [Release("Daft Punk - Discovery (2001) [FLAC]", "guid-1", seeders: 9, downloadUrl: "https://indexer.example/dl/1")]
                : [],
            Download = _ => new IndexerDownload(torrent, null),
            Hang = indexerId => indexerId == 2,
        };
        var provider = Provider(indexer, out _, indexerCount: 2, budget: TimeSpan.FromSeconds(1));

        var started = DateTime.UtcNow;
        var result = await provider.SearchAsync(Request(), CancellationToken.None);

        (DateTime.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(15));
        result.Candidates.Should().ContainSingle();
        result.Queries.Should().ContainSingle("the budget was spent on the first release");
        result.Message.Should().Contain("stopped after 1 s");
    }

    [Fact]
    public async Task A_usenet_post_lists_its_plain_audio_files_and_the_engine_does_not_hold_its_size_against_it()
    {
        var nzb = AlbumNzb();
        var indexer = new FakeIndexerClient
        {
            Answer = query => query.Album == "Discovery"
                ?
                [
                    Release(
                        "Daft Punk - Discovery (2001) [FLAC]",
                        "nzb-guid-1",
                        grabs: 30,
                        downloadUrl: "https://usenet.example/get/1",
                        size: 2_000L * 1024 * 1024,
                        protocol: DownloadProtocol.Usenet),
                ]
                : [],
            Download = _ => new IndexerDownload(nzb, null),
        };
        var provider = Provider(indexer, out _, protocol: DownloadProtocol.Usenet);

        var result = await provider.SearchAsync(Request(), CancellationToken.None);

        var candidate = result.Candidates.Should().ContainSingle().Subject;
        candidate.SourceType.Should().Be(SourceTypes.Newznab);
        candidate.Release!.Song!.SongArtist.Should().Be("Daft Punk", "the matcher is told the song's own artist");
        candidate.RemotePath.Should().Be("03 - Digital Love.flac");
        candidate.BlocklistKey.Should().Be(BlocklistKeys.Usenet("nzb-guid-1", "03 - Digital Love.flac"));

        var context = new DecisionContext
        {
            SongTitle = "Digital Love",
            MainArtists = ["Daft Punk"],
            SongDurationMs = DurationMs,
            Profile = SeedData.QualityProfiles.Single(profile => profile.Id == SeedData.LosslessProfileId),
            Qualities = SeedData.Qualities.ToDictionary(quality => quality.Id, quality => quality),
            MaxContainerSizeBytes = 1_500L * 1024 * 1024,
        };
        // A clean post is trimmed to the wanted file by SABnzbd, so only a post that downloads whole is held to the limit.
        var decision = new DecisionEngine().Evaluate(context, [candidate]).Single();
        decision.Rejections.Select(rejection => rejection.Reason).Should().NotContain(RejectionReason.ContainerTooLarge);
    }

    [Fact]
    public async Task A_post_with_a_32_kb_subject_is_read_as_nameless_and_the_other_candidates_stay()
    {
        var hostile = $"<nzb><file subject=\"{string.Join(' ', Enumerable.Repeat("a.bcd", 5_400))}\"><segments><segment bytes=\"10\">x</segment></segments></file></nzb>";
        var album = AlbumNzb();
        var indexer = new FakeIndexerClient
        {
            Answer = query => query.Album == "Discovery"
                ?
                [
                    Release("Daft Punk - Discovery (2001) [FLAC]", "nzb-guid-hostile", downloadUrl: "https://usenet.example/get/hostile", protocol: DownloadProtocol.Usenet),
                    Release("Daft Punk - Discovery (2001) [FLAC] [Remaster]", "nzb-guid-fine", downloadUrl: "https://usenet.example/get/fine", protocol: DownloadProtocol.Usenet),
                ]
                : [],
            Download = release => new IndexerDownload(release.DownloadUrl!.EndsWith("hostile", StringComparison.Ordinal) ? Encoding.UTF8.GetBytes(hostile) : album, null),
        };
        var provider = Provider(indexer, out _, protocol: DownloadProtocol.Usenet);

        var result = await provider.SearchAsync(Request(), CancellationToken.None);

        result.Candidates.Should().Contain(candidate => candidate.RemotePath == "03 - Digital Love.flac" && candidate.BlocklistKey == BlocklistKeys.Usenet("nzb-guid-fine", "03 - Digital Love.flac"));
    }

    [Fact]
    public async Task An_obfuscated_nzb_is_a_file_list_unknown_candidate()
    {
        var nzb = Nzb(("a1b2c3d4e5f6a7b8c9d0e1f2.rar", 900_000_000), ("a1b2c3d4e5f6a7b8c9d0e1f2.par2", 40_000));
        var indexer = new FakeIndexerClient
        {
            Answer = query => query.Album == "Discovery"
                ? [Release("Daft Punk - Discovery (2001) [FLAC]", "nzb-guid-2", downloadUrl: "https://usenet.example/get/2", protocol: DownloadProtocol.Usenet)]
                : [],
            Download = _ => new IndexerDownload(nzb, null),
        };
        var provider = Provider(indexer, out _, protocol: DownloadProtocol.Usenet);

        var result = await provider.SearchAsync(Request(), CancellationToken.None);

        var candidate = result.Candidates.Should().ContainSingle().Subject;
        candidate.RemotePath.Should().Be("Daft Punk - Discovery (2001) [FLAC]");
        candidate.Availability.FileListKnown.Should().BeFalse();
        candidate.Release!.Size.Should().Be(900_040_000, "the whole post downloads, the Par2 volume included");
    }

    [Fact]
    public async Task A_song_filed_under_singles_is_judged_against_the_album_the_search_targeted()
    {
        // The Plexamp preset files a lone song under the pseudo-album "Singles" (no MusicBrainz release id);
        // its releases still come from the recording, and the first is the album it is on.
        var nzb = Nzb(("a1b2c3d4e5f6a7b8c9d0e1f2.rar", 900_000_000), ("a1b2c3d4e5f6a7b8c9d0e1f2.par2", 40_000));
        var indexer = new FakeIndexerClient
        {
            Answer = query => query.Album == "Discovery"
                ?
                [
                    Release("Daft.Punk-Discovery-CD-FLAC-2001-GRP", "nzb-guid-3", downloadUrl: "https://usenet.example/get/3", protocol: DownloadProtocol.Usenet),
                    Release("Daft.Punk-Human.After.All-CD-FLAC-2005-GRP", "nzb-guid-4", downloadUrl: "https://usenet.example/get/4", protocol: DownloadProtocol.Usenet),
                ]
                : [],
            Download = _ => new IndexerDownload(nzb, null),
        };
        var provider = Provider(indexer, out _, protocol: DownloadProtocol.Usenet);

        var result = await provider.SearchAsync(Request() with { AlbumTitle = "Singles", AlbumKind = AlbumContextKind.PseudoSingles, AlbumMbReleaseId = null }, CancellationToken.None);

        result.Candidates.Should().HaveCount(2);
        result.Candidates.Select(candidate => candidate.Release!.Song!.SongAlbum).Should().OnlyContain(album => album == null, "no release is named \"Singles\"");
        result.Candidates.Select(candidate => candidate.Release!.Song!.TargetAlbum).Should().OnlyContain(album => album == "Discovery");

        var context = new DecisionContext
        {
            SongTitle = "Digital Love",
            MainArtists = ["Daft Punk"],
            SongDurationMs = DurationMs,
            AlbumTitle = "Singles",
            AlbumKind = AlbumContextKind.PseudoSingles,
            Profile = SeedData.QualityProfiles.Single(profile => profile.Id == SeedData.LosslessProfileId),
            Qualities = SeedData.Qualities.ToDictionary(quality => quality.Id, quality => quality),
            MaxContainerSizeBytes = 2_000L * 1024 * 1024,
        };
        var decisions = new DecisionEngine().Evaluate(context, result.Candidates);

        var own = decisions.Single(decision => decision.Candidate.Release!.Title.Contains("Discovery", StringComparison.Ordinal));
        var other = decisions.Single(decision => decision.Candidate.Release!.Title.Contains("Human", StringComparison.Ordinal));
        own.Rejections.Select(rejection => rejection.Reason).Should().NotContain([RejectionReason.TitleMismatch, RejectionReason.ArtistMismatch]);
        other.Rejections.Select(rejection => rejection.Reason).Should().Contain(RejectionReason.TitleMismatch);
    }

    [Fact]
    public async Task A_song_filed_under_a_real_album_carries_the_album_and_the_release_the_search_targeted()
    {
        var nzb = Nzb(("a1b2c3d4e5f6a7b8c9d0e1f2.rar", 900_000_000), ("a1b2c3d4e5f6a7b8c9d0e1f2.par2", 40_000));
        var indexer = new FakeIndexerClient
        {
            Answer = query => query.Album == "Digital Love"
                ? [Release("Daft.Punk-Digital.Love-SINGLE-FLAC-2001-GRP", "nzb-guid-5", downloadUrl: "https://usenet.example/get/5", protocol: DownloadProtocol.Usenet)]
                : [],
            Download = _ => new IndexerDownload(nzb, null),
        };
        var provider = Provider(indexer, out _, protocol: DownloadProtocol.Usenet);

        var result = await provider.SearchAsync(Request(), CancellationToken.None);

        var song = result.Candidates.Should().ContainSingle().Subject.Release!.Song!;
        song.SongAlbum.Should().Be("Discovery", "the album context is a real release");
        song.TargetAlbum.Should().Be("Digital Love", "the search that found the single targeted the single");
    }

    [Theory]
    [InlineData(AlbumContextKind.Album, "Discovery")]
    [InlineData(AlbumContextKind.PseudoSingles, null)]
    [InlineData(AlbumContextKind.Compilation, null)]
    public async Task The_album_context_kind_decides_whether_its_title_is_the_songs_album_not_the_release_id(AlbumContextKind kind, string? expected)
    {
        // A real album that only Deezer knows has no MusicBrainz release id and is still the song's album.
        var nzb = Nzb(("a1b2c3d4e5f6a7b8c9d0e1f2.rar", 900_000_000), ("a1b2c3d4e5f6a7b8c9d0e1f2.par2", 40_000));
        var indexer = new FakeIndexerClient
        {
            Answer = query => query.Album == "Digital Love"
                ? [Release("Daft.Punk-Digital.Love-SINGLE-FLAC-2001-GRP", "nzb-guid-6", downloadUrl: "https://usenet.example/get/6", protocol: DownloadProtocol.Usenet)]
                : [],
            Download = _ => new IndexerDownload(nzb, null),
        };
        var provider = Provider(indexer, out _, protocol: DownloadProtocol.Usenet);

        var result = await provider.SearchAsync(Request() with { AlbumKind = kind, AlbumMbReleaseId = null }, CancellationToken.None);

        result.Candidates.Should().ContainSingle().Which.Release!.Song!.SongAlbum.Should().Be(expected);
    }

    [Fact]
    public async Task A_file_whose_extension_names_another_codec_takes_the_file_s_quality()
    {
        // The release claims FLAC; the matched file is an MP3 at about 320 kbps.
        var torrent = AlbumTorrent("Daft Punk - Discovery (2001) [FLAC]", extension: "mp3", trackSize: 12_000_000);
        var indexer = new FakeIndexerClient
        {
            Answer = query => query.Album == "Discovery"
                ? [Release("Daft Punk - Discovery (2001) [FLAC]", "guid-1", seeders: 4, downloadUrl: "https://indexer.example/dl/1")]
                : [],
            Download = _ => new IndexerDownload(torrent, null),
        };
        var provider = Provider(indexer, out _);

        var result = await provider.SearchAsync(Request(), CancellationToken.None);

        var candidate = result.Candidates.Should().ContainSingle().Subject;
        candidate.Extension.Should().Be("mp3");
        SeedData.Qualities.Single(quality => quality.Id == candidate.QualityId).Lossless.Should().BeFalse();
    }

    [Fact]
    public async Task A_spent_budget_is_reported_as_the_budget_even_when_the_client_wraps_the_cancellation()
    {
        var indexer = new FakeIndexerClient { HangWrapped = indexerId => indexerId == 2 };
        var provider = Provider(indexer, out _, indexerCount: 2, budget: TimeSpan.FromSeconds(1));

        var result = await provider.SearchAsync(Request(), CancellationToken.None);

        result.Message.Should().Contain("stopped after 1 s");
        result.Message.Should().NotContain("failed", "the budget ran out, the indexer did not fail");
    }

    [Fact]
    public async Task A_failing_indexer_is_named_in_the_message_and_the_search_goes_on()
    {
        var indexer = new FakeIndexerClient { Fail = indexerId => indexerId == 1 };
        var provider = Provider(indexer, out _);

        var result = await provider.SearchAsync(Request(), CancellationToken.None);

        result.Candidates.Should().BeEmpty();
        result.Queries.Should().HaveCount(3);
        result.Message.Should().Be("Torrents: failed: Indexer 1");
    }

    [Fact]
    public async Task An_indexer_that_times_out_is_a_failed_indexer_not_a_silent_empty_answer()
    {
        var indexer = new FakeIndexerClient { TimeOut = indexerId => indexerId == 1 };
        var provider = Provider(indexer, out _);

        var result = await provider.SearchAsync(Request(), CancellationToken.None);

        result.Candidates.Should().BeEmpty();
        result.Queries.Should().HaveCount(3);
        result.Message.Should().Be("Torrents: failed: Indexer 1");
    }

    [Theory]
    [InlineData(false, true, "Torrents: no enabled torrent indexer")]
    [InlineData(true, false, "Torrents: no enabled torrent download client")]
    [InlineData(true, true, null)]
    public async Task Is_available_with_an_enabled_indexer_and_client(bool indexerEnabled, bool clientEnabled, string? reason)
    {
        var provider = Provider(new FakeIndexerClient(), out var rows);
        rows.Indexers.ForEach(row => row.Enabled = indexerEnabled);
        rows.Clients.ForEach(row => row.Enabled = clientEnabled);

        var (available, why) = await provider.GetAvailabilityAsync(CancellationToken.None);

        available.Should().Be(reason is null);
        why.Should().Be(reason);
    }

    [Fact]
    public async Task A_usenet_indexer_is_not_asked_by_the_torrent_source()
    {
        var indexer = new FakeIndexerClient();
        var provider = Provider(indexer, out var rows);
        rows.Indexers.ForEach(row => row.Protocol = DownloadProtocol.Usenet);

        var (available, _) = await provider.GetAvailabilityAsync(CancellationToken.None);

        available.Should().BeFalse();
    }

    [Fact]
    public async Task A_gazelle_search_never_requests_a_link_with_usetoken_not_even_for_releases_beyond_the_file_list_limit()
    {
        // Six releases: the five best-seeded get file lists, the sixth is downloaded to read its files.
        var handler = new RecordingHandler(request =>
        {
            var query = request.RequestUri!.Query;

            return query.Contains("action=browse", StringComparison.Ordinal) ? TorznabFixtures.Response("gazelle-browse.json")
                : query.Contains("action=torrent", StringComparison.Ordinal) ? TorznabFixtures.Response("gazelle-torrent.json")
                : new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(AlbumTorrent("Daft Punk - Discovery (2001) [MP3 320]")) };
        });
        var gazelle = new GazelleClient(new StaticHttpClientFactory(handler), new SecretRegistry(), new SkippingTime(), NullLogger<GazelleClient>.Instance);
        var provider = Provider(
            gazelle,
            out _,
            indexerType: "gazelle",
            indexerSettings: """{"url":"https://redacted.example","apiKey":"gazelle-secret-key","useFreeleechTokens":true}""");

        var result = await provider.SearchAsync(Request(), CancellationToken.None);

        GazelleClient.FileListsPerSearch.Should().BeLessThan(6);
        handler.Requests.Should().Contain(
            request => request.Query.Contains("action=download&id=706", StringComparison.Ordinal),
            "the sixth release is read by downloading its .torrent");
        handler.Requests.Should().NotContain(request => request.Query.Contains("usetoken", StringComparison.Ordinal));
        result.Candidates.Should().NotBeEmpty();
    }

    private static SongSearchRequest Request() =>
        new(1, "Digital Love", "Daft Punk", ["Daft Punk"], "Discovery", DurationMs, VersionFlags.None)
        {
            MbRecordingId = Recording,
            AlbumKind = AlbumContextKind.Album,
            AlbumMbReleaseId = AlbumRelease,
            AlbumTrackNo = 3,
        };

    private static long QualityId(string name) => SeedData.Qualities.Single(quality => quality.Name == name).Id;

    private static IndexerSourceProvider Provider(
        IIndexerClient client,
        out Rows rows,
        int indexerCount = 1,
        DownloadProtocol protocol = DownloadProtocol.Torrent,
        TimeSpan? budget = null,
        string? indexerType = null,
        string? indexerSettings = null,
        NzbCache? nzbCache = null,
        ISecretRegistry? secrets = null,
        TimeProvider? time = null,
        NzbCooldowns? cooldowns = null,
        ILogger<IndexerSourceProvider>? logger = null,
        Func<DownloadProtocol, ContainerListing, ContainerMatchRequest, string, DateTimeOffset, Candidate?>? buildCandidate = null,
        TorrentListingCache? torrentListings = null)
    {
        rows = new Rows(
            [.. Enumerable.Range(1, indexerCount).Select(id => new Indexer
            {
                Id = id,
                Name = $"Indexer {id}",
                Type = indexerType ?? (protocol == DownloadProtocol.Torrent ? "torznab" : "newznab"),
                Settings = indexerSettings ?? "{}",
                Protocol = protocol,
                Priority = 25,
            })],
            [new DownloadClient { Id = 1, Name = "Client", Type = "qbittorrent", Protocol = protocol }]);

        var services = new ServiceCollection();
        services.AddSingleton<IIndexerService>(new FakeIndexerService(rows));
        services.AddSingleton<IDownloadClientService>(new FakeDownloadClientService(rows));
        services.AddSingleton<IMusicBrainzClient>(new FakeMusicBrainz());
        var provider = services.BuildServiceProvider();

        return new IndexerSourceProvider(
            protocol,
            provider.GetRequiredService<IServiceScopeFactory>(),
            new SingleClientFactory(client),
            Substitute.For<ITorrentClient>(),
            Substitute.For<IUsenetClient>(),
            Substitute.For<IDiskOperations>(),
            Substitute.For<IOptionsMonitor<ImportOptions>>(),
            time ?? TimeProvider.System,
            logger ?? NullLogger<IndexerSourceProvider>.Instance,
            budget,
            nzbCache,
            secrets,
            nzbCooldowns: cooldowns,
            buildCandidate: buildCandidate,
            torrentListings: torrentListings);
    }

    private static IndexerRelease Release(
        string title,
        string guid,
        int? seeders = null,
        int? grabs = null,
        string? downloadUrl = null,
        string? magnetUrl = null,
        string? infoHash = null,
        long? size = null,
        DownloadProtocol protocol = DownloadProtocol.Torrent) =>
        new(title, guid, downloadUrl, magnetUrl, infoHash, size, DateTimeOffset.UtcNow.AddDays(-30), seeders, null, grabs, [3040], 1, null, protocol, 1, "Indexer 1", null);

    /// <summary>A twelve-track FLAC album with its cover: track 3 is the song.</summary>
    private static byte[] AlbumTorrent(string name, string[]? titles = null, string extension = "flac", long trackSize = FlacTrackSize)
    {
        var tracks = titles ?? DiscoveryTracks;
        var entries = tracks
            .Select((title, index) => (Path: $"{index + 1:00} - {title}.{extension}", Size: trackSize))
            .Append((Path: "cover.jpg", Size: 250_000L))
            .ToArray();

        var writer = new BencodeWriter().BeginDict().Str("info").BeginDict().Str("name").Str(name).Str("files").BeginList();

        foreach (var (path, size) in entries)
        {
            writer.BeginDict().Str("length").Int(size).Str("path").BeginList().Str(path).End().End();
        }

        return writer.End().Str("piece length").Int(32_768).End().End().ToArray();
    }

    private static byte[] AlbumNzb() =>
        Nzb([.. DiscoveryTracks.Select((title, index) => ($"{index + 1:00} - {title}.flac", FlacTrackSize)), ("Discovery.par2", 40_000L)]);

    private static byte[] Nzb(params (string Name, long Size)[] files)
    {
        var xml = new StringBuilder("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<nzb xmlns=\"http://www.newzbin.com/DTD/2003/nzb\">\n");

        for (var index = 0; index < files.Length; index++)
        {
            var (name, size) = files[index];
            xml.Append($"<file poster=\"p\" date=\"0\" subject=\"[{index + 1}/{files.Length}] - &quot;{name}&quot; yEnc (1/1)\">")
                .Append("<groups><group>alt.binaries.sounds.flac</group></groups>")
                .Append($"<segments><segment bytes=\"{size}\" number=\"1\">id{index}@example</segment></segments></file>\n");
        }

        return Encoding.UTF8.GetBytes(xml.Append("</nzb>").ToString());
    }

    private sealed record Rows(List<Indexer> Indexers, List<DownloadClient> Clients);

    private sealed class FakeIndexerClient : IIndexerClient
    {
        public Func<ReleaseQuery, IReadOnlyList<IndexerRelease>> Answer { get; init; } = _ => [];

        public Func<IndexerRelease, IndexerDownload> Download { get; init; } = _ => throw new IndexerException("no download");

        public Func<long, bool> Hang { get; init; } = _ => false;

        public Func<long, bool> Fail { get; init; } = _ => false;

        /// <summary>Hung indexers whose client wraps the cancellation in an <see cref="IndexerException"/> when the budget fires.</summary>
        public Func<long, bool> HangWrapped { get; init; } = _ => false;

        /// <summary>Indexers whose HTTP client times out: a <see cref="TaskCanceledException"/> with the caller's token untouched.</summary>
        public Func<long, bool> TimeOut { get; init; } = _ => false;

        public ConcurrentQueue<ReleaseQuery> QueryLog { get; } = new();

        public List<ReleaseQuery> Queries => [.. QueryLog];

        public int Downloads => _downloads;

        private int _downloads;

        public async Task<IReadOnlyList<IndexerRelease>> SearchAsync(Indexer indexer, ReleaseQuery query, CancellationToken cancellationToken)
        {
            if (indexer.Id == 1)
            {
                QueryLog.Enqueue(query);
            }

            if (Hang(indexer.Id))
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            if (HangWrapped(indexer.Id))
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException exception)
                {
                    throw new IndexerException("The indexer could not be reached.", exception);
                }
            }

            if (Fail(indexer.Id))
            {
                throw new IndexerException("The indexer answered 500.");
            }

            if (TimeOut(indexer.Id))
            {
                throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout");
            }

            return [.. Answer(query).Select(release => release with { IndexerId = indexer.Id, IndexerName = indexer.Name })];
        }

        public Task<IndexerDownload> DownloadAsync(Indexer indexer, IndexerRelease release, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _downloads);
            return Task.FromResult(Download(release));
        }
    }

    private sealed class SingleClientFactory(IIndexerClient client) : IIndexerClientFactory
    {
        public IIndexerClient GetClient(Indexer indexer) => client;
    }

    private sealed class FakeIndexerService(Rows rows) : IIndexerService
    {
        public Task<IReadOnlyList<Indexer>> ListAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Indexer>>(rows.Indexers);

        public Task<Indexer?> GetAsync(long id, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Indexer> CreateAsync(IndexerDraft draft, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Indexer?> UpdateAsync(long id, IndexerDraft draft, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> DeleteAsync(long id, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ProviderTestResult> TestAsync(IndexerDraft draft, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FakeDownloadClientService(Rows rows) : IDownloadClientService
    {
        public Task<IReadOnlyList<DownloadClient>> ListAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DownloadClient>>(rows.Clients);

        public Task<DownloadClient?> GetAsync(long id, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<DownloadClient> CreateAsync(DownloadClientDraft draft, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<DownloadClient?> UpdateAsync(long id, DownloadClientDraft draft, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> DeleteAsync(long id, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ProviderTestResult> TestAsync(DownloadClientDraft draft, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    /// <summary>
    /// Discovery (the album context, track 3), the same album again from another country, the single,
    /// a compilation, and a live album, which ranks last and is never reached.
    /// </summary>
    private sealed class FakeMusicBrainz : IMusicBrainzClient
    {
        private static readonly MbArtistCredit[] DaftPunk = [new() { Name = "Daft Punk" }];

        public Task<MbRelease?> GetReleaseAsync(string releaseId, CancellationToken cancellationToken = default) =>
            Task.FromResult(All().FirstOrDefault(release => release.Id == releaseId));

        public Task<MbRelease?> GetAddedReleaseAsync(string releaseId, CancellationToken cancellationToken = default) =>
            GetReleaseAsync(releaseId, cancellationToken);

        public Task<IReadOnlyList<MbRelease>> GetReleasesForRecordingAsync(
            string recordingId,
            int maxPages = 3,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MbRelease>>(
                recordingId == Recording ? [.. All().Reverse().Select(release => release with { Media = [] })] : []);

        public Task<MbRecordingSearchResult> SearchRecordingsAsync(string luceneQuery, int limit = 25, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<MbRecording?> GetRecordingAsync(string recordingId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<MbRecordingRelations?> GetRecordingRelationsAsync(string recordingId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<MbRecording>> GetRecordingsByIsrcAsync(string isrc, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<MbReleaseGroupSearchResult> SearchReleaseGroupsAsync(string luceneQuery, int limit = 25, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<MbRelease>> GetReleasesForReleaseGroupAsync(string releaseGroupId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        private static IEnumerable<MbRelease> All() =>
        [
            Release(AlbumRelease, "Discovery", "2001-03-12", "Album", [], DaftPunk, 3),
            Release("rel-discovery-jp", "Discovery", "2001-03-07", "Album", [], DaftPunk, 3),
            Release("rel-single", "Digital Love", "2001-06-11", "Single", [], DaftPunk, 1),
            Release("rel-comp", "Musique Club Hits", "2005-01-01", "Album", ["Compilation"], [new() { Name = "Various Artists" }], 9),
            Release("rel-live", "Alive 2007", "2007-11-19", "Album", ["Live"], DaftPunk, 4),
        ];

        private static MbRelease Release(
            string id,
            string title,
            string date,
            string primaryType,
            string[] secondaryTypes,
            MbArtistCredit[] credit,
            int position) => new()
            {
                Id = id,
                Title = title,
                Date = date,
                Status = "Official",
                ArtistCredit = credit,
                ReleaseGroup = new MbReleaseGroup
                {
                    Id = "rg-" + id,
                    Title = title,
                    PrimaryType = primaryType,
                    SecondaryTypes = secondaryTypes,
                    FirstReleaseDate = date,
                },
                Media =
                [
                    new MbMedium
                    {
                        Position = 1,
                        TrackCount = 12,
                        Tracks = [new MbTrack { Id = "t-" + id, Position = position, Title = "Digital Love", Recording = new MbRecording { Id = Recording } }],
                    },
                ],
            };
    }
}
