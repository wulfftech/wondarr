using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Wondarr.Core.Sources;

namespace Wondarr.Sources.Torznab.Indexers;

/// <summary>
/// What a search learned from downloading a release's <c>.torrent</c>: its files, info-hash and size
/// (null files when the download answered with a magnet link instead), kept so the next search of the
/// same release does not download it again.
/// </summary>
/// <param name="Files">The torrent's files, or null when the indexer redirected to a magnet link.</param>
/// <param name="InfoHash">The torrent's info-hash, when known.</param>
/// <param name="TotalSize">The torrent's whole size, when the files are known.</param>
/// <param name="MagnetUrl">The magnet link the download redirected to, when it did.</param>
public sealed record TorrentListing(
    IReadOnlyList<ContainerFile>? Files,
    string? InfoHash,
    long? TotalSize,
    string? MagnetUrl);

/// <summary>
/// The file lists of the <c>.torrent</c> files a search downloaded. Prowlarr logs every download as a
/// grab and some trackers count them against the account, and a song that stays wanted is searched
/// again every few hours, so a release read once is not downloaded again for 24 hours. Memory only: a
/// restart downloads again. Bounded by entry count and by age; the oldest entry goes first.
/// </summary>
/// <remarks>The cache does no I/O, so one short lock covers every operation. A failed read is never put here.</remarks>
public sealed class TorrentListingCache
{
    /// <summary>The most listings the cache holds.</summary>
    public const int DefaultMaxEntries = 2000;

    /// <summary>How long a listing stays in the cache.</summary>
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(24);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _byKey = new(StringComparer.Ordinal);

    // Insertion order, oldest first. Every entry lives equally long, so the oldest is also the first to expire.
    private readonly LinkedList<Entry> _oldestFirst = new();
    private readonly TimeProvider _time;
    private readonly int _maxEntries;
    private readonly TimeSpan _lifetime;

    /// <summary>Initialises a new instance of the <see cref="TorrentListingCache"/> class with the default bounds.</summary>
    /// <param name="time">The clock an entry's age is measured with.</param>
    public TorrentListingCache(TimeProvider time)
        : this(time, DefaultMaxEntries, DefaultLifetime)
    {
    }

    /// <summary>Initialises a new instance of the <see cref="TorrentListingCache"/> class.</summary>
    /// <param name="time">The clock an entry's age is measured with.</param>
    /// <param name="maxEntries">The most listings held.</param>
    /// <param name="lifetime">How long a listing is kept.</param>
    public TorrentListingCache(TimeProvider time, int maxEntries, TimeSpan lifetime)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntries);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lifetime, TimeSpan.Zero);

        _time = time;
        _maxEntries = maxEntries;
        _lifetime = lifetime;
    }

    /// <summary>Gets how many listings are held (expired ones not yet dropped included).</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _byKey.Count;
            }
        }
    }

    /// <summary>
    /// The cache key of a release: the indexer row and the release's stable identity, which is its
    /// info-hash when known, else its guid, else its download link. The link carries the API key, so
    /// only a hash of it is kept; it is still never to be logged. The hashed text says which kind of
    /// identity it is, so one kind can never collide with another.
    /// </summary>
    /// <param name="indexerId">The indexer row the release came from.</param>
    /// <param name="infoHash">The release's info-hash, when known.</param>
    /// <param name="releaseId">The release's guid.</param>
    /// <param name="downloadUrl">The release's download link.</param>
    public static string KeyOf(long indexerId, string? infoHash, string? releaseId, string? downloadUrl)
    {
        var identity = !string.IsNullOrWhiteSpace(infoHash)
            ? string.Concat("h:", infoHash.ToLowerInvariant())
            : !string.IsNullOrWhiteSpace(releaseId)
                ? string.Concat("g:", releaseId)
                : string.Concat("l:", downloadUrl);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));

        return string.Concat(indexerId.ToString(CultureInfo.InvariantCulture), ":", hash);
    }

    /// <summary>Keeps a listing, replacing one under the same key and evicting the oldest while over the bound.</summary>
    /// <param name="key">The key from <see cref="KeyOf"/>.</param>
    /// <param name="listing">The listing a successful read produced.</param>
    public void Put(string key, TorrentListing listing)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(listing);

        lock (_gate)
        {
            DropExpired();

            if (_byKey.TryGetValue(key, out var existing))
            {
                Remove(existing);
            }

            _byKey[key] = _oldestFirst.AddLast(new Entry(key, listing, _time.GetTimestamp()));

            while (_byKey.Count > _maxEntries)
            {
                Remove(_oldestFirst.First!);
            }
        }
    }

    /// <summary>Gets the listing kept under a key, unless it has expired or been evicted.</summary>
    /// <param name="key">The key from <see cref="KeyOf"/>.</param>
    /// <param name="listing">The kept listing.</param>
    public bool TryGet(string key, [NotNullWhen(true)] out TorrentListing? listing)
    {
        ArgumentNullException.ThrowIfNull(key);

        lock (_gate)
        {
            DropExpired();

            if (_byKey.TryGetValue(key, out var node))
            {
                listing = node.Value.Listing;

                return true;
            }
        }

        listing = null;

        return false;
    }

    private void DropExpired()
    {
        var now = _time.GetTimestamp();

        while (_oldestFirst.First is { } oldest && _time.GetElapsedTime(oldest.Value.Added, now) >= _lifetime)
        {
            Remove(oldest);
        }
    }

    private void Remove(LinkedListNode<Entry> node)
    {
        _oldestFirst.Remove(node);
        _byKey.Remove(node.Value.Key);
    }

    // A class, not a record: a record's ToString would print its members.
    private sealed class Entry(string key, TorrentListing listing, long added)
    {
        public string Key { get; } = key;

        public TorrentListing Listing { get; } = listing;

        public long Added { get; } = added;
    }
}
