using Microsoft.EntityFrameworkCore;
using Wondarr.Core.Domain;
using Wondarr.Core.Persistence;

namespace Wondarr.Core.Songs.ArtistImages;

/// <summary>Finds the picture to show for an artist.</summary>
public interface IArtistImageService
{
    /// <summary>
    /// Picks the picture of an artist. With <paramref name="preferLocal"/> the order is an artist picture on disk, an
    /// album cover on disk or inside a song file, then the Deezer photo; without it, the Deezer photo comes first.
    /// </summary>
    /// <param name="artistId">The artist id.</param>
    /// <param name="preferLocal">Whether art beside the music is tried before Deezer.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <returns>The image, or <see langword="null"/> when the artist is unknown or no source has one.</returns>
    Task<ArtistImageFile?> FindAsync(long artistId, bool preferLocal, CancellationToken cancellationToken);
}

/// <summary>
/// Backs <c>GET /api/v1/artist/{id}/image</c>. Local art is worked out from the paths of the artist's own song files
/// (those it is the primary artist of), and only inside the library and reference folders: a file somewhere else, a
/// song straight in a root, or a root's own <c>folder.jpg</c> is never an artist's picture. The last local source is the cover inside the song files.
/// </summary>
public sealed class ArtistImageService : IArtistImageService
{
    /// <summary>How long a search of the disk may take before it counts as "no local art".</summary>
    private static readonly TimeSpan DiskTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How many of an artist's songs are read to find its folders.</summary>
    private const int MaxSongs = 2000;

    /// <summary>How long a request waits for one of the few disk-search slots.</summary>
    private static readonly TimeSpan SlotWait = TimeSpan.FromSeconds(2);

    private static readonly ArtistDiskGate SharedGate = new();

    private readonly WondarrDbContext _database;
    private readonly IArtistPhotoService _photos;
    private readonly ArtistDiskGate _disk;
    private readonly ArtistEmbeddedCovers? _embedded;

    /// <summary>Initialises a new instance of the <see cref="ArtistImageService"/> class.</summary>
    /// <param name="database">The Wondarr database.</param>
    /// <param name="photos">The Deezer photo cache.</param>
    /// <param name="disk">The gate that limits disk searches app-wide; one shared gate when none is given.</param>
    /// <param name="embedded">Reads the covers inside song files; without it they are not looked at.</param>
    public ArtistImageService(
        WondarrDbContext database,
        IArtistPhotoService photos,
        ArtistDiskGate? disk = null,
        ArtistEmbeddedCovers? embedded = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(photos);

        _database = database;
        _photos = photos;
        _disk = disk ?? SharedGate;
        _embedded = embedded;
    }

    /// <inheritdoc />
    public async Task<ArtistImageFile?> FindAsync(long artistId, bool preferLocal, CancellationToken cancellationToken)
    {
        var artist = await _database.Artists
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == artistId, cancellationToken)
            .ConfigureAwait(false);

        if (artist is null)
        {
            return null;
        }

        if (!preferLocal && await _photos.GetAsync(artist, cancellationToken).ConfigureAwait(false) is { } first)
        {
            return first;
        }

        if (await FindLocalAsync(artist, cancellationToken).ConfigureAwait(false) is { } local)
        {
            return local;
        }

        return preferLocal ? await _photos.GetAsync(artist, cancellationToken).ConfigureAwait(false) : null;
    }

    private async Task<ArtistImageFile?> FindLocalAsync(Artist artist, CancellationToken cancellationToken)
    {
        var rows = await _database.Songs
            .AsNoTracking()
            .Where(song => song.PrimaryArtistId == artist.Id && song.File != null)
            .OrderBy(song => song.Id)
            .Select(song => new { song.File!.Path, Various = song.AlbumContext != null && song.AlbumContext.IsVariousArtists })
            .Take(MaxSongs)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (rows.Count == 0)
        {
            return null;
        }

        var roots = (await _database.Libraries.AsNoTracking().Select(library => library.RootPath).ToListAsync(cancellationToken).ConfigureAwait(false))
            .Concat(await _database.ReferenceLibraries.AsNoTracking().Select(reference => reference.RootPath).ToListAsync(cancellationToken).ConfigureAwait(false))
            .Where(root => !string.IsNullOrWhiteSpace(root) && Path.IsPathFullyQualified(root))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (roots.Count == 0)
        {
            return null;
        }

        var songs = rows.Select(row => new ArtistSongFile(row.Path, row.Various)).ToList();

        // The disk can be a network share that has gone away: a few searches at a time, each bounded in time,
        // and "no art" when there is no slot or the search is too slow.
        var found = await _disk.RunAsync(
                () => ArtistLocalArt.FindArtistPicture(artist.Name, roots, songs)
                    ?? ArtistLocalArt.FindAlbumCover(roots, songs)
                    ?? _embedded?.Find(artist.Id, ArtistLocalArt.EmbeddedCoverCandidates(roots, songs)),
                SlotWait,
                DiskTimeout,
                cancellationToken)
            .ConfigureAwait(false);

        return found is null ? null : new ArtistImageFile(found.Path, found.ContentType, IsLocal: true);
    }
}
