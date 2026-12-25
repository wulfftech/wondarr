using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Wondarr.Core.Domain;
using Wondarr.Core.DownloadClients;
using Wondarr.Core.Indexers;
using Wondarr.Core.Logging;
using Wondarr.Core.Metadata;
using Wondarr.Core.Metadata.MusicBrainz;
using Wondarr.Core.Organizer;
using Wondarr.Core.Persistence;
using Wondarr.Core.Sources;
using Wondarr.Sources.Tests.Torznab.Indexers;
using Wondarr.Sources.Tests.Torznab.Parsing;
using Wondarr.Sources.Torznab.Clients;
using Wondarr.Sources.Torznab.Indexers;
using Wondarr.Sources.Torznab.Parsing;
using Wondarr.Sources.Torznab.Searching;
using Wondarr.Testing;
using Xunit;

namespace Wondarr.Sources.Tests.Torznab.Searching;

/// <summary>
/// The indexer sources' grab, status and cancel (P7-07) over fake qBittorrent and SABnzbd clients,
/// real files in a temp folder, and a SQLite file for the queue lookups.
/// </summary>
public sealed partial class IndexerSourceGrabTests : IDisposable
{
    private const string Album = "Daft Punk - Discovery (2001) [FLAC]";
    private const long TrackSize = 33_000_000;

    private static readonly string[] Titles =
    [
        "One More Time", "Aerodynamic", "Digital Love", "Harder, Better, Faster, Stronger", "Crescendolls",
    ];

    private readonly string _root = Directory.CreateTempSubdirectory("wondarr-grab-").FullName;
    private readonly FakeTorrents _torrents = new();
    private readonly FakeUsenet _usenet = new();
    private readonly FakeIndexer _indexer = new();
    private readonly IIndexerService _indexerService = Substitute.For<IIndexerService>();
    private readonly ServiceProvider _services;
    private long _seeded = 900;
    private string _indexerType = "torznab";
    private string _indexerSettings = "{}";

    public IndexerSourceGrabTests()
    {
        _torrents.SavePath = SavePath;
        _usenet.CompletedFolder = CompleteDir;
        var services = new ServiceCollection();
        var indexerService = _indexerService;
        indexerService.GetAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(call => new Indexer { Id = call.Arg<long>(), Name = "Indexer", Type = _indexerType, Settings = _indexerSettings, Protocol = DownloadProtocol.Torrent });
        var clientService = Substitute.For<IDownloadClientService>();
        DownloadClient[] clients =
        [
            new() { Id = 1, Name = "qBittorrent", Type = "qbittorrent", Protocol = DownloadProtocol.Torrent },
            new() { Id = 2, Name = "SABnzbd", Type = "sabnzbd", Protocol = DownloadProtocol.Usenet },
        ];
        clientService.ListAsync(Arg.Any<CancellationToken>()).Returns(clients);
        clientService.GetAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(call => clients.FirstOrDefault(row => row.Id == call.Arg<long>()));

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(indexerService);
        services.AddSingleton(clientService);

        // Only a search with no MusicBrainz identity (the NZB tests) gets this far; it asks nothing of it.
        services.AddSingleton(Substitute.For<IMusicBrainzClient>());

        // Foreign keys off: the tests seed queue items without the songs and candidates they belong to.
        services.AddDbContext<WondarrDbContext>(builder => builder
            .UseSqlite($"Data Source={DatabaseFile};Foreign Keys=False")
            .UseSnakeCaseNamingConvention());
        _services = services.BuildServiceProvider();

        using (var scope = _services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<WondarrDbContext>();
            new DatabaseMigrator(database, NullLogger<DatabaseMigrator>.Instance).MigrateAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
    }

    private string DatabaseFile => Path.Combine(_root, "wondarr.db");

    private string SavePath => Path.Combine(_root, "torrents");

    private string StagingRoot => Path.Combine(_root, "staging");

    /// <summary>Where the fake SABnzbd finishes the category's jobs; every job folder the tests use is below it.</summary>
    private string CompleteDir => Path.Combine(_root, "usenet");

    [Fact]
    public async Task A_torrent_grab_downloads_only_the_wanted_file()
    {
        var torrent = AlbumTorrent();
        _indexer.Download = new IndexerDownload(torrent, null);
        var provider = Provider(DownloadProtocol.Torrent);

        var handle = await provider.GrabAsync(TorrentCandidate(fileIndex: 2), "wondarr/one", CancellationToken.None);

        var added = _torrents.Single();
        added.Started.Should().BeTrue();
        added.Files.Where(file => file.Priority > 0).Select(file => file.Path).Should().Equal($"{Album}/03 - Digital Love.flac");
        var grab = ContainerGrab.Deserialize(handle.Value);
        grab.InfoHash.Should().Be(added.Hash);
        grab.FilePath.Should().Be($"{Album}/03 - Digital Love.flac");
        grab.StagingDir.Should().Be(Path.Combine(StagingRoot, "wondarr", "one"));
    }

    [Fact]
    public async Task A_bundled_grab_selects_every_wanted_file_and_a_later_grab_only_switches_its_own_on_without_an_info_hash()
    {
        // Gazelle never gives an info-hash: no release here carries one. A, B and C are songs 3, 5 and 1.
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var provider = Provider(DownloadProtocol.Torrent);
        var first = TorrentCandidate(fileIndex: 2) is var candidate
            ? candidate with { Release = candidate.Release! with { AlsoWanted = [$"{Album}/05 - Crescendolls.flac"] } }
            : null!;

        var handleA = await provider.GrabAsync(first, "wondarr/one", CancellationToken.None);
        await SeedQueueItemAsync(SourceTypes.Torznab, ContainerGrab.Deserialize(handleA.Value));
        var added = _torrents.Single();
        added.Files.Where(file => file.Priority > 0).Select(file => file.Index).Should().Equal(2, 4);

        // B's own grab (nothing else wanted) must leave A and the rest of the bundle alone.
        var handleB = await provider.GrabAsync(TorrentCandidate(fileIndex: 4), "wondarr/two", CancellationToken.None);
        await SeedQueueItemAsync(SourceTypes.Torznab, ContainerGrab.Deserialize(handleB.Value));
        added.Files.Where(file => file.Priority > 0).Select(file => file.Index).Should().Equal(2, 4);

        var handleC = await provider.GrabAsync(TorrentCandidate(fileIndex: 0), "wondarr/three", CancellationToken.None);

        _indexer.Downloads.Should().Be(1, "a partner's handle knows the info-hash, so the .torrent is not downloaded again");
        added.Files.Where(file => file.Priority > 0).Select(file => file.Index).Should().Equal(0, 2, 4);
        _torrents.PriorityCalls.Where(call => call.Priority == 0).Should().ContainSingle("only the first grab, which added the torrent, switched files off");
        ContainerGrab.Deserialize(handleA.Value).AddedByWondarr.Should().BeTrue();
        ContainerGrab.Deserialize(handleB.Value).AddedByWondarr.Should().BeTrue("a partner's grab added it");
        ContainerGrab.Deserialize(handleC.Value).AddedByWondarr.Should().BeTrue();
    }

    [Fact]
    public async Task A_gazelle_torrent_whose_computed_hash_is_already_in_the_client_keeps_its_other_files()
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var provider = Provider(DownloadProtocol.Torrent);
        var first = await provider.GrabAsync(TorrentCandidate(fileIndex: 2), "wondarr/one", CancellationToken.None);
        var added = _torrents.Single();

        // No queue item is written for the first grab, so nothing but the download itself tells the hash.
        var second = await provider.GrabAsync(TorrentCandidate(fileIndex: 4), "wondarr/two", CancellationToken.None);

        _indexer.Downloads.Should().Be(2);
        _torrents.Should().ContainSingle("the torrent is added once");

        // The first grab's file stays selected beside the second's.
        added.Files.Where(file => file.Priority > 0).Select(file => file.Index).Should().Equal(2, 4);
        ContainerGrab.Deserialize(first.Value).AddedByWondarr.Should().BeTrue();
        ContainerGrab.Deserialize(second.Value).AddedByWondarr.Should().BeFalse("nothing says Wondarr added it, so it is treated as not added");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_torrent_already_in_the_client_has_no_file_lowered_and_is_not_marked_as_added(bool releaseCarriesInfoHash)
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var hash = SeedForeignTorrent(started: true);
        var foreign = _torrents.Single();
        foreign.Files[0] = foreign.Files[0] with { Priority = 4 };
        foreign.Files[1] = foreign.Files[1] with { Priority = 0 };
        var provider = Provider(DownloadProtocol.Torrent);
        var candidate = TorrentCandidate(fileIndex: 2);
        candidate = candidate with { Release = candidate.Release! with { InfoHash = releaseCarriesInfoHash ? hash : null } };

        var handle = await provider.GrabAsync(candidate, "wondarr/one", CancellationToken.None);

        _indexer.Downloads.Should().Be(releaseCarriesInfoHash ? 0 : 1);
        foreign.Files.Select(file => file.Priority).Should().Equal(4, 0, 1, 1, 1);
        _torrents.PriorityCalls.Should().NotContain(call => call.Priority == 0);
        foreign.Removed.Should().BeFalse();
        ContainerGrab.Deserialize(handle.Value).AddedByWondarr.Should().BeFalse();
    }

    [Fact]
    public async Task A_wanted_file_the_user_switched_off_is_raised_and_nothing_else_changes()
    {
        SeedForeignTorrent(started: true);
        var foreign = _torrents.Single();
        foreign.Files[2] = foreign.Files[2] with { Priority = 0 };
        foreign.Files[3] = foreign.Files[3] with { Priority = 0 };
        var provider = Provider(DownloadProtocol.Torrent);
        var candidate = TorrentCandidate(fileIndex: 2);
        candidate = candidate with { Release = candidate.Release! with { InfoHash = foreign.Hash } };

        await provider.GrabAsync(candidate, "wondarr/one", CancellationToken.None);

        foreign.Files.Select(file => file.Priority).Should().Equal(1, 1, 1, 0, 1);
    }

    [Fact]
    public async Task A_paused_torrent_the_user_added_is_resumed_for_a_wanted_file_that_needs_data_and_never_removed()
    {
        var hash = SeedForeignTorrent(started: false);
        var foreign = _torrents.Single();
        foreign.Files[2] = foreign.Files[2] with { Progress = 0.3 };
        var log = new CapturingLogger<IndexerSourceProvider>();
        var provider = Provider(DownloadProtocol.Torrent, logger: log);
        var candidate = TorrentCandidate(fileIndex: 2);
        candidate = candidate with { Release = candidate.Release! with { InfoHash = hash } };

        var handle = await provider.GrabAsync(candidate, "wondarr/one", CancellationToken.None);

        foreign.Started.Should().BeTrue("a wanted file needs data, so Wondarr resumed the torrent");
        log.Lines.Should().Contain(line => line.Contains("Resumed the stopped torrent", StringComparison.Ordinal));

        await provider.CancelAsync(handle, CancellationToken.None);

        foreign.Removed.Should().BeFalse();

        // A torrent Wondarr did not add is never changed on a cancel.
        foreign.Files.Select(file => file.Priority).Should().Equal(1, 1, 1, 1, 1);
    }

    [Fact]
    public async Task A_paused_torrent_the_user_added_stays_paused_when_the_wanted_file_is_already_complete()
    {
        var hash = SeedForeignTorrent(started: false);
        var foreign = _torrents.Single();
        foreign.Files[2] = foreign.Files[2] with { Progress = 1 };
        var provider = Provider(DownloadProtocol.Torrent);
        var candidate = TorrentCandidate(fileIndex: 2);
        candidate = candidate with { Release = candidate.Release! with { InfoHash = hash } };

        await provider.GrabAsync(candidate, "wondarr/one", CancellationToken.None);

        foreign.Started.Should().BeFalse();
    }

    [Fact]
    public async Task A_pushed_release_is_grabbed_without_an_indexer_row()
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var provider = Provider(DownloadProtocol.Torrent);
        var pushed = TorrentCandidate(fileIndex: 2) is var candidate
            ? candidate with { Release = candidate.Release! with { IndexerId = PushedReleaseClient.IndexerId, IndexerName = "autobrr" } }
            : null!;

        await provider.GrabAsync(pushed, "wondarr/push", CancellationToken.None);

        _torrents.Single().Started.Should().BeTrue();
        _indexer.Downloads.Should().Be(1);
        await _indexerService.DidNotReceive().GetAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_finished_file_is_hard_linked_into_staging_and_the_torrent_keeps_its_data()
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var provider = Provider(DownloadProtocol.Torrent);
        var handle = await provider.GrabAsync(TorrentCandidate(fileIndex: 2), "wondarr/one", CancellationToken.None);
        var torrent = _torrents.Single();

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);
        status.State.Should().Be(DownloadState.Downloading);

        var source = WriteFile(Path.Combine(SavePath, Album, "03 - Digital Love.flac"), "flac bytes");
        torrent.Files[2] = torrent.Files[2] with { Progress = 1 };

        status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Completed);
        status.CompletedPath.Should().Be(Path.Combine(StagingRoot, "wondarr", "one", "03 - Digital Love.flac"));
        File.ReadAllText(status.CompletedPath!).Should().Be("flac bytes");
        File.Exists(source).Should().BeTrue("torrent data is never moved");
    }

    [Fact]
    public async Task A_magnet_is_matched_and_selected_once_its_metadata_arrives()
    {
        var provider = Provider(DownloadProtocol.Torrent);
        const string magnet = "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&dn=Discovery";
        var candidate = TorrentCandidate(fileIndex: null) with
        {
            Release = TorrentCandidate(fileIndex: null).Release! with { DownloadUrl = magnet, MagnetUrl = magnet, Files = null, FileIndex = null },
        };

        var handle = await provider.GrabAsync(candidate, "wondarr/one", CancellationToken.None);

        _indexer.Downloads.Should().Be(0);
        var torrent = _torrents.Single();
        torrent.Magnet.Should().Be(magnet);
        (await provider.GetStatusAsync(handle, CancellationToken.None)).Message.Should().Be("Fetching the torrent's metadata");

        // qBittorrent's stop condition: stopped, with the metadata and every file still wanted.
        torrent.DeliverMetadata(Album, Titles);

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().NotBe(DownloadState.Failed);
        torrent.Started.Should().BeTrue();
        torrent.Files.Where(file => file.Priority > 0).Select(file => file.Path).Should().Equal($"{Album}/03 - Digital Love.flac");
    }

    [Fact]
    public async Task A_magnet_without_the_song_fails()
    {
        var provider = Provider(DownloadProtocol.Torrent);
        const string magnet = "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567";
        var candidate = TorrentCandidate(fileIndex: null) with
        {
            Release = TorrentCandidate(fileIndex: null).Release! with { DownloadUrl = magnet, MagnetUrl = magnet, Files = null, FileIndex = null },
        };
        var handle = await provider.GrabAsync(candidate, "wondarr/one", CancellationToken.None);
        _torrents.Single().DeliverMetadata("Homework", ["Daftendirekt", "Revolution 909"]);

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Failed);
        status.Message.Should().Be("The song is not in this torrent.");

        // This release is not the song, for good: it is blocklisted for the song, and what Wondarr added
        // of it (the stopped magnet, which has no data) is gone from the client.
        status.BlocklistCandidate.Should().BeTrue();
        _torrents.Removals.Should().ContainSingle().Which.Should().Be(("0123456789abcdef0123456789abcdef01234567", true));
    }

    [Fact]
    public async Task A_torrent_whose_file_list_is_empty_is_failed_plainly_and_nothing_is_removed()
    {
        var provider = Provider(DownloadProtocol.Torrent);
        var handle = await provider.GrabAsync(UnlistedCandidate(DownloadProtocol.Torrent, SceneRelease, MagnetOf), "wondarr/one", CancellationToken.None);
        var torrent = _torrents.Single();

        // Metadata with no files in it: the client has told us nothing about the release.
        torrent.HasMetadata = true;
        torrent.Status = TorrentStatus.Stopped;

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Failed);
        status.BlocklistCandidate.Should().BeFalse("nothing was compared");
        _torrents.Removals.Should().BeEmpty();
        torrent.Removed.Should().BeFalse();
    }

    [Fact]
    public async Task A_torrent_grab_with_no_song_to_look_for_is_failed_plainly_and_nothing_is_removed()
    {
        var provider = Provider(DownloadProtocol.Torrent);
        var unlisted = UnlistedCandidate(DownloadProtocol.Torrent, SceneRelease, MagnetOf);
        var handle = await provider.GrabAsync(unlisted with { Release = unlisted.Release! with { Song = null } }, "wondarr/one", CancellationToken.None);
        var torrent = _torrents.Single();
        torrent.DeliverMetadata(Album, Titles);

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Failed);
        status.BlocklistCandidate.Should().BeFalse("with no song, nothing was compared");
        _torrents.Removals.Should().BeEmpty();
    }

    private const string MagnetOf = "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&dn=Discovery";

    [Fact]
    public async Task A_torrent_the_user_added_that_lacks_the_song_is_blocklisted_but_left_as_it_is()
    {
        var hash = SeedForeignTorrent(started: true);
        var provider = Provider(DownloadProtocol.Torrent);
        var unlisted = TorrentCandidate(fileIndex: null);
        var candidate = unlisted with
        {
            Release = unlisted.Release! with
            {
                Files = null,
                FileIndex = null,
                InfoHash = hash,
                Song = new ContainerMatchRequest("Not On This Album", VersionFlags.None, null, null, 1),
            },
        };
        var handle = await provider.GrabAsync(candidate, "wondarr/one", CancellationToken.None);

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Failed);
        status.BlocklistCandidate.Should().BeTrue();
        _torrents.Removals.Should().BeEmpty("the torrent is the user's");
        _torrents.Single().Removed.Should().BeFalse();
    }

    [Fact]
    public async Task A_magnet_is_matched_to_scene_named_files_once_its_metadata_arrives()
    {
        var provider = Provider(DownloadProtocol.Torrent);
        const string magnet = "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&dn=Discovery";
        var handle = await provider.GrabAsync(UnlistedCandidate(DownloadProtocol.Torrent, SceneRelease, magnet), "wondarr/one", CancellationToken.None);
        var torrent = _torrents.Single();

        // qBittorrent's stop condition: stopped, with the metadata and every file still wanted.
        string[] names = ["00-daft_punk-discovery-2001-grp.nfo", "02-daft_punk-aerodynamic-grp.flac", "03-daft_punk-digital_love-grp.flac"];
        torrent.Files.AddRange(names.Select((name, index) => new TorrentFileInfo(index, $"{SceneRelease}/{name}", TrackSize, 0, 1)));
        torrent.HasMetadata = true;
        torrent.Status = TorrentStatus.Stopped;

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().NotBe(DownloadState.Failed);
        torrent.Files.Where(file => file.Priority > 0).Select(file => file.Path).Should().Equal($"{SceneRelease}/03-daft_punk-digital_love-grp.flac");
    }

    [Fact]
    public async Task Cancel_switches_the_file_off_and_removes_an_untouched_unshared_torrent()
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var provider = Provider(DownloadProtocol.Torrent);
        var handle = await provider.GrabAsync(TorrentCandidate(fileIndex: 2), "wondarr/one", CancellationToken.None);
        var torrent = _torrents.Single();

        await provider.CancelAsync(handle, CancellationToken.None);

        torrent.Files[2].Priority.Should().Be(0);
        torrent.Removed.Should().BeTrue();
        torrent.RemovedWithFiles.Should().BeTrue();
    }

    [Fact]
    public async Task Cancel_keeps_a_torrent_another_queue_item_uses_or_one_that_has_data()
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var provider = Provider(DownloadProtocol.Torrent);
        var handle = await provider.GrabAsync(TorrentCandidate(fileIndex: 2), "wondarr/one", CancellationToken.None);
        var torrent = _torrents.Single();
        var other = ContainerGrab.Deserialize(handle.Value) with { FilePath = $"{Album}/01 - One More Time.flac", StagingDir = "elsewhere" };
        await SeedQueueItemAsync(SourceTypes.Torznab, other);

        await provider.CancelAsync(handle, CancellationToken.None);

        torrent.Removed.Should().BeFalse("another queue item still uses the torrent");
        torrent.Files[2].Priority.Should().Be(0);
    }

    [Fact]
    public async Task Cancel_keeps_a_torrent_that_has_downloaded_something()
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var provider = Provider(DownloadProtocol.Torrent);
        var handle = await provider.GrabAsync(TorrentCandidate(fileIndex: 2), "wondarr/one", CancellationToken.None);
        var torrent = _torrents.Single();
        torrent.Files[2] = torrent.Files[2] with { Progress = 0.4 };

        await provider.CancelAsync(handle, CancellationToken.None);

        torrent.Removed.Should().BeFalse();
    }

    [Theory]
    [InlineData(TorrentStatus.Checking)]
    [InlineData(TorrentStatus.Moving)]
    [InlineData(TorrentStatus.Error)]
    [InlineData(TorrentStatus.Completed)]
    [InlineData(TorrentStatus.Unknown)]
    public async Task Cancel_keeps_a_torrent_in_any_state_that_is_not_on_the_removable_list(TorrentStatus status)
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var provider = Provider(DownloadProtocol.Torrent);
        var handle = await provider.GrabAsync(TorrentCandidate(fileIndex: 2), "wondarr/one", CancellationToken.None);
        var torrent = _torrents.Single();
        torrent.Status = status;

        await provider.CancelAsync(handle, CancellationToken.None);

        torrent.Removed.Should().BeFalse("what the client reports in this state cannot be trusted");
        torrent.Files[2].Priority.Should().Be(0, "only this song's file is switched off");
        torrent.Files.Count(file => file.Priority > 0).Should().Be(0);
    }

    [Theory]
    [InlineData(TorrentStatus.Stopped)]
    [InlineData(TorrentStatus.Queued)]
    [InlineData(TorrentStatus.Downloading)]
    [InlineData(TorrentStatus.Stalled)]
    public async Task Cancel_removes_an_untouched_torrent_in_each_removable_state(TorrentStatus status)
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var provider = Provider(DownloadProtocol.Torrent);
        var handle = await provider.GrabAsync(TorrentCandidate(fileIndex: 2), "wondarr/one", CancellationToken.None);
        _torrents.Single().Status = status;

        await provider.CancelAsync(handle, CancellationToken.None);

        _torrents.Removals.Should().ContainSingle();
    }

    [Fact]
    public async Task Cancel_removes_a_magnet_still_fetching_its_metadata_without_deleting_files()
    {
        var provider = Provider(DownloadProtocol.Torrent);
        const string magnet = "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&dn=Discovery";
        var candidate = TorrentCandidate(fileIndex: null);
        candidate = candidate with { Release = candidate.Release! with { DownloadUrl = magnet, MagnetUrl = magnet, Files = null, FileIndex = null } };
        var handle = await provider.GrabAsync(candidate, "wondarr/one", CancellationToken.None);

        await provider.CancelAsync(handle, CancellationToken.None);

        _torrents.Removals.Should().ContainSingle().Which.DeleteFiles.Should().BeFalse();
    }

    [Fact]
    public async Task Cancel_only_switches_its_own_file_off_when_the_torrent_is_shared()
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var provider = Provider(DownloadProtocol.Torrent);
        var first = TorrentCandidate(fileIndex: 2) is var candidate
            ? candidate with { Release = candidate.Release! with { AlsoWanted = [$"{Album}/05 - Crescendolls.flac"] } }
            : null!;
        var handle = await provider.GrabAsync(first, "wondarr/one", CancellationToken.None);
        var torrent = _torrents.Single();
        var partner = ContainerGrab.Deserialize(handle.Value) with { FilePath = $"{Album}/05 - Crescendolls.flac", StagingDir = "elsewhere" };
        await SeedQueueItemAsync(SourceTypes.Torznab, partner);

        await provider.CancelAsync(handle, CancellationToken.None);

        torrent.Removed.Should().BeFalse();
        torrent.Files.Where(file => file.Priority > 0).Select(file => file.Index).Should().Equal(4);
    }

    [Fact]
    public async Task Cancel_does_nothing_for_a_handle_saved_before_ownership_was_recorded()
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var provider = Provider(DownloadProtocol.Torrent);
        var handle = await provider.GrabAsync(TorrentCandidate(fileIndex: 2), "wondarr/one", CancellationToken.None);
        var torrent = _torrents.Single();
        var legacy = new GrabHandle(handle.SourceType, handle.Value.Replace(",\"addedByWondarr\":true", string.Empty, StringComparison.Ordinal));
        ContainerGrab.Deserialize(legacy.Value).AddedByWondarr.Should().BeFalse("a handle without the field reads as not added");

        await provider.CancelAsync(legacy, CancellationToken.None);

        torrent.Removed.Should().BeFalse();
        torrent.Files[2].Priority.Should().Be(1);
    }

    [Fact]
    public async Task A_selection_that_fails_on_a_torrent_just_added_removes_it()
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var provider = Provider(DownloadProtocol.Torrent);
        var candidate = TorrentCandidate(fileIndex: 2);
        candidate = candidate with { Release = candidate.Release! with { Files = [new ContainerFile(0, "Elsewhere/01 - Nope.flac", TrackSize)], FileIndex = 0 } };

        var act = () => provider.GrabAsync(candidate, "wondarr/one", CancellationToken.None);

        await act.Should().ThrowAsync<DownloadClientException>();
        _torrents.Should().BeEmpty("the torrent has no data yet");
        _torrents.Removals.Should().ContainSingle().Which.DeleteFiles.Should().BeFalse();
    }

    [Fact]
    public async Task A_selection_that_fails_on_a_torrent_the_user_added_leaves_it_as_it_was()
    {
        var hash = SeedForeignTorrent(started: true);
        var foreign = _torrents.Single();
        var provider = Provider(DownloadProtocol.Torrent);
        var candidate = TorrentCandidate(fileIndex: 2);
        candidate = candidate with { Release = candidate.Release! with { InfoHash = hash, Files = [new ContainerFile(0, "Elsewhere/01 - Nope.flac", TrackSize)], FileIndex = 0 } };

        var act = () => provider.GrabAsync(candidate, "wondarr/one", CancellationToken.None);

        await act.Should().ThrowAsync<DownloadClientException>();
        _torrents.Should().ContainSingle();
        foreign.Removed.Should().BeFalse();
        foreign.Files.Select(file => file.Priority).Should().Equal(1, 1, 1, 1, 1);
    }

    [Fact]
    public async Task A_finished_file_is_staged_from_the_incomplete_folder_while_the_torrent_is_still_downloading()
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var provider = Provider(DownloadProtocol.Torrent);
        var handle = await provider.GrabAsync(TorrentCandidate(fileIndex: 2), "wondarr/one", CancellationToken.None);
        var torrent = _torrents.Single();
        _torrents.DownloadPath = Path.Combine(_root, "incomplete");
        var source = WriteFile(Path.Combine(_torrents.DownloadPath, Album, "03 - Digital Love.flac"), "flac bytes");
        torrent.Files[2] = torrent.Files[2] with { Progress = 1 };
        torrent.Status = TorrentStatus.Downloading;

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Completed);
        File.ReadAllText(status.CompletedPath!).Should().Be("flac bytes");
        File.Exists(source).Should().BeTrue("torrent data is never moved");
    }

    [Fact]
    public async Task The_incomplete_folder_is_found_from_the_content_path_when_the_client_reports_no_download_path()
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var provider = Provider(DownloadProtocol.Torrent);
        var handle = await provider.GrabAsync(TorrentCandidate(fileIndex: 2), "wondarr/one", CancellationToken.None);
        var torrent = _torrents.Single();
        var incomplete = Path.Combine(_root, "incomplete");
        _torrents.ContentPath = Path.Combine(incomplete, Album);
        WriteFile(Path.Combine(incomplete, Album, "03 - Digital Love.flac"), "flac bytes");
        torrent.Files[2] = torrent.Files[2] with { Progress = 1 };
        torrent.Status = TorrentStatus.Downloading;

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Completed);
    }

    [Theory]
    [InlineData(TorrentStatus.Downloading)]
    [InlineData(TorrentStatus.Moving)]
    public async Task A_complete_file_that_is_not_found_is_a_wait_while_the_torrent_is_incomplete_or_moving(TorrentStatus status)
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var provider = Provider(DownloadProtocol.Torrent);
        var handle = await provider.GrabAsync(TorrentCandidate(fileIndex: 2), "wondarr/one", CancellationToken.None);
        var torrent = _torrents.Single();
        torrent.Files[2] = torrent.Files[2] with { Progress = 1 };
        torrent.Status = status;

        var result = await provider.GetStatusAsync(handle, CancellationToken.None);

        result.State.Should().Be(DownloadState.RemotelyQueued);
    }

    [Fact]
    public async Task A_file_is_never_linked_or_copied_while_the_client_is_moving_it()
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var provider = Provider(DownloadProtocol.Torrent);
        var handle = await provider.GrabAsync(TorrentCandidate(fileIndex: 2), "wondarr/one", CancellationToken.None);
        var torrent = _torrents.Single();
        WriteFile(Path.Combine(SavePath, Album, "03 - Digital Love.flac"), "half moved");
        torrent.Files[2] = torrent.Files[2] with { Progress = 1 };
        torrent.Status = TorrentStatus.Moving;

        var result = await provider.GetStatusAsync(handle, CancellationToken.None);

        result.State.Should().Be(DownloadState.RemotelyQueued);
        Directory.Exists(Path.Combine(StagingRoot, "wondarr", "one")).Should().BeFalse("nothing was staged");
    }

    [Fact]
    public async Task A_complete_file_still_missing_after_the_torrent_completed_fails()
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var provider = Provider(DownloadProtocol.Torrent);
        var handle = await provider.GrabAsync(TorrentCandidate(fileIndex: 2), "wondarr/one", CancellationToken.None);
        var torrent = _torrents.Single();
        torrent.Files[2] = torrent.Files[2] with { Progress = 1 };
        torrent.Status = TorrentStatus.Completed;

        var result = await provider.GetStatusAsync(handle, CancellationToken.None);

        result.State.Should().Be(DownloadState.Failed);
        result.Message.Should().Contain("is not there");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_gazelle_grab_spends_a_freeleech_token_only_when_the_row_says_so(bool useTokens)
    {
        _indexerType = "gazelle";
        _indexerSettings = $$"""{"url":"https://redacted.example","apiKey":"gazelle-secret-key","useFreeleechTokens":{{(useTokens ? "true" : "false")}}}""";
        var handler = new RecordingHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(AlbumTorrent()) });
        var gazelle = new GazelleClient(new StaticHttpClientFactory(handler), new SecretRegistry(), TimeProvider.System, NullLogger<GazelleClient>.Instance);
        var provider = Provider(DownloadProtocol.Torrent, client: gazelle);
        var candidate = TorrentCandidate(fileIndex: 2);
        candidate = candidate with { Release = candidate.Release! with { DownloadUrl = "https://redacted.example/ajax.php?action=download&id=701" + GazelleClient.TokenMark } };

        await provider.GrabAsync(candidate, "wondarr/one", CancellationToken.None);

        var url = handler.Requests.Should().ContainSingle().Subject.ToString();
        url.Should().NotContain("#");
        (url.Contains("usetoken=1", StringComparison.Ordinal)).Should().Be(useTokens);
    }

    [Fact]
    public async Task A_gazelle_grab_of_a_release_no_token_can_be_spent_on_never_sends_one()
    {
        _indexerType = "gazelle";
        _indexerSettings = """{"url":"https://redacted.example","apiKey":"gazelle-secret-key","useFreeleechTokens":true}""";
        var handler = new RecordingHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(AlbumTorrent()) });
        var gazelle = new GazelleClient(new StaticHttpClientFactory(handler), new SecretRegistry(), TimeProvider.System, NullLogger<GazelleClient>.Instance);
        var provider = Provider(DownloadProtocol.Torrent, client: gazelle);
        var candidate = TorrentCandidate(fileIndex: 2);
        candidate = candidate with { Release = candidate.Release! with { DownloadUrl = "https://redacted.example/ajax.php?action=download&id=702" } };

        await provider.GrabAsync(candidate, "wondarr/one", CancellationToken.None);

        handler.Requests.Should().ContainSingle().Which.ToString().Should().NotContain("usetoken");
    }

    [Fact]
    public async Task A_usenet_grab_trims_a_clean_post_to_the_wanted_files_and_resumes_it()
    {
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var candidate = UsenetCandidate("03 - Digital Love.flac") with
        {
            Release = UsenetCandidate("03 - Digital Love.flac").Release! with { AlsoWanted = ["05 - Crescendolls.flac"] },
        };

        var handle = await provider.GrabAsync(candidate, "wondarr/one", CancellationToken.None);

        var job = _usenet.Single();
        job.Paused.Should().BeFalse("it was added paused, trimmed, then resumed");
        job.AddedPaused.Should().BeTrue();
        job.Files.Select(file => file.FileName).Should().Equal("03 - Digital Love.flac", "05 - Crescendolls.flac");
        ContainerGrab.Deserialize(handle.Value).JobId.Should().Be(job.Id);
    }

    /// <summary>The ways a trim ends up deleting nothing it should have deleted.</summary>
    public enum NoOpTrim
    {
        /// <summary>SABnzbd cannot list the job's files.</summary>
        ListingFails,

        /// <summary>SABnzbd lists no files, not even after the retries.</summary>
        EmptyListing,

        /// <summary>SABnzbd lists files, none of them the wanted ones.</summary>
        NamesDoNotMatch,

        /// <summary>SABnzbd lists a post that holds an archive: not a clean post.</summary>
        ListIsNotClean,
    }

    private static byte[] NzbFor(NoOpTrim path) => path switch
    {
        NoOpTrim.NamesDoNotMatch => Nzb(("99 - Something Else.flac", TrackSize), ("Discovery.par2", 40_000L)),
        NoOpTrim.ListIsNotClean => Nzb(("03 - Digital Love.flac", TrackSize), ("Discovery.part01.rar", 900_000_000L)),
        _ => AlbumNzb(),
    };

    [Theory]
    [InlineData(NoOpTrim.ListingFails)]
    [InlineData(NoOpTrim.EmptyListing)]
    [InlineData(NoOpTrim.NamesDoNotMatch)]
    [InlineData(NoOpTrim.ListIsNotClean)]
    public async Task A_post_that_could_not_be_trimmed_and_is_over_the_limit_is_removed_and_fails_the_grab(NoOpTrim path)
    {
        _indexer.Download = new IndexerDownload(NzbFor(path), null);
        _usenet.FailGetFiles = path == NoOpTrim.ListingFails;
        _usenet.HideFiles = path == NoOpTrim.EmptyListing;
        var provider = Provider(DownloadProtocol.Usenet);
        var named = UsenetCandidate("03 - Digital Love.flac");
        var candidate = named with { Release = named.Release! with { Size = 2_000L * 1024 * 1024 } };

        var grab = () => provider.GrabAsync(candidate, "wondarr/one", CancellationToken.None);

        await grab.Should().ThrowAsync<DownloadClientException>()
            .WithMessage("The post could not be trimmed and is larger than the 1500 MB limit.");

        var job = _usenet.Single();
        job.Removed.Should().BeTrue("the paused job would sit in SABnzbd for ever");
        job.RemovedWithFiles.Should().BeTrue();
        job.Paused.Should().BeTrue("it was never resumed, so nothing was downloaded");
    }

    [Theory]
    [InlineData(NoOpTrim.ListingFails)]
    [InlineData(NoOpTrim.EmptyListing)]
    [InlineData(NoOpTrim.NamesDoNotMatch)]
    [InlineData(NoOpTrim.ListIsNotClean)]
    public async Task A_post_that_could_not_be_trimmed_but_is_under_the_limit_downloads_whole(NoOpTrim path)
    {
        _indexer.Download = new IndexerDownload(NzbFor(path), null);
        _usenet.FailGetFiles = path == NoOpTrim.ListingFails;
        _usenet.HideFiles = path == NoOpTrim.EmptyListing;
        var provider = Provider(DownloadProtocol.Usenet);
        var named = UsenetCandidate("03 - Digital Love.flac");
        var candidate = named with { Release = named.Release! with { Size = 200L * 1024 * 1024 } };

        var handle = await provider.GrabAsync(candidate, "wondarr/one", CancellationToken.None);

        var job = _usenet.Single();
        job.Removed.Should().BeFalse();
        job.Paused.Should().BeFalse("it downloads whole, as it always did");
        ContainerGrab.Deserialize(handle.Value).JobId.Should().Be(job.Id);
    }

    [Fact]
    public async Task A_clean_post_that_was_trimmed_is_not_held_to_the_limit()
    {
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var named = UsenetCandidate("03 - Digital Love.flac");
        var candidate = named with { Release = named.Release! with { Size = 2_000L * 1024 * 1024 } };

        await provider.GrabAsync(candidate, "wondarr/one", CancellationToken.None);

        var job = _usenet.Single();
        job.Paused.Should().BeFalse();
        job.Files.Select(file => file.FileName).Should().Equal("03 - Digital Love.flac");
    }

    [Fact]
    public async Task A_post_with_no_named_file_is_not_failed_by_the_trim_check_whatever_its_size()
    {
        // An obfuscated or RAR'd post was never going to be trimmed; the search held its size to the limit.
        _indexer.Download = new IndexerDownload(Nzb(("a1b2c3d4e5f6a7b8c9d0e1f2.rar", 900_000_000L)), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var unnamed = UsenetCandidate(null);
        var candidate = unnamed with { Release = unnamed.Release! with { Size = 2_000L * 1024 * 1024 } };

        await provider.GrabAsync(candidate, "wondarr/one", CancellationToken.None);

        _usenet.Single().Paused.Should().BeFalse();
    }

    [Fact]
    public async Task A_usenet_grab_of_a_post_the_search_read_takes_the_nzb_from_the_cache_without_a_second_download()
    {
        var candidate = UsenetCandidate("03 - Digital Love.flac");
        var cache = new NzbCache(TimeProvider.System);
        cache.Put(NzbCache.KeyOf(candidate.Release!.IndexerId, candidate.Release.DownloadUrl, candidate.Release.ReleaseId), AlbumNzb());
        var provider = Provider(DownloadProtocol.Usenet, nzbCache: cache);

        var handle = await provider.GrabAsync(candidate, "wondarr/one", CancellationToken.None);

        _indexer.Downloads.Should().Be(0, "the indexer counts every NZB download against its daily quota");
        var job = _usenet.Single();
        job.AddedPaused.Should().BeTrue();
        job.Files.Select(file => file.FileName).Should().Equal("03 - Digital Love.flac");
        ContainerGrab.Deserialize(handle.Value).JobId.Should().Be(job.Id);
    }

    [Fact]
    public async Task A_usenet_grab_downloads_the_nzb_when_the_cache_does_not_have_that_release()
    {
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        var candidate = UsenetCandidate("03 - Digital Love.flac");
        var cache = new NzbCache(TimeProvider.System);
        cache.Put(NzbCache.KeyOf(candidate.Release!.IndexerId, "https://usenet.example/get/2", candidate.Release.ReleaseId), Nzb(("other.flac", 1)));
        cache.Put(NzbCache.KeyOf(candidate.Release.IndexerId + 1, candidate.Release.DownloadUrl, candidate.Release.ReleaseId), Nzb(("other.flac", 1)));
        var provider = Provider(DownloadProtocol.Usenet, nzbCache: cache);

        await provider.GrabAsync(candidate, "wondarr/one", CancellationToken.None);

        _indexer.Downloads.Should().Be(1);
        _usenet.Single().Files.Select(file => file.FileName).Should().Equal("03 - Digital Love.flac");
    }

    [Theory]
    [InlineData("You already reached your daily restriction of 10 downloads.", "Indexer: You already reached your daily restriction of 10 downloads.")]
    [InlineData("<?xml version=\"1.0\"?><error code=\"500\" description=\"Daily download limit reached\"/>", "Indexer: Daily download limit reached")]
    [InlineData("<?xml version=\"1.0\"?><error code=\"102\" description=\"Insufficient privileges\"/>", "Indexer: Insufficient privileges")]
    [InlineData("<?xml version=\"1.0\"?><error code=\"300\" description=\"No such item\"/>", "Indexer: No such item")]
    [InlineData("<?xml version=\"1.0\"?><error code=\"201\" description=\"Incorrect parameter\"/>", "Indexer: Incorrect parameter")]
    [InlineData("<html><body>Maintenance</body></html>", "Indexer: The indexer answered with a web page, not an NZB.")]
    public async Task A_usenet_grab_the_indexer_answers_with_something_that_is_not_an_nzb_fails_with_its_words_and_adds_nothing_to_the_client(string body, string message)
    {
        _indexer.Download = new IndexerDownload(Encoding.UTF8.GetBytes(body), null);
        var cache = new NzbCache(TimeProvider.System);
        var provider = Provider(DownloadProtocol.Usenet, nzbCache: cache);

        var act = () => provider.GrabAsync(UsenetCandidate("03 - Digital Love.flac"), "wondarr/one", CancellationToken.None);

        (await act.Should().ThrowAsync<DownloadClientException>()).Which.Message.Should().Be(message, "any error answer fails the grab, whatever its code");
        _usenet.Count.Should().Be(0, "nothing that is not an NZB reaches SABnzbd");
        cache.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_usenet_grab_that_had_to_download_keeps_the_nzb_for_the_next_grab_of_the_same_post()
    {
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        var cache = new NzbCache(TimeProvider.System);
        var provider = Provider(DownloadProtocol.Usenet, nzbCache: cache);
        var candidate = UsenetCandidate("03 - Digital Love.flac");

        await provider.GrabAsync(candidate, "wondarr/one", CancellationToken.None);

        _indexer.Downloads.Should().Be(1);
        cache.TryGet(NzbCache.KeyOf(candidate.Release!.IndexerId, candidate.Release.DownloadUrl, candidate.Release.ReleaseId), out _)
            .Should().BeTrue("the client took it, so it is kept");

        await provider.GrabAsync(UsenetCandidate("05 - Crescendolls.flac"), "wondarr/two", CancellationToken.None);

        _indexer.Downloads.Should().Be(1, "the second song of the post took the NZB from the cache");
        _usenet.Count.Should().Be(2);
    }

    [Fact]
    public async Task A_usenet_grab_the_client_refuses_keeps_nothing_in_the_cache()
    {
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        _usenet.FailAdd = true;
        var cache = new NzbCache(TimeProvider.System);
        var provider = Provider(DownloadProtocol.Usenet, nzbCache: cache);

        var act = () => provider.GrabAsync(UsenetCandidate("03 - Digital Love.flac"), "wondarr/one", CancellationToken.None);

        await act.Should().ThrowAsync<DownloadClientException>();
        cache.Count.Should().Be(0);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A_usenet_grab_the_indexer_answers_with_a_429_or_a_403_fails_with_the_indexer_s_name(HttpStatusCode status)
    {
        _indexer.Failure = new IndexerException($"The indexer answered {(int)status}.", status);
        var provider = Provider(DownloadProtocol.Usenet, nzbCache: new NzbCache(TimeProvider.System));

        var act = () => provider.GrabAsync(UsenetCandidate("03 - Digital Love.flac"), "wondarr/one", CancellationToken.None);

        (await act.Should().ThrowAsync<DownloadClientException>()).Which.Message.Should().Be($"Indexer: The indexer answered {(int)status}.");
        _usenet.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_failed_download_that_is_not_a_quota_answer_keeps_failing_the_way_it_did()
    {
        _indexer.Failure = new IndexerException("The indexer answered 503.", HttpStatusCode.ServiceUnavailable);
        var provider = Provider(DownloadProtocol.Usenet, nzbCache: new NzbCache(TimeProvider.System));

        var act = () => provider.GrabAsync(UsenetCandidate("03 - Digital Love.flac"), "wondarr/one", CancellationToken.None);

        await act.Should().ThrowAsync<IndexerException>().WithMessage("The indexer answered 503.");
        _usenet.Count.Should().Be(0);
    }

    [Fact]
    public async Task The_indexer_s_words_in_a_failed_grab_are_cleaned_of_the_api_key_the_registry_knows()
    {
        const string key = "S3cretIndexerKey";
        var secrets = new SecretRegistry();
        secrets.Register(key);
        _indexer.Download = new IndexerDownload(Encoding.UTF8.GetBytes($"Invalid key {key} for this account"), null);
        var provider = Provider(DownloadProtocol.Usenet, nzbCache: new NzbCache(TimeProvider.System), secrets: secrets);

        var act = () => provider.GrabAsync(UsenetCandidate("03 - Digital Love.flac"), "wondarr/one", CancellationToken.None);

        (await act.Should().ThrowAsync<DownloadClientException>()).Which.Message.Should().Be("Indexer: Invalid key (removed) for this account");
    }

    [Fact]
    public async Task A_finished_post_s_file_is_moved_into_staging_and_the_job_deleted_after_the_last_item()
    {
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        var provider = Provider(DownloadProtocol.Usenet);
        // The search service writes each grab's queue item (with its handle) before the next grab; the
        // first grab asks for the second song's file as well, so the job keeps it.
        var bundled = UsenetCandidate("03 - Digital Love.flac") is var candidate
            ? candidate with { Release = candidate.Release! with { AlsoWanted = ["05 - Crescendolls.flac"] } }
            : null!;
        var first = await provider.GrabAsync(bundled, "wondarr/one", CancellationToken.None);
        await SeedQueueItemAsync(SourceTypes.Newznab, ContainerGrab.Deserialize(first.Value));
        var second = await provider.GrabAsync(UsenetCandidate("05 - Crescendolls.flac"), "wondarr/two", CancellationToken.None);
        await SeedQueueItemAsync(SourceTypes.Newznab, ContainerGrab.Deserialize(second.Value));

        _usenet.Count.Should().Be(1, "the second grab found the job the first one added");
        var job = _usenet.Single();
        var folder = Path.Combine(_root, "usenet", Album);
        WriteFile(Path.Combine(folder, "03 - Digital Love.flac"), "three");
        WriteFile(Path.Combine(folder, "05 - Crescendolls.flac"), "five");
        job.Complete(folder);

        var one = await provider.GetStatusAsync(first, CancellationToken.None);

        one.State.Should().Be(DownloadState.Completed);
        File.ReadAllText(one.CompletedPath!).Should().Be("three");
        job.Removed.Should().BeFalse("the second song still needs the job");

        await MarkDoneAsync(ContainerGrab.Deserialize(first.Value));
        var two = await provider.GetStatusAsync(second, CancellationToken.None);

        two.State.Should().Be(DownloadState.Completed);
        File.ReadAllText(two.CompletedPath!).Should().Be("five");
        job.Removed.Should().BeTrue();
        job.RemovedWithFiles.Should().BeTrue();
    }

    [Fact]
    public async Task The_leftover_of_a_stopped_move_in_staging_is_not_a_finished_file()
    {
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var handle = await provider.GrabAsync(UsenetCandidate("03 - Digital Love.flac"), "wondarr/one", CancellationToken.None);
        var folder = Path.Combine(_root, "usenet", Album);
        WriteFile(Path.Combine(folder, "03 - Digital Love.flac"), "three");
        _usenet.Single().Complete(folder);

        // The process was killed while the file was copied in from another mount.
        var staging = ContainerGrab.Deserialize(handle.Value)!.StagingDir;
        WriteFile(Path.Combine(staging, "03 - Digital Love.flac.0123.partial"), "th");

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Completed);
        File.ReadAllText(status.CompletedPath!).Should().Be("three");
    }

    [Fact]
    public async Task A_finished_post_s_folder_with_its_nfo_and_cover_is_deleted_after_the_client_has_removed_the_job()
    {
        var logger = new LevelLogger();
        var (provider, handle, job, folder) = await FinishedPostAsync(logger);

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Completed);
        File.ReadAllText(status.CompletedPath!).Should().Be("three");
        job.Removed.Should().BeTrue();
        job.FolderThereWhenRemoved.Should().BeTrue("the client removes its job first; the folder goes after it, so the client cannot race the delete");
        Directory.Exists(folder).Should().BeFalse("SABnzbd leaves a completed job's folder, with its .nfo and .jpg, behind");
        Directory.Exists(CompleteDir).Should().BeTrue("only the job's folder goes, never the folder it was in");
        logger.Lines.Should().Contain(line => line.Level == LogLevel.Information && line.Message.Contains(folder, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_whole_post_loses_its_other_tracks_with_its_folder()
    {
        _indexer.Download = new IndexerDownload(Nzb(("Daft.Punk-Discovery-CD-FLAC-2001-GRP.part01.rar", 900_000_000)), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var handle = await provider.GrabAsync(UnlistedCandidate(DownloadProtocol.Usenet, SceneRelease, magnet: null), "wondarr/one", CancellationToken.None);
        var job = _usenet.Single();
        var folder = Path.Combine(CompleteDir, "scene");
        WriteFile(Path.Combine(folder, "00-daft_punk-discovery-2001-grp.nfo"), "nfo");
        WriteFile(Path.Combine(folder, "02-daft_punk-aerodynamic-grp.flac"), new string('a', 100));
        WriteFile(Path.Combine(folder, "03-daft_punk-digital_love-grp.flac"), new string('d', 100));
        job.Complete(folder);

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Completed);
        File.Exists(status.CompletedPath).Should().BeTrue("the wanted track is in staging");
        Directory.Exists(folder).Should().BeFalse("the album's other track and the .nfo went with the folder");
    }

    [Fact]
    public async Task A_bundled_job_keeps_its_folder_until_the_last_item_has_its_file_and_the_last_one_deletes_it()
    {
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var bundled = UsenetCandidate("03 - Digital Love.flac") is var candidate
            ? candidate with { Release = candidate.Release! with { AlsoWanted = ["05 - Crescendolls.flac"] } }
            : null!;
        var first = await provider.GrabAsync(bundled, "wondarr/one", CancellationToken.None);
        await SeedQueueItemAsync(SourceTypes.Newznab, ContainerGrab.Deserialize(first.Value));
        var second = await provider.GrabAsync(UsenetCandidate("05 - Crescendolls.flac"), "wondarr/two", CancellationToken.None);
        await SeedQueueItemAsync(SourceTypes.Newznab, ContainerGrab.Deserialize(second.Value));

        var job = _usenet.Single();
        var folder = Path.Combine(CompleteDir, Album);
        WriteFile(Path.Combine(folder, "03 - Digital Love.flac"), "three");
        WriteFile(Path.Combine(folder, "05 - Crescendolls.flac"), "five");
        WriteFile(Path.Combine(folder, "Discovery.nfo"), "nfo");
        job.Complete(folder);

        (await provider.GetStatusAsync(first, CancellationToken.None)).State.Should().Be(DownloadState.Completed);

        job.Removed.Should().BeFalse("the second song still needs the job");
        File.Exists(Path.Combine(folder, "05 - Crescendolls.flac")).Should().BeTrue("the second song's file is still in the folder");
        File.Exists(Path.Combine(folder, "Discovery.nfo")).Should().BeTrue();

        await MarkDoneAsync(ContainerGrab.Deserialize(first.Value));
        var two = await provider.GetStatusAsync(second, CancellationToken.None);

        two.State.Should().Be(DownloadState.Completed);
        File.ReadAllText(two.CompletedPath!).Should().Be("five");
        job.Removed.Should().BeTrue();
        Directory.Exists(folder).Should().BeFalse("the last item cleans up");
    }

    [Fact]
    public async Task A_job_wondarr_did_not_add_keeps_its_folder()
    {
        var (provider, handle, job, folder) = await FinishedPostAsync();
        var foreign = new GrabHandle(handle.SourceType, (ContainerGrab.Deserialize(handle.Value) with { AddedByWondarr = false }).Serialize());

        var status = await provider.GetStatusAsync(foreign, CancellationToken.None);

        status.State.Should().Be(DownloadState.Completed);
        job.Removed.Should().BeTrue("the job itself is removed as it always was");
        File.Exists(Path.Combine(folder, "Discovery.nfo")).Should().BeTrue("a folder of a job nothing says Wondarr added is not Wondarr's to delete");
        Directory.Exists(folder).Should().BeTrue();
    }

    [Fact]
    public async Task With_the_option_off_the_job_is_removed_but_its_folder_stays()
    {
        var (provider, handle, job, folder) = await FinishedPostAsync(cleanLeftoverFolders: false);

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Completed);
        job.Removed.Should().BeTrue();
        File.Exists(Path.Combine(folder, "Discovery.nfo")).Should().BeTrue();
        File.Exists(Path.Combine(folder, "cover.jpg")).Should().BeTrue();
    }

    [Theory]
    [InlineData("completed folder itself")]
    [InlineData("outside the completed folder")]
    [InlineData("a sorter's artist and album folders")]
    [InlineData("completed folder unknown")]
    [InlineData("client unreachable")]
    public async Task A_folder_that_fails_a_check_is_kept_and_the_refusal_is_logged_with_its_path(string kind)
    {
        var logger = new LevelLogger();
        var folder = kind switch
        {
            "completed folder itself" => CompleteDir,
            "outside the completed folder" => Path.Combine(_root, "elsewhere", "Job"),
            "a sorter's artist and album folders" => Path.Combine(CompleteDir, "Daft Punk", "Discovery (2001)"),
            _ => Path.Combine(CompleteDir, Album),
        };
        var (provider, handle, job, _) = await FinishedPostAsync(logger, folder: folder);
        var bystander = WriteFile(Path.Combine(folder, "somebody-elses.txt"), "keep");
        _usenet.CompletedFolder = kind == "completed folder unknown" ? null : CompleteDir;
        _usenet.FailCompletedFolder = kind == "client unreachable";

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Completed, "the wanted file is staged whatever happens to the folder");
        job.Removed.Should().BeTrue();
        File.Exists(status.CompletedPath).Should().BeTrue();
        File.Exists(bystander).Should().BeTrue("nothing outside a job's own folder is ever deleted");
        File.Exists(Path.Combine(folder, "Discovery.nfo")).Should().BeTrue();
        logger.Lines.Should().Contain(
            line => line.Level == LogLevel.Warning && line.Message.Contains(folder, StringComparison.Ordinal),
            "a refusal is a Warning that names the path");
    }

    [Fact]
    public async Task A_post_without_the_song_loses_its_folder_with_its_job()
    {
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var handle = await provider.GrabAsync(UsenetCandidate("03 - Digital Love.flac"), "wondarr/one", CancellationToken.None);
        var folder = Path.Combine(CompleteDir, "other");
        WriteFile(Path.Combine(folder, "99 - Something Else.flac"), "x");
        WriteFile(Path.Combine(folder, "Something.nfo"), "nfo");
        _usenet.Single().Complete(folder);

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Failed);
        _usenet.Single().Removed.Should().BeTrue();
        Directory.Exists(folder).Should().BeFalse("the item failed and the job went; so does what it left behind");
    }

    [Fact]
    public async Task A_link_inside_the_job_folder_keeps_the_folder_and_what_the_link_leads_to()
    {
        var logger = new LevelLogger();
        var (provider, handle, job, folder) = await FinishedPostAsync(logger);
        var elsewhere = WriteFile(Path.Combine(_root, "elsewhere", "keep.flac"), "keep");
        var link = Path.Combine(folder, "link");
        DirectoryLinks.Create(link, Path.GetDirectoryName(elsewhere)!);

        try
        {
            var status = await provider.GetStatusAsync(handle, CancellationToken.None);

            status.State.Should().Be(DownloadState.Completed);
            job.Removed.Should().BeTrue();
            File.Exists(elsewhere).Should().BeTrue("deleting through a link would reach a folder that is not the job's");
            File.Exists(Path.Combine(folder, "Discovery.nfo")).Should().BeTrue("a folder that holds a link is not deleted at all");
            logger.Lines.Should().Contain(
                line => line.Level == LogLevel.Warning && line.Message.Contains(folder, StringComparison.Ordinal) && line.Message.Contains("is a link", StringComparison.Ordinal));
        }
        finally
        {
            DirectoryLinks.Remove(link);
        }
    }

    [Fact]
    public async Task A_job_the_client_would_not_remove_keeps_its_folder()
    {
        var logger = new LevelLogger();
        var (provider, handle, job, folder) = await FinishedPostAsync(logger);
        _usenet.FailRemove = true;

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Completed, "the wanted file is staged either way");
        job.Removed.Should().BeFalse();
        File.Exists(Path.Combine(folder, "Discovery.nfo")).Should().BeTrue("the folder goes only after the client has removed the job");
        logger.Lines.Should().Contain(line => line.Level == LogLevel.Warning && line.Message.Contains("could not be removed from the client", StringComparison.Ordinal));
        logger.Lines.Should().NotContain(line => line.Level == LogLevel.Information && line.Message.Contains("leftover folder", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_wanted_file_that_is_not_in_staging_keeps_the_folder()
    {
        var logger = new LevelLogger();
        var (provider, handle, job, folder) = await FinishedPostAsync(logger, disk: new VanishingStagedFileDisk());

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Completed);
        job.Removed.Should().BeTrue();
        File.Exists(Path.Combine(folder, "Discovery.nfo")).Should().BeTrue("nothing is deleted until the wanted file is seen in staging");
        logger.Lines.Should().Contain(
            line => line.Level == LogLevel.Warning && line.Message.Contains(folder, StringComparison.Ordinal) && line.Message.Contains("not in staging", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_client_that_does_not_say_where_it_finishes_jobs_is_a_warning_once_and_a_debug_line_after_that()
    {
        var logger = new LevelLogger();
        _usenet.CompletedFolder = null;
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        var provider = Provider(DownloadProtocol.Usenet, logger: logger);
        var folders = new List<string>();

        foreach (var number in new[] { 1, 2 })
        {
            var handle = await provider.GrabAsync(UsenetCandidate("03 - Digital Love.flac", $"nzb-guid-{number}"), $"wondarr/{number}", CancellationToken.None);
            var folder = Path.Combine(CompleteDir, $"{Album} {number}");
            WriteFile(Path.Combine(folder, "03 - Digital Love.flac"), "three");
            WriteFile(Path.Combine(folder, "Discovery.nfo"), "nfo");
            _usenet[number - 1].Complete(folder);
            folders.Add(folder);

            (await provider.GetStatusAsync(handle, CancellationToken.None)).State.Should().Be(DownloadState.Completed);
        }

        folders.Should().OnlyContain(folder => File.Exists(Path.Combine(folder, "Discovery.nfo")));
        logger.Lines.Count(line => line.Level == LogLevel.Warning && line.Message.Contains("does not say where", StringComparison.Ordinal)).Should().Be(1);
        logger.Lines.Should().Contain(line => line.Level == LogLevel.Debug && line.Message.Contains(folders[1], StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failed_item_keeps_the_folder_of_a_job_another_item_still_uses()
    {
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var handle = await provider.GrabAsync(UsenetCandidate("03 - Digital Love.flac"), "wondarr/one", CancellationToken.None);
        await SeedQueueItemAsync(SourceTypes.Newznab, ContainerGrab.Deserialize(handle.Value) with { StagingDir = "elsewhere", FilePath = "05 - Crescendolls.flac" });
        var folder = Path.Combine(CompleteDir, "other");
        WriteFile(Path.Combine(folder, "05 - Crescendolls.flac"), "five");
        _usenet.Single().Complete(folder);

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Failed);
        _usenet.Single().Removed.Should().BeFalse();
        File.Exists(Path.Combine(folder, "05 - Crescendolls.flac")).Should().BeTrue("the other song's file is in it");
    }

    [Fact]
    public async Task Cancel_removes_a_job_that_has_finished_together_with_its_folder()
    {
        var (provider, handle, job, folder) = await FinishedPostAsync();

        await provider.CancelAsync(handle, CancellationToken.None);

        job.Removed.Should().BeTrue();
        job.FolderThereWhenRemoved.Should().BeTrue();
        Directory.Exists(folder).Should().BeFalse();
        Directory.Exists(CompleteDir).Should().BeTrue();
    }

    [Fact]
    public async Task Cancel_removes_a_running_job_and_touches_nothing_on_disk()
    {
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var handle = await provider.GrabAsync(UsenetCandidate("03 - Digital Love.flac"), "wondarr/one", CancellationToken.None);
        var bystander = WriteFile(Path.Combine(CompleteDir, "Some Other Job", "file.flac"), "keep");

        await provider.CancelAsync(handle, CancellationToken.None);

        _usenet.Single().Removed.Should().BeTrue();
        File.Exists(bystander).Should().BeTrue();
    }

    [Fact]
    public async Task Cancel_keeps_the_job_and_its_folder_while_another_item_uses_the_job()
    {
        var (provider, handle, job, folder) = await FinishedPostAsync();
        await SeedQueueItemAsync(SourceTypes.Newznab, ContainerGrab.Deserialize(handle.Value) with { StagingDir = "elsewhere", FilePath = "05 - Crescendolls.flac" });

        await provider.CancelAsync(handle, CancellationToken.None);

        job.Removed.Should().BeFalse();
        File.Exists(Path.Combine(folder, "Discovery.nfo")).Should().BeTrue();
    }

    [Fact]
    public async Task A_torrent_s_data_is_never_cleaned_up_whatever_the_option_says()
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var provider = Provider(DownloadProtocol.Torrent, cleanLeftoverFolders: true);
        var handle = await provider.GrabAsync(TorrentCandidate(fileIndex: 2), "wondarr/one", CancellationToken.None);
        var torrent = _torrents.Single();
        var data = WriteFile(Path.Combine(SavePath, Album, "03 - Digital Love.flac"), "flac bytes");
        var other = WriteFile(Path.Combine(SavePath, Album, "02 - Aerodynamic.flac"), "other bytes");
        var nfo = WriteFile(Path.Combine(SavePath, Album, "Discovery.nfo"), "nfo");
        torrent.Files[2] = torrent.Files[2] with { Progress = 1 };

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);
        await provider.CancelAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Completed);
        File.Exists(status.CompletedPath).Should().BeTrue();
        File.Exists(data).Should().BeTrue("the torrent keeps seeding");
        File.Exists(other).Should().BeTrue();
        File.Exists(nfo).Should().BeTrue();
        _torrents.Removals.Should().BeEmpty("a torrent that has downloaded something is left in the client");
    }

    [Fact]
    public async Task A_job_trimmed_for_another_song_is_not_reused_and_a_fresh_one_is_added()
    {
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var first = await provider.GrabAsync(UsenetCandidate("03 - Digital Love.flac"), "wondarr/one", CancellationToken.None);
        await SeedQueueItemAsync(SourceTypes.Newznab, ContainerGrab.Deserialize(first.Value));
        _usenet.Single().Files.Select(file => file.FileName).Should().NotContain("05 - Crescendolls.flac", "the job was trimmed to song 3");

        var second = await provider.GrabAsync(UsenetCandidate("05 - Crescendolls.flac"), "wondarr/two", CancellationToken.None);

        _usenet.Count.Should().Be(2);
        ContainerGrab.Deserialize(second.Value).JobId.Should().Be(_usenet[1].Id);
        _usenet[1].Files.Select(file => file.FileName).Should().Contain("05 - Crescendolls.flac");
        _usenet[1].Paused.Should().BeFalse();
    }

    [Fact]
    public async Task A_job_is_found_by_the_release_id_even_when_the_id_is_escaped_in_the_handle()
    {
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var bundled = UsenetCandidate("03 - Digital Love.flac", "https://nzb.example/get?id=1&x=a+b") is var candidate
            ? candidate with { Release = candidate.Release! with { AlsoWanted = ["05 - Crescendolls.flac"] } }
            : null!;
        var first = await provider.GrabAsync(bundled, "wondarr/one", CancellationToken.None);
        first.Value.Should().NotContain("&x=a+b", "the JSON encoder escapes & and +");
        await SeedQueueItemAsync(SourceTypes.Newznab, ContainerGrab.Deserialize(first.Value));

        var second = await provider.GrabAsync(UsenetCandidate("05 - Crescendolls.flac", "https://nzb.example/get?id=1&x=a+b"), "wondarr/two", CancellationToken.None);

        _usenet.Count.Should().Be(1, "the second song found the job the first one added");
        ContainerGrab.Deserialize(second.Value).JobId.Should().Be(_usenet.Single().Id);
        ContainerGrab.Deserialize(second.Value).AddedByWondarr.Should().BeTrue();
    }

    [Fact]
    public async Task A_job_that_cannot_be_resumed_is_deleted_again()
    {
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        _usenet.FailResume = true;
        var provider = Provider(DownloadProtocol.Usenet);

        var act = () => provider.GrabAsync(UsenetCandidate("03 - Digital Love.flac"), "wondarr/one", CancellationToken.None);

        await act.Should().ThrowAsync<DownloadClientException>();
        _usenet.Single().Removed.Should().BeTrue("a paused job nobody knows about would sit there for ever");
    }

    [Fact]
    public async Task A_failed_item_deletes_its_job_once_no_other_item_uses_it()
    {
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var handle = await provider.GrabAsync(UsenetCandidate("03 - Digital Love.flac"), "wondarr/one", CancellationToken.None);
        _usenet.Single().Status = UsenetStatus.Failed;

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Failed);
        _usenet.Single().Removed.Should().BeTrue();
    }

    [Fact]
    public async Task A_failed_item_keeps_a_job_another_item_still_uses()
    {
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var handle = await provider.GrabAsync(UsenetCandidate("03 - Digital Love.flac"), "wondarr/one", CancellationToken.None);
        await SeedQueueItemAsync(SourceTypes.Newznab, ContainerGrab.Deserialize(handle.Value) with { StagingDir = "elsewhere", FilePath = "05 - Crescendolls.flac" });
        _usenet.Single().Status = UsenetStatus.Failed;

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Failed);
        _usenet.Single().Removed.Should().BeFalse();
    }

    [Fact]
    public async Task A_finished_folder_that_is_not_visible_fails_the_item_but_keeps_the_job()
    {
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var handle = await provider.GrabAsync(UsenetCandidate("03 - Digital Love.flac"), "wondarr/one", CancellationToken.None);
        _usenet.Single().Complete(Path.Combine(_root, "not-mapped"));

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Failed);
        status.Message.Should().Contain("not visible");
        _usenet.Single().Removed.Should().BeFalse("the user can fix the mapping, and the download is finished");
    }

    [Fact]
    public async Task A_song_that_is_not_in_the_downloaded_post_fails_the_item_and_deletes_the_job()
    {
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var handle = await provider.GrabAsync(UsenetCandidate("03 - Digital Love.flac"), "wondarr/one", CancellationToken.None);
        var folder = Path.Combine(_root, "usenet", "other");
        WriteFile(Path.Combine(folder, "99 - Something Else.flac"), "x");
        _usenet.Single().Complete(folder);

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Failed);
        _usenet.Single().Removed.Should().BeTrue();

        // The folder holds audio and the matcher found no "Digital Love" among it: the post is not the song's.
        status.BlocklistCandidate.Should().BeTrue();
    }

    [Fact]
    public async Task A_listed_file_the_client_renamed_for_a_character_its_file_system_forbids_is_found_by_the_matcher()
    {
        _indexer.Download = new IndexerDownload(Nzb(("03 - Digital Love?.flac", TrackSize), ("Discovery.par2", 40_000L)), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var handle = await provider.GrabAsync(UsenetCandidate("03 - Digital Love?.flac"), "wondarr/one", CancellationToken.None);
        var folder = Path.Combine(_root, "usenet", "sanitised");
        WriteFile(Path.Combine(folder, "03 - Digital Love_.flac"), "three");
        _usenet.Single().Complete(folder);

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Completed);
        File.ReadAllText(status.CompletedPath!).Should().Be("three");
        _usenet.Single().Removed.Should().BeTrue();
    }

    [Fact]
    public async Task A_listed_file_missing_from_a_folder_of_audio_is_not_held_against_the_release_when_there_is_no_song_to_match()
    {
        _indexer.Download = new IndexerDownload(Nzb(("03 - Digital Love?.flac", TrackSize), ("Discovery.par2", 40_000L)), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var candidate = UsenetCandidate("03 - Digital Love?.flac");
        var handle = await provider.GrabAsync(candidate with { Release = candidate.Release! with { Song = null } }, "wondarr/one", CancellationToken.None);
        var folder = Path.Combine(_root, "usenet", "listed-no-song");
        WriteFile(Path.Combine(folder, "03 - Digital Love_.flac"), "three");
        _usenet.Single().Complete(folder);

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Failed);
        status.BlocklistCandidate.Should().BeFalse("the matcher had no song to look for, so nothing was compared");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_listed_file_missing_from_a_folder_without_audio_is_the_clients_problem_not_the_releases(bool withArchive)
    {
        _indexer.Download = new IndexerDownload(Nzb(("03 - Digital Love?.flac", TrackSize), ("Discovery.par2", 40_000L)), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var handle = await provider.GrabAsync(UsenetCandidate("03 - Digital Love?.flac"), "wondarr/one", CancellationToken.None);
        var folder = Path.Combine(_root, "usenet", withArchive ? "listed-archive" : "listed-empty");
        Directory.CreateDirectory(folder);

        if (withArchive)
        {
            WriteFile(Path.Combine(folder, "Discovery.part01.rar"), "x");
        }

        _usenet.Single().Complete(folder);

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Failed);
        status.BlocklistCandidate.Should().BeFalse("the post was not unpacked, so nothing is known about the release");
        _usenet.Single().Removed.Should().BeTrue();
    }

    [Fact]
    public async Task A_listed_file_that_is_neither_in_the_folder_nor_found_by_the_matcher_fails_the_item_as_a_blocklist_candidate()
    {
        _indexer.Download = new IndexerDownload(Nzb(("03 - Digital Love?.flac", TrackSize), ("Discovery.par2", 40_000L)), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var handle = await provider.GrabAsync(UsenetCandidate("03 - Digital Love?.flac"), "wondarr/one", CancellationToken.None);
        var folder = Path.Combine(_root, "usenet", "no-match");
        WriteFile(Path.Combine(folder, "99 - Something Else.flac"), "x");
        _usenet.Single().Complete(folder);

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Failed);
        status.Message.Should().Be("The song is not in the downloaded post.");
        status.BlocklistCandidate.Should().BeTrue("the matcher has looked at the folder, so the song is not in the post");
        _usenet.Single().Removed.Should().BeTrue();
        Directory.Exists(folder).Should().BeFalse();
    }

    [Fact]
    public async Task A_file_the_client_renamed_to_the_job_s_name_is_imported_and_the_job_and_its_folder_go()
    {
        var logger = new LevelLogger();
        var (provider, handle, job, folder) = await RenamedPostAsync(Album, Album + ".flac", logger);

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Completed);
        File.ReadAllText(status.CompletedPath!).Should().Be("three");
        job.Removed.Should().BeTrue();
        Directory.Exists(folder).Should().BeFalse("the renamed file is out of the folder, so the sidecars go with it");
        logger.Lines.Should().Contain(
            line => line.Level == LogLevel.Information
                && line.Message.Contains("03 - Digital Love.flac", StringComparison.Ordinal)
                && line.Message.Contains(Album + ".flac", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(Album + ".1", Album + ".flac")]
    [InlineData(Album + ".1", Album + ".1.flac")]
    [InlineData(Album, "DAFT PUNK - DISCOVERY (2001) [FLAC].FLAC")]
    public async Task A_renamed_file_is_found_by_the_job_s_name_or_the_folder_s_name_in_any_case(string folderName, string renamed)
    {
        var (provider, handle, job, folder) = await RenamedPostAsync(folderName, renamed);

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Completed);
        File.ReadAllText(status.CompletedPath!).Should().Be("three");
        job.Removed.Should().BeTrue();
        Directory.Exists(folder).Should().BeFalse();
    }

    [Theory]
    [InlineData(Album + ".mp3")]
    [InlineData("other-name.flac")]
    [InlineData(Album + " - bonus.flac")]
    public async Task A_file_that_is_not_the_job_s_name_with_the_listed_extension_is_not_taken(string other)
    {
        var (provider, handle, job, folder) = await RenamedPostAsync(Album, other);

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Failed);
        status.Message.Should().Be("The song is not in the downloaded post.");
        status.BlocklistCandidate.Should().BeTrue("the folder holds audio and the matcher found no \"Digital Love\" in it");
        job.Removed.Should().BeTrue();
        Directory.Exists(folder).Should().BeFalse("the item failed and the job went; so does what it left behind");
    }

    [Fact]
    public async Task The_listed_name_wins_over_a_file_named_after_the_job()
    {
        var logger = new LevelLogger();
        var (provider, handle, _, folder) = await RenamedPostAsync(Album, Album + ".flac", logger);
        WriteFile(Path.Combine(folder, "03 - Digital Love.flac"), "listed");

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Completed);
        File.ReadAllText(status.CompletedPath!).Should().Be("listed");
        logger.Lines.Should().NotContain(line => line.Message.Contains("renamed", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_bundled_job_with_one_renamed_file_gives_each_song_its_own(bool renamedSongPollsFirst)
    {
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var bundled = UsenetCandidate("03 - Digital Love.flac") is var candidate
            ? candidate with { Release = candidate.Release! with { AlsoWanted = ["05 - Crescendolls.flac"] } }
            : null!;
        var first = await provider.GrabAsync(bundled, "wondarr/one", CancellationToken.None);
        await SeedQueueItemAsync(SourceTypes.Newznab, ContainerGrab.Deserialize(first.Value));
        var second = await provider.GrabAsync(UsenetCandidate("05 - Crescendolls.flac"), "wondarr/two", CancellationToken.None);
        await SeedQueueItemAsync(SourceTypes.Newznab, ContainerGrab.Deserialize(second.Value));

        // The client renamed the second song's file; the first song's is intact.
        var job = _usenet.Single();
        var folder = Path.Combine(CompleteDir, Album);
        WriteFile(Path.Combine(folder, "03 - Digital Love.flac"), "three");
        WriteFile(Path.Combine(folder, Album + ".flac"), "five");
        WriteFile(Path.Combine(folder, "Discovery.nfo"), "nfo");
        job.Complete(folder);

        var (early, late) = renamedSongPollsFirst ? (second, first) : (first, second);
        var (earlyText, lateText) = renamedSongPollsFirst ? ("five", "three") : ("three", "five");

        var one = await provider.GetStatusAsync(early, CancellationToken.None);

        one.State.Should().Be(DownloadState.Completed);
        File.ReadAllText(one.CompletedPath!).Should().Be(earlyText);
        job.Removed.Should().BeFalse("the other song still needs the job");

        await MarkDoneAsync(ContainerGrab.Deserialize(early.Value));
        var two = await provider.GetStatusAsync(late, CancellationToken.None);

        two.State.Should().Be(DownloadState.Completed);
        File.ReadAllText(two.CompletedPath!).Should().Be(lateText);
        job.Removed.Should().BeTrue();
        Directory.Exists(folder).Should().BeFalse("the last item cleans up");
    }

    [Fact]
    public async Task A_file_another_item_of_the_job_lists_by_that_name_is_not_taken_for_a_missing_one()
    {
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var first = await provider.GrabAsync(UsenetCandidate("03 - Digital Love.flac"), "wondarr/one", CancellationToken.None);
        await SeedQueueItemAsync(SourceTypes.Newznab, ContainerGrab.Deserialize(first.Value));

        // A second item of the same job, whose listed file happens to be named after the job.
        var sibling = ContainerGrab.Deserialize(first.Value) with { FilePath = Album + ".flac", StagingDir = Path.Combine(StagingRoot, "wondarr", "two") };
        await SeedQueueItemAsync(SourceTypes.Newznab, sibling);

        var job = _usenet.Single();
        var folder = Path.Combine(CompleteDir, Album);
        var theirs = WriteFile(Path.Combine(folder, Album + ".flac"), "theirs");
        job.Complete(folder);

        var status = await provider.GetStatusAsync(first, CancellationToken.None);

        status.State.Should().Be(DownloadState.Failed);
        status.Message.Should().Be("The song is not in the downloaded post.");
        File.ReadAllText(theirs).Should().Be("theirs", "the other item's file stays where it is");
        job.Removed.Should().BeFalse("the other item still needs the job");
    }

    [Fact]
    public async Task A_job_whose_files_cannot_be_listed_is_not_reused()
    {
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var bundled = UsenetCandidate("03 - Digital Love.flac") is var candidate
            ? candidate with { Release = candidate.Release! with { AlsoWanted = ["05 - Crescendolls.flac"] } }
            : null!;
        var first = await provider.GrabAsync(bundled, "wondarr/one", CancellationToken.None);
        await SeedQueueItemAsync(SourceTypes.Newznab, ContainerGrab.Deserialize(first.Value));
        _usenet.FailGetFiles = true;

        await provider.GrabAsync(UsenetCandidate("05 - Crescendolls.flac"), "wondarr/two", CancellationToken.None);

        _usenet.Count.Should().Be(2, "a fresh job was added");
    }

    [Fact]
    public async Task A_failed_job_is_never_reused()
    {
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var bundled = UsenetCandidate("03 - Digital Love.flac") is var candidate
            ? candidate with { Release = candidate.Release! with { AlsoWanted = ["05 - Crescendolls.flac"] } }
            : null!;
        var first = await provider.GrabAsync(bundled, "wondarr/one", CancellationToken.None);
        await SeedQueueItemAsync(SourceTypes.Newznab, ContainerGrab.Deserialize(first.Value));
        _usenet.Single().Status = UsenetStatus.Failed;

        await provider.GrabAsync(UsenetCandidate("05 - Crescendolls.flac"), "wondarr/two", CancellationToken.None);

        _usenet.Count.Should().Be(2);
    }

    [Fact]
    public async Task An_obfuscated_post_is_matched_after_unpacking()
    {
        _indexer.Download = new IndexerDownload(Nzb(("a1b2c3d4e5f6a7b8c9d0e1f2.rar", 900_000_000)), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var candidate = UsenetCandidate(null);

        var handle = await provider.GrabAsync(candidate, "wondarr/one", CancellationToken.None);

        var job = _usenet.Single();
        job.Files.Should().HaveCount(1, "a RAR set is never trimmed");
        var folder = Path.Combine(_root, "usenet", "unpacked");
        WriteFile(Path.Combine(folder, "CD1", "02 - Aerodynamic.flac"), new string('a', 100));
        WriteFile(Path.Combine(folder, "CD1", "03 - Digital Love.flac"), new string('d', 100));
        job.Complete(folder);

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Completed);
        Path.GetFileName(status.CompletedPath).Should().Be("03 - Digital Love.flac");
    }

    [Fact]
    public async Task A_whole_post_with_scene_named_files_is_matched_in_the_unpacked_folder()
    {
        // The candidate the search builds for a RAR set: the release itself, no file list, downloaded whole.
        _indexer.Download = new IndexerDownload(Nzb(("Daft.Punk-Discovery-CD-FLAC-2001-GRP.part01.rar", 900_000_000)), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var candidate = UnlistedCandidate(DownloadProtocol.Usenet, SceneRelease, magnet: null);

        candidate.Release!.FileIndex.Should().BeNull();
        candidate.Release.Song!.ReleaseArtist.Should().Be("Daft Punk");
        candidate.Release.Song.ReleaseGroup.Should().Be("GRP");

        var handle = await provider.GrabAsync(candidate, "wondarr/one", CancellationToken.None);

        var job = _usenet.Single();
        job.Files.Should().HaveCount(1, "a RAR set is never trimmed");
        var folder = Path.Combine(_root, "usenet", "scene");
        WriteFile(Path.Combine(folder, "00-daft_punk-discovery-2001-grp.nfo"), "nfo");
        WriteFile(Path.Combine(folder, "02-daft_punk-aerodynamic-grp.flac"), new string('a', 100));
        WriteFile(Path.Combine(folder, "03-daft_punk-digital_love-grp.flac"), new string('d', 100));
        job.Complete(folder);

        // The handle carries the song with its artist and group as JSON, and every poll reads it back.
        ContainerGrab.Deserialize(handle.Value).Song!.ReleaseGroup.Should().Be("GRP");

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Completed);
        Path.GetFileName(status.CompletedPath).Should().Be("03-daft_punk-digital_love-grp.flac");
    }

    [Theory]
    [InlineData("archives", new[] { "Daft.Punk-Discovery-CD-FLAC-2001-GRP.part01.rar", "Daft.Punk-Discovery-CD-FLAC-2001-GRP.r00", "00-daft_punk-discovery-2001-grp.nfo" })]
    [InlineData("zip", new[] { "Daft.Punk-Discovery-CD-FLAC-2001-GRP.zip" })]
    [InlineData("seven zip", new[] { "Daft.Punk-Discovery-CD-FLAC-2001-GRP.7z" })]
    [InlineData("split archive", new[] { "Daft.Punk-Discovery-CD-FLAC-2001-GRP.001", "Daft.Punk-Discovery-CD-FLAC-2001-GRP.002" })]
    public async Task A_finished_folder_with_archives_and_no_audio_is_the_clients_problem_not_the_releases(string label, string[] names)
    {
        _indexer.Download = new IndexerDownload(Nzb(("Daft.Punk-Discovery-CD-FLAC-2001-GRP.part01.rar", 900_000_000)), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var handle = await provider.GrabAsync(UnlistedCandidate(DownloadProtocol.Usenet, SceneRelease, magnet: null), "wondarr/one", CancellationToken.None);
        var folder = Path.Combine(_root, "usenet", "not-unpacked-" + label.Replace(' ', '-'));

        foreach (var name in names)
        {
            WriteFile(Path.Combine(folder, name), "x");
        }

        _usenet.Single().Complete(folder);

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Failed);
        status.BlocklistCandidate.Should().BeFalse("the post was not unpacked, so nothing is known about the release");
        status.Message.Should().Contain("did not unpack");

        // What happens to the job is what always happened to a failed item (R-081): it is not extended.
        _usenet.Single().Removed.Should().BeTrue();
    }

    [Fact]
    public async Task A_finished_folder_with_nothing_in_it_is_not_held_against_the_release_either()
    {
        _indexer.Download = new IndexerDownload(Nzb(("Daft.Punk-Discovery-CD-FLAC-2001-GRP.part01.rar", 900_000_000)), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var handle = await provider.GrabAsync(UnlistedCandidate(DownloadProtocol.Usenet, SceneRelease, magnet: null), "wondarr/one", CancellationToken.None);
        var folder = Path.Combine(_root, "usenet", "empty");
        Directory.CreateDirectory(folder);
        _usenet.Single().Complete(folder);

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Failed);
        status.BlocklistCandidate.Should().BeFalse();
    }

    [Fact]
    public async Task A_post_unpacked_to_scene_names_without_the_song_fails_the_item()
    {
        _indexer.Download = new IndexerDownload(Nzb(("Daft.Punk-Discovery-CD-FLAC-2001-GRP.part01.rar", 900_000_000)), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var handle = await provider.GrabAsync(UnlistedCandidate(DownloadProtocol.Usenet, SceneRelease, magnet: null), "wondarr/one", CancellationToken.None);
        var folder = Path.Combine(_root, "usenet", "scene-other");
        WriteFile(Path.Combine(folder, "02-daft_punk-aerodynamic-grp.flac"), new string('a', 100));
        WriteFile(Path.Combine(folder, "03-daft_punk-digital_love_(live)-grp.flac"), new string('l', 100));
        _usenet.Single().Complete(folder);

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Failed);
        status.Message.Should().Be("The song is not in the downloaded post.");

        // An unlisted post that was unpacked without the song is not the song's release, for good; the
        // job and what it downloaded go from SABnzbd.
        status.BlocklistCandidate.Should().BeTrue();
        _usenet.Single().Removed.Should().BeTrue();
        _usenet.Single().RemovedWithFiles.Should().BeTrue();
    }

    [Fact]
    public async Task A_failed_post_carries_the_client_s_message()
    {
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        var provider = Provider(DownloadProtocol.Usenet);
        var handle = await provider.GrabAsync(UsenetCandidate("03 - Digital Love.flac"), "wondarr/one", CancellationToken.None);
        _usenet.Single().Status = UsenetStatus.Failed;

        var status = await provider.GetStatusAsync(handle, CancellationToken.None);

        status.State.Should().Be(DownloadState.Failed);
        status.Message.Should().Be("Repair failed");
    }

    public void Dispose()
    {
        _services.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private IndexerSourceProvider Provider(
        DownloadProtocol protocol,
        IIndexerClient? client = null,
        Microsoft.Extensions.Logging.ILogger<IndexerSourceProvider>? logger = null,
        NzbCache? nzbCache = null,
        ISecretRegistry? secrets = null,
        bool cleanLeftoverFolders = true,
        IDiskOperations? disk = null,
        TimeProvider? time = null,
        NzbCooldowns? cooldowns = null)
    {
        var import = Substitute.For<IOptionsMonitor<ImportOptions>>();
        import.CurrentValue.Returns(new ImportOptions { ContainerStagingPath = StagingRoot, CleanLeftoverFolders = cleanLeftoverFolders });

        return new IndexerSourceProvider(
            protocol,
            _services.GetRequiredService<IServiceScopeFactory>(),
            new SingleClientFactory(client ?? _indexer),
            _torrents,
            _usenet,
            disk ?? new DiskOperations(),
            import,
            time ?? TimeProvider.System,
            logger ?? NullLogger<IndexerSourceProvider>.Instance,
            nzbCache: nzbCache,
            secrets: secrets,
            nzbCooldowns: cooldowns);
    }

    /// <summary>
    /// A usenet grab whose job has finished in <paramref name="folder"/> (below the completed folder by default):
    /// the wanted song, the post's .nfo and a cover.
    /// </summary>
    private async Task<(IndexerSourceProvider Provider, GrabHandle Handle, FakeJob Job, string Folder)> FinishedPostAsync(
        Microsoft.Extensions.Logging.ILogger<IndexerSourceProvider>? logger = null,
        bool cleanLeftoverFolders = true,
        string? folder = null,
        IDiskOperations? disk = null)
    {
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        var provider = Provider(DownloadProtocol.Usenet, logger: logger, cleanLeftoverFolders: cleanLeftoverFolders, disk: disk);
        var handle = await provider.GrabAsync(UsenetCandidate("03 - Digital Love.flac"), "wondarr/one", CancellationToken.None);
        var job = _usenet.Single();
        folder ??= Path.Combine(CompleteDir, Album);
        WriteFile(Path.Combine(folder, "03 - Digital Love.flac"), "three");
        WriteFile(Path.Combine(folder, "Discovery.nfo"), "nfo");
        WriteFile(Path.Combine(folder, "cover.jpg"), "jpg");
        job.Complete(folder);

        return (provider, handle, job, folder);
    }

    /// <summary>
    /// A usenet grab of "03 - Digital Love.flac" whose job has finished in <paramref name="folderName"/> below
    /// the completed folder with the wanted file under another name, <paramref name="renamed"/>, the way
    /// SABnzbd's deobfuscation leaves it, and the post's playlist, .nfo and covers beside it.
    /// </summary>
    private async Task<(IndexerSourceProvider Provider, GrabHandle Handle, FakeJob Job, string Folder)> RenamedPostAsync(
        string folderName,
        string renamed,
        Microsoft.Extensions.Logging.ILogger<IndexerSourceProvider>? logger = null)
    {
        _indexer.Download = new IndexerDownload(AlbumNzb(), null);
        var provider = Provider(DownloadProtocol.Usenet, logger: logger);
        var handle = await provider.GrabAsync(UsenetCandidate("03 - Digital Love.flac"), "wondarr/one", CancellationToken.None);
        var job = _usenet.Single();
        var folder = Path.Combine(CompleteDir, folderName);
        WriteFile(Path.Combine(folder, renamed), "three");
        WriteFile(Path.Combine(folder, "Discovery.m3u"), "m3u");
        WriteFile(Path.Combine(folder, "Discovery.nfo"), "nfo");
        WriteFile(Path.Combine(folder, "front.jpg"), "jpg");
        WriteFile(Path.Combine(folder, "back.jpg"), "jpg");
        job.Complete(folder);

        return (provider, handle, job, folder);
    }

    /// <summary>A torrent the user added: all five files wanted, in the client already.</summary>
    private string SeedForeignTorrent(bool started)
    {
        var file = AlbumTorrent();
        _torrents.AddAsync(new DownloadClient { Id = 1 }, new TorrentAddRequest(TorrentMetainfo.Parse(file).InfoHash, file, null), CancellationToken.None).GetAwaiter().GetResult();
        var torrent = _torrents[^1];
        torrent.Started = started;
        torrent.Status = started ? TorrentStatus.Downloading : TorrentStatus.Stopped;
        _torrents.PriorityCalls.Clear();

        return torrent.Hash;
    }

    private static Candidate TorrentCandidate(int? fileIndex)
    {
        var files = Titles.Select((title, index) => new ContainerFile(index, $"{Album}/{index + 1:00} - {title}.flac", TrackSize)).ToList();

        return new Candidate
        {
            SourceType = SourceTypes.Torznab,
            BlocklistKey = "key",
            DisplayName = "03 - Digital Love.flac",
            RemotePath = fileIndex is { } index ? files[index].Path : Album,
            QualityId = 6,
            Container = CandidateContainer.AlbumContainer,
            Release = new ContainerRelease
            {
                IndexerId = 1,
                IndexerName = "Indexer",
                Title = Album,
                ReleaseId = "guid-1",
                DownloadUrl = "https://indexer.example/dl/1",
                FileIndex = fileIndex,
                Files = files,
                Song = new ContainerMatchRequest("Digital Love", VersionFlags.None, 3, 301_000, 1),
            },
        };
    }

    /// <summary>The scene-named release the unknown-list tests grab; its group tag is GRP.</summary>
    private const string SceneRelease = "Daft.Punk-Discovery-CD-FLAC-2001-GRP";

    /// <summary>The candidate the search builds for a magnet or a RAR set: the release itself, wanting "Digital Love".</summary>
    private static Candidate UnlistedCandidate(DownloadProtocol protocol, string title, string? magnet)
    {
        var release = new IndexerRelease(
            title,
            "guid-1",
            magnet ?? "https://usenet.example/get/1",
            magnet,
            null,
            900_000_000,
            null,
            5,
            1,
            5,
            [3040],
            1.0,
            null,
            protocol,
            1,
            "Indexer",
            null);
        var listing = new ContainerListing(release, null, magnet is null ? null : "0123456789abcdef0123456789abcdef01234567", 900_000_000);

        return ContainerCandidates.Build(
            protocol,
            listing,
            new ContainerMatchRequest("Digital Love", VersionFlags.None, 3, null, 1),
            "daft punk discovery",
            DateTimeOffset.UtcNow)!;
    }

    private static Candidate UsenetCandidate(string? file, string releaseId = "nzb-guid-1") => new()
    {
        SourceType = SourceTypes.Newznab,
        BlocklistKey = "key",
        DisplayName = file ?? Album,
        RemotePath = file ?? Album,
        Container = CandidateContainer.AlbumContainer,
        Release = new ContainerRelease
        {
            IndexerId = 1,
            IndexerName = "Indexer",
            Title = Album,
            ReleaseId = releaseId,
            DownloadUrl = "https://usenet.example/get/1",
            FileIndex = file is null ? null : Array.FindIndex(Titles, title => file.Contains(title, StringComparison.Ordinal)),
            Files = file is null ? null : [.. Titles.Select((title, index) => new ContainerFile(index, $"{index + 1:00} - {title}.flac", TrackSize))],
            Song = new ContainerMatchRequest(
                file is null ? "Digital Love" : Titles.First(title => file.Contains(title, StringComparison.Ordinal)),
                VersionFlags.None,
                null,
                null,
                1),
        },
    };

    private static byte[] AlbumTorrent()
    {
        var writer = new BencodeWriter().BeginDict().Str("info").BeginDict().Str("name").Str(Album).Str("files").BeginList();

        for (var index = 0; index < Titles.Length; index++)
        {
            writer.BeginDict().Str("length").Int(TrackSize).Str("path").BeginList().Str($"{index + 1:00} - {Titles[index]}.flac").End().End();
        }

        return writer.End().Str("piece length").Int(32_768).End().End().ToArray();
    }

    private static byte[] AlbumNzb() =>
        Nzb([.. Titles.Select((title, index) => ($"{index + 1:00} - {title}.flac", TrackSize)), ("Discovery.par2", 40_000L)]);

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

    private static string WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private async Task SeedQueueItemAsync(string sourceType, ContainerGrab grab)
    {
        using var scope = _services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<WondarrDbContext>();
        database.QueueItems.Add(new QueueItem
        {
            SongId = ++_seeded,
            CandidateId = 999,
            SearchRunId = 999,
            SourceType = sourceType,
            Handle = grab.Serialize(),
            Destination = grab.StagingDir,
            State = QueueItemState.Downloading,
        });
        await database.SaveChangesAsync();
    }

    private async Task MarkDoneAsync(ContainerGrab grab)
    {
        using var scope = _services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<WondarrDbContext>();
        var handle = grab.Serialize();
        var item = await database.QueueItems.SingleAsync(row => row.Handle == handle);
        item.State = QueueItemState.Completed;
        await database.SaveChangesAsync();
    }

    private sealed class SingleClientFactory(IIndexerClient client) : IIndexerClientFactory
    {
        public IIndexerClient GetClient(Indexer indexer) => client;
    }

    private sealed class FakeIndexer : IIndexerClient
    {
        public IndexerDownload Download { get; set; } = new(null, null);

        /// <summary>Thrown by a download instead of answering, when set.</summary>
        public Exception? Failure { get; set; }

        public int Downloads { get; private set; }

        public List<string?> Urls { get; } = [];

        public Task<IReadOnlyList<IndexerRelease>> SearchAsync(Indexer indexer, ReleaseQuery query, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IndexerRelease>>([]);

        public Task<IndexerDownload> DownloadAsync(Indexer indexer, IndexerRelease release, CancellationToken cancellationToken)
        {
            Downloads++;
            Urls.Add(release.DownloadUrl);

            return Failure is { } failure ? Task.FromException<IndexerDownload>(failure) : Task.FromResult(Download);
        }
    }

    /// <summary>One torrent in the fake qBittorrent.</summary>
    private sealed class FakeTorrent(string hash)
    {
        public string Hash { get; } = hash;

        public string? Magnet { get; init; }

        public List<TorrentFileInfo> Files { get; } = [];

        public TorrentStatus Status { get; set; } = TorrentStatus.Stopped;

        public bool HasMetadata { get; set; }

        public bool Started { get; set; }

        public bool Removed { get; set; }

        public bool RemovedWithFiles { get; set; }

        /// <summary>What qBittorrent does when a magnet's metadata arrives under the stop condition.</summary>
        public void DeliverMetadata(string name, string[] titles)
        {
            Files.AddRange(titles.Select((title, index) => new TorrentFileInfo(index, $"{name}/{index + 1:00} - {title}.flac", TrackSize, 0, 1)));
            HasMetadata = true;
            Status = TorrentStatus.Stopped;
        }
    }

    private sealed class FakeTorrents : List<FakeTorrent>, ITorrentClient
    {
        /// <summary>Every priority call, in order.</summary>
        public List<(int[] Indexes, int Priority)> PriorityCalls { get; } = [];

        /// <summary>Every removal, in order.</summary>
        public List<(string Hash, bool DeleteFiles)> Removals { get; } = [];

        /// <summary>The incomplete folder the fake client reports, as Wondarr sees it; null when it keeps none.</summary>
        public string? DownloadPath { get; set; }

        /// <summary>The content path the fake client reports.</summary>
        public string ContentPath { get; set; } = string.Empty;

        public Task AddAsync(DownloadClient client, TorrentAddRequest request, CancellationToken cancellationToken)
        {
            var torrent = new FakeTorrent(request.InfoHash) { Magnet = request.MagnetUrl };

            if (request.TorrentFile is { } file)
            {
                torrent.Files.AddRange(TorrentMetainfo.Parse(file).Files.Select(entry => new TorrentFileInfo(entry.Index, entry.Path, entry.Size, 0, 1)));
                torrent.HasMetadata = true;
            }
            else
            {
                torrent.Status = TorrentStatus.FetchingMetadata;
            }

            Add(torrent);
            return Task.CompletedTask;
        }

        public Task<TorrentInfo?> GetAsync(DownloadClient client, string infoHash, CancellationToken cancellationToken)
        {
            var torrent = Find(infoHash);

            return Task.FromResult(torrent is null
                ? null
                : new TorrentInfo(
                    torrent.Hash,
                    "torrent",
                    torrent.Status,
                    torrent.Files.Count == 0 ? 0 : torrent.Files.Average(file => file.Progress),
                    SavePath,
                    ContentPath,
                    torrent.HasMetadata,
                    null,
                    DownloadPath));
        }

        public Task<IReadOnlyList<TorrentFileInfo>> GetFilesAsync(DownloadClient client, string infoHash, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<TorrentFileInfo>>(Find(infoHash)?.Files.ToList() ?? throw new TorrentNotFoundException());

        public Task SetFilePriorityAsync(DownloadClient client, string infoHash, IReadOnlyCollection<int> fileIndexes, int priority, CancellationToken cancellationToken)
        {
            var files = Find(infoHash)!.Files;
            PriorityCalls.Add(([.. fileIndexes], priority));

            for (var index = 0; index < files.Count; index++)
            {
                if (fileIndexes.Contains(files[index].Index))
                {
                    files[index] = files[index] with { Priority = priority };
                }
            }

            return Task.CompletedTask;
        }

        public Task StartAsync(DownloadClient client, string infoHash, CancellationToken cancellationToken)
        {
            var torrent = Find(infoHash)!;
            torrent.Started = true;
            torrent.Status = TorrentStatus.Downloading;
            return Task.CompletedTask;
        }

        public Task StopAsync(DownloadClient client, string infoHash, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RemoveAsync(DownloadClient client, string infoHash, bool deleteFiles, CancellationToken cancellationToken)
        {
            var torrent = Find(infoHash)!;
            torrent.Removed = true;
            torrent.RemovedWithFiles = deleteFiles;
            Removals.Add((infoHash, deleteFiles));
            Remove(torrent);
            return Task.CompletedTask;
        }

        /// <summary>Where the fake client saves, as Wondarr sees it.</summary>
        public string SavePath { get; set; } = string.Empty;

        private FakeTorrent? Find(string hash) => this.FirstOrDefault(torrent => torrent.Hash == hash);
    }

    /// <summary>
    /// The real disk, except that a file just moved is not there for the next <see cref="FileExists"/>: the wanted
    /// file vanishes from staging between the move and the cleanup.
    /// </summary>
    private sealed class VanishingStagedFileDisk : IDiskOperations
    {
        private readonly DiskOperations _real = new();
        private readonly HashSet<string> _vanished = new(StringComparer.OrdinalIgnoreCase);

        public bool FileExists(string path) => !_vanished.Contains(path) && _real.FileExists(path);

        public bool DirectoryExists(string path) => _real.DirectoryExists(path);

        public void CreateDirectory(string path) => _real.CreateDirectory(path);

        public void CreateEmptyFile(string path) => _real.CreateEmptyFile(path);

        public void WriteNewFile(string path, byte[] bytes) => _real.WriteNewFile(path, bytes);

        public bool HasAnyEntry(string directory) => _real.HasAnyEntry(directory);

        public long GetFileSize(string path) => _real.GetFileSize(path);

        public void MoveFile(string source, string target)
        {
            _real.MoveFile(source, target);
            _vanished.Add(target);
        }

        public void CopyFile(string source, string target) => _real.CopyFile(source, target);

        public bool TryCreateHardLink(string source, string target) => _real.TryCreateHardLink(source, target);

        public void WriteAllBytes(string path, byte[] bytes) => _real.WriteAllBytes(path, bytes);

        public void DeleteFile(string path) => _real.DeleteFile(path);

        public void SetUnixFileMode(string path, UnixFileMode mode) => _real.SetUnixFileMode(path, mode);

        public bool AreSameFile(string first, string second) => _real.AreSameFile(first, second);

        public IEnumerable<string> EnumerateFiles(string directory) => _real.EnumerateFiles(directory);

        public DateTime GetLastWriteTimeUtc(string path) => _real.GetLastWriteTimeUtc(path);

        public void SetLastWriteTimeUtc(string path, DateTime utc) => _real.SetLastWriteTimeUtc(path, utc);

        public void DeleteEmptyDirectory(string path) => _real.DeleteEmptyDirectory(path);
    }

    /// <summary>A logger that keeps each line with its level, so a test can tell a Warning from an Information.</summary>
    private sealed class LevelLogger : Microsoft.Extensions.Logging.ILogger<IndexerSourceProvider>
    {
        public List<(LogLevel Level, string Message)> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add((logLevel, formatter(state, exception)));
    }

    /// <summary>One job in the fake SABnzbd.</summary>
    private sealed class FakeJob(string id)
    {
        public string Id { get; } = id;

        public List<UsenetFileInfo> Files { get; } = [];

        public bool AddedPaused { get; init; }

        public bool Paused { get; set; }

        public UsenetStatus Status { get; set; } = UsenetStatus.Queued;

        public string? Storage { get; set; }

        public bool Removed { get; set; }

        public bool RemovedWithFiles { get; set; }

        /// <summary>Whether the job's folder was still on disk at the moment the client removed the job.</summary>
        public bool FolderThereWhenRemoved { get; set; }

        public void Complete(string folder)
        {
            Status = UsenetStatus.Completed;
            Storage = folder;
        }
    }

    private sealed class FakeUsenet : List<FakeJob>, IUsenetClient
    {
        private readonly Lock _gate = new();

        /// <summary>Makes every resume fail the way a refused call does.</summary>
        public bool FailResume { get; set; }

        /// <summary>Makes listing a job's files fail once the first job is in.</summary>
        public bool FailGetFiles { get; set; }

        /// <summary>Makes every job's file list come back empty, as SABnzbd's does before it has read the NZB.</summary>
        public bool HideFiles { get; set; }

        /// <summary>Makes every add fail the way a refused NZB does.</summary>
        public bool FailAdd { get; set; }

        /// <summary>The folder the fake SABnzbd finishes the category in, as Wondarr sees it; null when it does not say.</summary>
        public string? CompletedFolder { get; set; }

        /// <summary>Makes every removal fail the way a client that refuses does.</summary>
        public bool FailRemove { get; set; }

        /// <summary>Makes asking for the completed folder fail the way an unreachable client does.</summary>
        public bool FailCompletedFolder { get; set; }

        public Task<string?> GetCompletedFolderAsync(DownloadClient client, CancellationToken cancellationToken) =>
            FailCompletedFolder
                ? throw new DownloadClientException("SABnzbd did not answer.")
                : Task.FromResult(CompletedFolder);

        /// <summary>Runs as an add arrives, before it is accepted or refused.</summary>
        public Action? OnAdd { get; set; }

        public Task<string> AddAsync(DownloadClient client, UsenetAddRequest request, CancellationToken cancellationToken)
        {
            OnAdd?.Invoke();

            if (FailAdd)
            {
                throw new DownloadClientException("SABnzbd refused the NZB.");
            }

            // Two grabs of one post can add at once (the NZB tests share a download between them).
            lock (_gate)
            {
                var job = new FakeJob($"SABnzbd_nzo_{Count + 1}") { AddedPaused = request.Paused, Paused = request.Paused };
                using var stream = new MemoryStream(request.NzbFile!);
                job.Files.AddRange(NzbFileList.Parse(stream).Select(file => new UsenetFileInfo($"nzf_{file.Index}", file.FileName ?? "?", file.Size)));
                Add(job);
                return Task.FromResult(job.Id);
            }
        }

        public Task<IReadOnlyList<UsenetFileInfo>> GetFilesAsync(DownloadClient client, string jobId, CancellationToken cancellationToken) =>
            FailGetFiles
                ? throw new DownloadClientException("SABnzbd did not answer.")
                : Task.FromResult<IReadOnlyList<UsenetFileInfo>>(HideFiles ? [] : [.. Find(jobId)!.Files]);

        public Task DeleteFileAsync(DownloadClient client, string jobId, string fileId, CancellationToken cancellationToken)
        {
            Find(jobId)!.Files.RemoveAll(file => file.FileId == fileId);
            return Task.CompletedTask;
        }

        public Task ResumeAsync(DownloadClient client, string jobId, CancellationToken cancellationToken)
        {
            if (FailResume)
            {
                throw new DownloadClientException("SABnzbd refused the resume.");
            }

            var job = Find(jobId)!;
            job.Paused = false;
            job.Status = UsenetStatus.Downloading;
            return Task.CompletedTask;
        }

        public Task<UsenetJobInfo?> GetAsync(DownloadClient client, string jobId, CancellationToken cancellationToken)
        {
            var job = Find(jobId);

            return Task.FromResult(job is null || job.Removed
                ? null
                : new UsenetJobInfo(
                    job.Id,
                    Album,
                    job.Status,
                    job.Status == UsenetStatus.Completed ? 1 : 0.5,
                    100,
                    job.Storage,
                    job.Status == UsenetStatus.Failed ? "Repair failed" : null));
        }

        public Task RemoveAsync(DownloadClient client, string jobId, bool deleteFiles, CancellationToken cancellationToken)
        {
            if (FailRemove)
            {
                throw new DownloadClientException("SABnzbd would not remove the job.");
            }

            var job = Find(jobId)!;
            job.Removed = true;
            job.RemovedWithFiles = deleteFiles;
            job.FolderThereWhenRemoved = job.Storage is not null && Directory.Exists(job.Storage);

            // SABnzbd deletes the files of a failed job only; the folder of a completed job stays where it is.
            return Task.CompletedTask;
        }

        private FakeJob? Find(string id) => this.FirstOrDefault(job => job.Id == id);
    }
}
