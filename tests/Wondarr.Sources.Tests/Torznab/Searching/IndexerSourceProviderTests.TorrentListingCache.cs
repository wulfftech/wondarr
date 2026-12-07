using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Wondarr.Sources.Torznab.Indexers;
using Xunit;

namespace Wondarr.Sources.Tests.Torznab.Searching;

/// <summary>A torrent's file list is remembered (M-88), so a repeat search does not download its .torrent again.</summary>
public sealed partial class IndexerSourceProviderTests
{
    private const string CachedTitle = "Daft Punk - Discovery (2001) [FLAC]";

    [Fact]
    public async Task Two_searches_of_the_same_torrent_release_download_its_torrent_once()
    {
        var indexer = CachedTorrentIndexer(_ => new IndexerDownload(AlbumTorrent(CachedTitle), null));
        var provider = Provider(indexer, out _, time: new FakeTimeProvider());

        var first = await provider.SearchAsync(Request(), CancellationToken.None);
        var second = await provider.SearchAsync(Request(), CancellationToken.None);

        indexer.Downloads.Should().Be(1);
        first.Candidates.Should().ContainSingle();
        second.Candidates.Should().ContainSingle().Which.Release!.Files.Should().HaveCount(13);
    }

    [Fact]
    public async Task A_torrent_is_downloaded_again_after_24_hours()
    {
        var time = new FakeTimeProvider();
        var indexer = CachedTorrentIndexer(_ => new IndexerDownload(AlbumTorrent(CachedTitle), null));
        var provider = Provider(indexer, out _, time: time);

        await provider.SearchAsync(Request(), CancellationToken.None);
        time.Advance(TimeSpan.FromHours(23));
        await provider.SearchAsync(Request(), CancellationToken.None);
        indexer.Downloads.Should().Be(1);

        time.Advance(TimeSpan.FromHours(2));
        await provider.SearchAsync(Request(), CancellationToken.None);

        indexer.Downloads.Should().Be(2);
    }

    [Fact]
    public async Task A_failed_torrent_read_is_retried_on_the_next_search()
    {
        var attempts = 0;
        var indexer = CachedTorrentIndexer(_ => ++attempts == 1
            ? throw new IndexerException("The indexer answered 500.")
            : new IndexerDownload(AlbumTorrent(CachedTitle), null));
        var provider = Provider(indexer, out _, time: new FakeTimeProvider());

        var first = await provider.SearchAsync(Request(), CancellationToken.None);
        var second = await provider.SearchAsync(Request(), CancellationToken.None);

        first.Candidates.Should().BeEmpty();
        second.Candidates.Should().ContainSingle();
        indexer.Downloads.Should().Be(2);
    }

    [Fact]
    public async Task Two_indexer_rows_do_not_share_a_torrents_listing()
    {
        var indexer = CachedTorrentIndexer(_ => new IndexerDownload(AlbumTorrent(CachedTitle), null));
        var provider = Provider(indexer, out _, indexerCount: 2, time: new FakeTimeProvider());

        await provider.SearchAsync(Request(), CancellationToken.None);
        await provider.SearchAsync(Request(), CancellationToken.None);

        indexer.Downloads.Should().Be(2, "each row's release is read once, and not again");
    }

    private static FakeIndexerClient CachedTorrentIndexer(Func<IndexerRelease, IndexerDownload> download) =>
        new()
        {
            Answer = query => query.Album == "Discovery"
                ? [Release(CachedTitle, "guid-1", seeders: 12, downloadUrl: "https://indexer.example/dl/1")]
                : [],
            Download = download,
        };
}
