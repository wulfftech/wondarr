using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Wondarr.Sources.Torznab.Indexers;
using Xunit;

namespace Wondarr.Sources.Tests.Torznab.Indexers;

/// <summary>The cache of torrent file lists (M-88): its key, its age and size bounds.</summary>
public sealed class TorrentListingCacheTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 7, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Is_bounded_to_2000_listings_for_24_hours_by_default()
    {
        TorrentListingCache.DefaultMaxEntries.Should().Be(2000);
        TorrentListingCache.DefaultLifetime.Should().Be(TimeSpan.FromHours(24));
    }

    [Fact]
    public void Keys_a_release_by_indexer_row_and_info_hash_then_guid_then_link()
    {
        var byHash = TorrentListingCache.KeyOf(1, "ABCDEF", "guid", "https://x/dl?apikey=secret");

        byHash.Should().Be(TorrentListingCache.KeyOf(1, "abcdef", "other-guid", null), "the info-hash wins, whatever its case");
        byHash.Should().NotBe(TorrentListingCache.KeyOf(2, "abcdef", "guid", null), "another indexer row does not share it");
        TorrentListingCache.KeyOf(1, null, "guid", "https://x/a").Should().Be(TorrentListingCache.KeyOf(1, null, "guid", "https://x/b"));
        TorrentListingCache.KeyOf(1, null, null, "https://x/a").Should().NotBe(TorrentListingCache.KeyOf(1, null, null, "https://x/b"));
        byHash.Should().NotContain("secret");
        TorrentListingCache.KeyOf(1, null, null, "https://x/dl?apikey=secret").Should().NotContain("secret");
    }

    [Fact]
    public void Gives_back_what_was_put_and_nothing_for_another_key()
    {
        var cache = new TorrentListingCache(new FakeTimeProvider(Start));
        var listing = new TorrentListing([], "abc", 10, null);

        cache.Put("a", listing);

        cache.TryGet("a", out var found).Should().BeTrue();
        found.Should().BeSameAs(listing);
        cache.TryGet("b", out _).Should().BeFalse();
    }

    [Fact]
    public void Forgets_a_listing_after_its_lifetime()
    {
        var time = new FakeTimeProvider(Start);
        var cache = new TorrentListingCache(time);
        cache.Put("a", new TorrentListing(null, null, null, null));

        time.Advance(TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1));
        cache.TryGet("a", out _).Should().BeTrue();

        time.Advance(TimeSpan.FromSeconds(1));
        cache.TryGet("a", out _).Should().BeFalse();
        cache.Count.Should().Be(0);
    }

    [Fact]
    public void Evicts_the_oldest_listing_when_over_the_size_bound()
    {
        var time = new FakeTimeProvider(Start);
        var cache = new TorrentListingCache(time, 2, TimeSpan.FromHours(24));

        cache.Put("a", new TorrentListing(null, null, null, null));
        time.Advance(TimeSpan.FromMinutes(1));
        cache.Put("b", new TorrentListing(null, null, null, null));
        time.Advance(TimeSpan.FromMinutes(1));
        cache.Put("c", new TorrentListing(null, null, null, null));

        cache.Count.Should().Be(2);
        cache.TryGet("a", out _).Should().BeFalse("the oldest went first");
        cache.TryGet("b", out _).Should().BeTrue();
        cache.TryGet("c", out _).Should().BeTrue();
    }
}
