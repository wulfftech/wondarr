using System.Text.RegularExpressions;
using FluentAssertions;
using Wondarr.Core.Domain;
using Wondarr.Core.Sources;
using Wondarr.Sources.Torznab.Indexers;
using Wondarr.Sources.Torznab.Searching;
using Xunit;

namespace Wondarr.Sources.Tests.Torznab.Searching;

/// <summary>A regex timeout while matching one container's files (M-82): that container is unreadable, the others count.</summary>
public sealed partial class IndexerSourceProviderTests
{
    private const string TimedOutTitle = "Daft Punk - Discovery (2001) [FLAC] timed out";
    private const string GoodTitle = "Daft Punk - Discovery (2001) [FLAC] good";

    [Fact]
    public async Task A_container_whose_matching_times_out_is_unreadable_and_the_other_containers_still_count()
    {
        var indexer = TwoReleases();
        var provider = Provider(indexer, out _, buildCandidate: (protocol, listing, wanted, query, now) =>
            listing.Release.Title == TimedOutTitle
                ? throw new RegexMatchTimeoutException()
                : ContainerCandidates.Build(protocol, listing, wanted, query, now));

        var result = await provider.SearchAsync(Request(), CancellationToken.None);

        result.Candidates.Should().ContainSingle().Which.Release!.Title.Should().Be(GoodTitle);
        result.Message.Should().Contain("1 release(s) could not be read").And.NotContain("did not contain the song");
    }

    [Fact]
    public async Task A_cancellation_while_matching_a_container_still_propagates()
    {
        var provider = Provider(TwoReleases(), out _, buildCandidate: (_, _, _, _, _) => throw new OperationCanceledException());

        var search = provider.SearchAsync(Request(), CancellationToken.None);

        await search.Awaiting(task => task).Should().ThrowAsync<OperationCanceledException>();
    }

    private static FakeIndexerClient TwoReleases()
    {
        var torrent = AlbumTorrent("Daft Punk - Discovery (2001) [FLAC]");

        return new FakeIndexerClient
        {
            Answer = query => query.Album == "Discovery"
                ?
                [
                    Release(TimedOutTitle, "guid-a", seeders: 9, downloadUrl: "https://indexer.example/dl/a"),
                    Release(GoodTitle, "guid-b", seeders: 5, downloadUrl: "https://indexer.example/dl/b"),
                ]
                : [],
            Download = _ => new IndexerDownload(torrent, null),
        };
    }
}
