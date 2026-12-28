using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Wondarr.Core.Domain;
using Wondarr.Core.Jobs;
using Wondarr.Core.Organizer;
using Wondarr.Core.Persistence;
using Wondarr.Core.Sources;
using Wondarr.Sources.Torznab.Clients;
using Wondarr.Sources.Torznab.Indexers;
using Wondarr.Sources.Torznab.Searching;
using Xunit;

namespace Wondarr.Sources.Tests.Torznab.Searching;

/// <summary>
/// What a grab writes down about the torrents it adds, and the lock it shares with the task that removes
/// finished ones.
/// </summary>
public sealed partial class IndexerSourceGrabTests
{
    private static readonly DateTimeOffset GrabTime = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(GrabTime);

    [Fact]
    public async Task A_torrent_a_grab_adds_is_written_down_with_the_clients_added_time_whatever_the_setting()
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var addedOn = GrabTime.UtcDateTime.AddSeconds(3);

        await RecordingProvider(new ClockedTorrents(_torrents) { AddedAt = addedOn }).GrabAsync(TorrentCandidate(fileIndex: 2), "wondarr/one", CancellationToken.None);

        var row = (await AddedAsync()).Should().ContainSingle().Subject;
        row.DownloadClientId.Should().Be(1);
        row.InfoHash.Should().Be(_torrents.Single().Hash.ToLowerInvariant());
        row.AddedAt.Should().Be(GrabTime.UtcDateTime);
        row.LastGrabbedAt.Should().Be(GrabTime.UtcDateTime);
        row.ClientAddedAt.Should().Be(addedOn);
        row.Imported.Should().BeFalse();
    }

    [Fact]
    public async Task A_magnet_a_grab_adds_is_written_down()
    {
        var provider = RecordingProvider(new ClockedTorrents(_torrents));

        await provider.GrabAsync(UnlistedCandidate(DownloadProtocol.Torrent, SceneRelease, MagnetOf), "wondarr/one", CancellationToken.None);

        (await AddedAsync()).Should().ContainSingle().Which.InfoHash.Should().Be("0123456789abcdef0123456789abcdef01234567");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_torrent_that_was_already_in_the_client_is_never_written_down(bool releaseCarriesInfoHash)
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var hash = SeedForeignTorrent(started: true);
        var candidate = TorrentCandidate(fileIndex: 2);
        candidate = candidate with { Release = candidate.Release! with { InfoHash = releaseCarriesInfoHash ? hash : null } };

        await RecordingProvider(new ClockedTorrents(_torrents)).GrabAsync(candidate, "wondarr/one", CancellationToken.None);

        (await AddedAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_later_grab_of_a_torrent_wondarr_added_moves_its_last_grab(bool releaseCarriesInfoHash)
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var provider = RecordingProvider(new ClockedTorrents(_torrents));
        await provider.GrabAsync(TorrentCandidate(fileIndex: 2), "wondarr/one", CancellationToken.None);
        _clock.Advance(TimeSpan.FromHours(5));
        var second = TorrentCandidate(fileIndex: 4);
        second = second with { Release = second.Release! with { InfoHash = releaseCarriesInfoHash ? _torrents.Single().Hash : null } };

        await provider.GrabAsync(second, "wondarr/two", CancellationToken.None);

        var row = (await AddedAsync()).Should().ContainSingle().Subject;
        row.AddedAt.Should().Be(GrabTime.UtcDateTime);
        row.LastGrabbedAt.Should().Be(GrabTime.UtcDateTime.AddHours(5));
    }

    [Fact]
    public async Task A_grab_through_a_second_client_row_moves_the_last_grab_of_the_first()
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var provider = RecordingProvider(new ClockedTorrents(_torrents));
        await provider.GrabAsync(TorrentCandidate(fileIndex: 2), "wondarr/one", CancellationToken.None);
        using (var scope = _services.CreateScope())
        {
            // The torrent was added through another row for the same qBittorrent.
            await scope.ServiceProvider.GetRequiredService<WondarrDbContext>().AddedTorrents
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.DownloadClientId, row => row.DownloadClientId + 1));
        }

        _clock.Advance(TimeSpan.FromHours(5));

        await provider.GrabAsync(TorrentCandidate(fileIndex: 4), "wondarr/two", CancellationToken.None);

        (await AddedAsync()).Should().ContainSingle().Which.LastGrabbedAt.Should().Be(GrabTime.UtcDateTime.AddHours(5));
    }

    [Fact]
    public async Task A_torrent_added_again_after_it_was_removed_starts_a_new_row()
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var client = new ClockedTorrents(_torrents) { AddedAt = GrabTime.UtcDateTime };
        var provider = RecordingProvider(client);
        await provider.GrabAsync(TorrentCandidate(fileIndex: 2), "wondarr/one", CancellationToken.None);
        _torrents.Clear();
        _clock.Advance(TimeSpan.FromHours(5));
        client.AddedAt = GrabTime.UtcDateTime.AddHours(5);

        await provider.GrabAsync(TorrentCandidate(fileIndex: 2), "wondarr/two", CancellationToken.None);

        var row = (await AddedAsync()).Should().ContainSingle().Subject;
        row.AddedAt.Should().Be(GrabTime.UtcDateTime.AddHours(5));
        row.ClientAddedAt.Should().Be(GrabTime.UtcDateTime.AddHours(5));
    }

    [Fact]
    public async Task A_torrent_that_could_not_be_set_up_and_was_taken_out_again_has_no_row()
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var candidate = TorrentCandidate(fileIndex: 2);
        candidate = candidate with { Release = candidate.Release! with { Files = [new ContainerFile(0, "Elsewhere/01 - Nope.flac", TrackSize)], FileIndex = 0 } };

        var act = () => RecordingProvider(new ClockedTorrents(_torrents)).GrabAsync(candidate, "wondarr/one", CancellationToken.None);

        await act.Should().ThrowAsync<DownloadClientException>();
        (await AddedAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_magnets_added_time_is_read_by_the_first_poll_that_sees_it_and_a_cancel_drops_the_row()
    {
        var client = new ClockedTorrents(_torrents);
        var provider = RecordingProvider(client);
        var handle = await provider.GrabAsync(UnlistedCandidate(DownloadProtocol.Torrent, SceneRelease, MagnetOf), "wondarr/one", CancellationToken.None);
        client.AddedAt = GrabTime.UtcDateTime.AddSeconds(2);

        await provider.GetStatusAsync(handle, CancellationToken.None);

        (await AddedAsync()).Should().ContainSingle().Which.ClientAddedAt.Should().Be(client.AddedAt);

        await provider.CancelAsync(handle, CancellationToken.None);

        _torrents.Removals.Should().ContainSingle();
        (await AddedAsync()).Should().BeEmpty("a torrent somebody adds after this is not Wondarr's");
    }

    [Fact]
    public async Task A_poll_that_finds_the_torrent_gone_drops_its_row()
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var provider = RecordingProvider(new ClockedTorrents(_torrents));
        var handle = await provider.GrabAsync(TorrentCandidate(fileIndex: 2), "wondarr/one", CancellationToken.None);
        _torrents.Clear();

        (await provider.GetStatusAsync(handle, CancellationToken.None)).State.Should().Be(DownloadState.Failed);

        (await AddedAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_grab_that_reaches_the_torrent_before_the_last_check_keeps_it()
    {
        var (client, store, candidate) = await GivenUpTorrentAsync();
        var grabHasLooked = new TaskCompletionSource();
        var letTheGrabGo = new TaskCompletionSource();
        var lookups = 0;

        // The grab's own lookup, which holds the lock, waits until the sweep has decided to remove.
        client.BeforeGet = async () =>
        {
            if (Interlocked.Increment(ref lookups) == 1)
            {
                grabHasLooked.SetResult();
                await letTheGrabGo.Task;
            }
        };

        var grab = RecordingProvider(client, store).GrabAsync(candidate, "wondarr/two", CancellationToken.None);
        await grabHasLooked.Task;
        var sweep = SweepAsync(client, store);
        await WaitUntilAsync(() => Volatile.Read(ref lookups) == 2);
        letTheGrabGo.SetResult();
        await grab;
        await sweep;

        _torrents.Removals.Should().BeEmpty("the grab said it uses the torrent before the last check");
        _torrents.Should().ContainSingle();
    }

    [Fact]
    public async Task A_grab_that_comes_during_the_last_check_waits_and_adds_the_torrent_again()
    {
        var (client, store, candidate) = await GivenUpTorrentAsync();
        var lookups = 0;
        Task<GrabHandle>? grab = null;

        // The sweep's second lookup is made under the lock; the grab that starts then has to wait for it.
        client.BeforeGet = () =>
        {
            if (Interlocked.Increment(ref lookups) == 2)
            {
                grab = Task.Run(() => RecordingProvider(client, store).GrabAsync(candidate, "wondarr/two", CancellationToken.None));
            }

            return Task.CompletedTask;
        };

        await SweepAsync(client, store);
        await grab!;

        _torrents.Removals.Should().ContainSingle().Which.DeleteFiles.Should().BeTrue();
        _torrents.Should().ContainSingle("the grab found the torrent gone and added it");
        (await AddedAsync()).Should().ContainSingle().Which.AddedAt.Should().Be(_clock.GetUtcNow().UtcDateTime);
    }

    /// <summary>A torrent a grab added an hour ago and whose item failed with part of its data.</summary>
    private async Task<(ClockedTorrents Client, AddedTorrentStore Store, Candidate Candidate)> GivenUpTorrentAsync()
    {
        _indexer.Download = new IndexerDownload(AlbumTorrent(), null);
        var client = new ClockedTorrents(_torrents) { AddedAt = GrabTime.UtcDateTime };
        var store = Store();
        await RecordingProvider(client, store).GrabAsync(TorrentCandidate(fileIndex: 2), "wondarr/one", CancellationToken.None);
        var torrent = _torrents.Single();
        torrent.Files[2] = torrent.Files[2] with { Progress = 0.4 };
        _clock.Advance(TimeSpan.FromHours(1));
        var candidate = TorrentCandidate(fileIndex: 4);

        return (client, store, candidate with { Release = candidate.Release! with { InfoHash = torrent.Hash } });
    }

    private AddedTorrentStore Store() => new(_services.GetRequiredService<IServiceScopeFactory>(), _clock, NullLogger.Instance);

    private IndexerSourceProvider RecordingProvider(ITorrentClient client, AddedTorrentStore? store = null)
    {
        var import = Substitute.For<IOptionsMonitor<ImportOptions>>();
        import.CurrentValue.Returns(new ImportOptions { ContainerStagingPath = StagingRoot });

        return new IndexerSourceProvider(
            DownloadProtocol.Torrent,
            _services.GetRequiredService<IServiceScopeFactory>(),
            new SingleClientFactory(_indexer),
            client,
            _usenet,
            new DiskOperations(),
            import,
            _clock,
            NullLogger<IndexerSourceProvider>.Instance,
            addedTorrents: store ?? Store());
    }

    private async Task SweepAsync(ITorrentClient client, AddedTorrentStore store)
    {
        var import = Substitute.For<IOptionsMonitor<ImportOptions>>();
        import.CurrentValue.Returns(new ImportOptions { RemoveFinishedTorrents = true });
        var handler = new RemoveFinishedTorrentsCommandHandler(
            _services.GetRequiredService<IServiceScopeFactory>(),
            client,
            store,
            import,
            _clock,
            NullLogger<RemoveFinishedTorrentsCommandHandler>.Instance);

        await handler.ExecuteAsync(new CommandContext(1, null, CommandTrigger.Scheduled, _ => Task.CompletedTask), CancellationToken.None);
    }

    private async Task<List<AddedTorrent>> AddedAsync()
    {
        using var scope = _services.CreateScope();

        return await scope.ServiceProvider.GetRequiredService<WondarrDbContext>().AddedTorrents.AsNoTracking().ToListAsync();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        while (!condition())
        {
            await Task.Delay(5, timeout.Token);
        }
    }

    /// <summary>The fake torrents, with the added time a real client reports and a look at each lookup.</summary>
    private sealed class ClockedTorrents(FakeTorrents inner) : ITorrentClient
    {
        public DateTime? AddedAt { get; set; }

        public Func<Task>? BeforeGet { get; set; }

        public async Task<TorrentInfo?> GetAsync(DownloadClient client, string infoHash, CancellationToken cancellationToken)
        {
            if (BeforeGet is { } before)
            {
                await before();
            }

            return await inner.GetAsync(client, infoHash, cancellationToken) is { } info ? info with { AddedAt = AddedAt } : null;
        }

        public Task AddAsync(DownloadClient client, TorrentAddRequest request, CancellationToken cancellationToken) =>
            inner.AddAsync(client, request, cancellationToken);

        public Task<IReadOnlyList<TorrentFileInfo>> GetFilesAsync(DownloadClient client, string infoHash, CancellationToken cancellationToken) =>
            inner.GetFilesAsync(client, infoHash, cancellationToken);

        public Task SetFilePriorityAsync(DownloadClient client, string infoHash, IReadOnlyCollection<int> fileIndexes, int priority, CancellationToken cancellationToken) =>
            inner.SetFilePriorityAsync(client, infoHash, fileIndexes, priority, cancellationToken);

        public Task StartAsync(DownloadClient client, string infoHash, CancellationToken cancellationToken) =>
            inner.StartAsync(client, infoHash, cancellationToken);

        public Task StopAsync(DownloadClient client, string infoHash, CancellationToken cancellationToken) =>
            inner.StopAsync(client, infoHash, cancellationToken);

        /// <summary>Answered here, because the interface's own answer keeps every torrent and would hide what these tests are about.</summary>
        public Task<bool> MayShareFilesAsync(DownloadClient client, string infoHash, CancellationToken cancellationToken) => Task.FromResult(false);

        public Task RemoveAsync(DownloadClient client, string infoHash, bool deleteFiles, CancellationToken cancellationToken) =>
            inner.RemoveAsync(client, infoHash, deleteFiles, cancellationToken);
    }
}
