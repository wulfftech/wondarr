using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Wondarr.Core.Configuration;
using Wondarr.Core.Domain;
using Wondarr.Core.Metadata.Deezer;

namespace Wondarr.Core.Songs.ArtistImages;

/// <summary>An image to serve for an artist.</summary>
/// <param name="Path">The file's full path.</param>
/// <param name="ContentType">The media type to serve it as.</param>
/// <param name="IsLocal">Whether it is the user's own file beside the music, which may change, rather than Wondarr's cached copy.</param>
public sealed record ArtistImageFile(string Path, string ContentType, bool IsLocal);

/// <summary>Deezer photos of artists, kept in a cache folder inside the config directory.</summary>
public interface IArtistPhotoService
{
    /// <summary>Serves the cached Deezer photo of an artist, fetching or refreshing it when it is missing or old.</summary>
    /// <param name="artist">The artist.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <returns>The photo, or <see langword="null"/> when Deezer has none or cannot be reached and nothing is cached.</returns>
    Task<ArtistImageFile?> GetAsync(Artist artist, CancellationToken cancellationToken);
}

/// <summary>
/// What every request for a photo shares: one lock per artist, so a page of posters opened twice downloads each photo
/// once, and the time before a failed artist is tried again.
/// </summary>
public sealed class ArtistPhotoGate
{
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _locks = new();
    private readonly ConcurrentDictionary<long, DateTimeOffset> _failedUntil = new();

    /// <summary>The lock of one artist.</summary>
    /// <param name="artistId">The artist id.</param>
    internal SemaphoreSlim LockOf(long artistId) => _locks.GetOrAdd(artistId, static _ => new SemaphoreSlim(1, 1));

    /// <summary>Whether the last attempt for the artist failed recently enough that Deezer is left alone for now.</summary>
    /// <param name="artistId">The artist id.</param>
    /// <param name="now">The current time.</param>
    internal bool IsBackingOff(long artistId, DateTimeOffset now) =>
        _failedUntil.TryGetValue(artistId, out var until) && until > now;

    /// <summary>Records a failed attempt.</summary>
    /// <param name="artistId">The artist id.</param>
    /// <param name="until">When the next attempt may start.</param>
    internal void BackOff(long artistId, DateTimeOffset until) => _failedUntil[artistId] = until;

    /// <summary>Forgets a failure.</summary>
    /// <param name="artistId">The artist id.</param>
    internal void Clear(long artistId) => _failedUntil.TryRemove(artistId, out _);
}

/// <summary>
/// Looks an artist's photo up on Deezer (by the stored Deezer id, else by an artist search whose name matches the
/// artist's exactly after folding) and keeps it under <c>&lt;config&gt;/cache/artist-images</c>. The cache is not
/// part of a backup (a backup holds the database and <c>config.yml</c> only) and can be deleted at any time.
/// A photo is kept for 30 days and then refreshed; when the refresh fails the old one is still served. "Deezer has
/// no photo" is remembered too, so a page of posters does not ask again on every visit. A Deezer failure is never an
/// error to the caller: it is logged at debug level and the request falls through to the next picture source.
/// </summary>
internal sealed partial class ArtistPhotoService : IArtistPhotoService
{
    /// <summary>How long a photo is served before it is fetched again.</summary>
    public static readonly TimeSpan PhotoLifetime = TimeSpan.FromDays(30);

    /// <summary>How long "Deezer has no photo of this artist" is believed.</summary>
    public static readonly TimeSpan NoPhotoLifetime = TimeSpan.FromDays(7);

    /// <summary>How long an artist is left alone after a failed attempt.</summary>
    public static readonly TimeSpan FailureBackOff = TimeSpan.FromMinutes(15);

    /// <summary>The deadline for one whole lookup and download, Deezer API retries included.</summary>
    public static readonly TimeSpan DefaultLookupTimeout = TimeSpan.FromSeconds(20);

    private readonly TimeSpan _lookupTimeout;

    private const string NoPhotoExtension = ".none";
    private static readonly string[] PhotoExtensions = [".jpg", ".png", ".webp"];

    private readonly IDeezerClient _deezer;
    private readonly IArtistPhotoDownloader _downloader;
    private readonly ArtistPhotoGate _gate;
    private readonly WondarrPaths _paths;
    private readonly TimeProvider _time;
    private readonly ILogger<ArtistPhotoService> _logger;

    /// <summary>Initialises a new instance of the <see cref="ArtistPhotoService"/> class.</summary>
    /// <param name="deezer">The Deezer API client.</param>
    /// <param name="downloader">Downloads the photo.</param>
    /// <param name="gate">The per-artist locks.</param>
    /// <param name="paths">Where the cache folder lives.</param>
    /// <param name="time">The clock.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="lookupTimeout">The deadline for one lookup and download; <see cref="DefaultLookupTimeout"/> when none is given.</param>
    public ArtistPhotoService(
        IDeezerClient deezer,
        IArtistPhotoDownloader downloader,
        ArtistPhotoGate gate,
        WondarrPaths paths,
        TimeProvider time,
        ILogger<ArtistPhotoService> logger,
        TimeSpan? lookupTimeout = null)
    {
        _lookupTimeout = lookupTimeout ?? DefaultLookupTimeout;
        ArgumentNullException.ThrowIfNull(deezer);
        ArgumentNullException.ThrowIfNull(downloader);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _deezer = deezer;
        _downloader = downloader;
        _gate = gate;
        _paths = paths;
        _time = time;
        _logger = logger;
    }

    /// <summary>The folder the photos are cached in.</summary>
    internal string CacheDirectory => Path.Combine(_paths.ConfigDir, "cache", "artist-images");

    /// <inheritdoc />
    public async Task<ArtistImageFile?> GetAsync(Artist artist, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(artist);

        var state = Read(artist.Id);

        if (state.IsFresh)
        {
            return state.Photo;
        }

        if (_gate.IsBackingOff(artist.Id, _time.GetUtcNow()))
        {
            return state.Photo;
        }

        var artistLock = _gate.LockOf(artist.Id);

        await artistLock.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            // Whoever held the lock may just have fetched it: that is the one download.
            state = Read(artist.Id);

            if (state.IsFresh)
            {
                return state.Photo;
            }

            if (_gate.IsBackingOff(artist.Id, _time.GetUtcNow()))
            {
                return state.Photo;
            }

            return await RefreshAsync(artist, state, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            artistLock.Release();
        }
    }

    private async Task<ArtistImageFile?> RefreshAsync(Artist artist, CacheState state, CancellationToken requestToken)
    {
        // One deadline for the whole lookup and download, retries included: a stalled body must not hold the
        // artist's lock. Running into it is a failed attempt; the caller going away is not.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(requestToken);

        deadline.CancelAfter(_lookupTimeout);

        var cancellationToken = deadline.Token;

        try
        {
            var url = await FindPhotoUrlAsync(artist, cancellationToken).ConfigureAwait(false);

            if (url is null)
            {
                if (state.Photo is not null)
                {
                    // Deezer finding nothing now does not make the photo we have wrong: keep it, ask again later.
                    _gate.BackOff(artist.Id, _time.GetUtcNow() + NoPhotoLifetime);

                    return state.Photo;
                }

                // Deezer answered, and it has no photo: remember that instead of asking again.
                WriteNoPhoto(artist.Id);
                _gate.Clear(artist.Id);

                return null;
            }

            var photo = await _downloader.DownloadAsync(url, cancellationToken).ConfigureAwait(false);

            if (photo is null)
            {
                return Failed(artist.Id, state, "the photo was refused");
            }

            var stored = Store(artist.Id, photo);

            _gate.Clear(artist.Id);

            return stored;
        }
        catch (OperationCanceledException) when (requestToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Deezer down, the deadline, a full disk: the next picture source gets its turn.
            LogFailed(artist.Id, exception);

            return Failed(artist.Id, state, "the request failed");
        }
    }

    private ArtistImageFile? Failed(long artistId, CacheState state, string reason)
    {
        LogRefused(artistId, reason);
        _gate.BackOff(artistId, _time.GetUtcNow() + FailureBackOff);

        // A refresh that fails keeps serving what it has.
        return state.Photo;
    }

    /// <summary>The photo URL Deezer has for the artist, or <see langword="null"/> when it has no (real) photo.</summary>
    private async Task<string?> FindPhotoUrlAsync(Artist artist, CancellationToken cancellationToken)
    {
        if (artist.DeezerId is { } deezerId)
        {
            var known = await _deezer.GetArtistAsync(deezerId, cancellationToken).ConfigureAwait(false);

            return known is null ? null : DeezerArtistPictures.BestPhoto(known);
        }

        var wanted = ArtistLocalArt.Fold(artist.Name);

        if (wanted.Length == 0)
        {
            return null;
        }

        var found = await _deezer.SearchArtistsAsync(artist.Name, 5, cancellationToken).ConfigureAwait(false);

        // Deezer ranks by popularity, so its first hit can be a different artist altogether: only a hit whose
        // name is the artist's name counts.
        var hit = found.Data.FirstOrDefault(candidate => ArtistLocalArt.Fold(candidate.Name) == wanted);

        return hit is null ? null : DeezerArtistPictures.BestPhoto(hit);
    }

    private CacheState Read(long artistId)
    {
        var now = _time.GetUtcNow();

        try
        {
            foreach (var extension in PhotoExtensions)
            {
                var path = Path.Combine(CacheDirectory, artistId + extension);
                var info = new FileInfo(path);

                if (info.Exists)
                {
                    var contentType = ImageSniffer.Sniff(Header(path))?.ContentType;

                    if (contentType is not null)
                    {
                        var fresh = now - new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero) < PhotoLifetime;

                        return new CacheState(new ArtistImageFile(info.FullName, contentType, IsLocal: false), fresh);
                    }
                }
            }

            var marker = new FileInfo(Path.Combine(CacheDirectory, artistId + NoPhotoExtension));

            if (marker.Exists && now - new DateTimeOffset(marker.LastWriteTimeUtc, TimeSpan.Zero) < NoPhotoLifetime)
            {
                return new CacheState(null, IsFresh: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // An unreadable cache is an empty one.
        }

        return new CacheState(null, IsFresh: false);
    }

    private static byte[] Header(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var header = new byte[ImageSniffer.HeaderLength];
        var read = stream.Read(header, 0, header.Length);

        return header[..read];
    }

    /// <summary>Writes the photo to a temporary file and moves it into place, so a reader never sees half of one.</summary>
    private ArtistImageFile Store(long artistId, DownloadedPhoto photo)
    {
        Directory.CreateDirectory(CacheDirectory);

        var target = Path.Combine(CacheDirectory, artistId + photo.Image.Extension);
        var temporary = Path.Combine(CacheDirectory, $"{artistId}.{Guid.NewGuid():N}.tmp");

        try
        {
            File.WriteAllBytes(temporary, photo.Bytes);
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            DeleteQuietly(temporary);
        }

        // One file per artist: an older photo of another format, and the "no photo" marker, are now wrong.
        foreach (var extension in PhotoExtensions.Append(NoPhotoExtension))
        {
            var other = Path.Combine(CacheDirectory, artistId + extension);

            if (!string.Equals(other, target, StringComparison.Ordinal))
            {
                DeleteQuietly(other);
            }
        }

        return new ArtistImageFile(target, photo.Image.ContentType, IsLocal: false);
    }

    private void WriteNoPhoto(long artistId)
    {
        try
        {
            Directory.CreateDirectory(CacheDirectory);

            foreach (var extension in PhotoExtensions)
            {
                DeleteQuietly(Path.Combine(CacheDirectory, artistId + extension));
            }

            File.WriteAllBytes(Path.Combine(CacheDirectory, artistId + NoPhotoExtension), []);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogFailed(artistId, exception);
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A leftover file is harmless; the next write replaces it.
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Deezer photo of artist {ArtistId} unavailable: {Reason}")]
    private partial void LogRefused(long artistId, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Deezer photo of artist {ArtistId} could not be fetched")]
    private partial void LogFailed(long artistId, Exception exception);

    private sealed record CacheState(ArtistImageFile? Photo, bool IsFresh);
}
