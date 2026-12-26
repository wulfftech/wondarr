using System.Globalization;
using Wondarr.Core.Albums;
using Wondarr.Core.Domain;
using Wondarr.Core.Identity;
using Wondarr.Core.Metadata.Deezer;
using Wondarr.Core.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Wondarr.Core.Requests;

/// <summary>What a request names, read from the provider rather than from the caller.</summary>
/// <param name="ReleaseId">The release an album request takes.</param>
/// <param name="Title">The title, or the artist's name.</param>
/// <param name="ArtistCredit">The credit; <see langword="null"/> for an artist.</param>
/// <param name="CoverUrl">The cover or picture.</param>
/// <param name="Songs">The songs, each with the library's copy when it is held or wanted already.</param>
public sealed record RequestTarget(
    string? ReleaseId,
    string Title,
    string? ArtistCredit,
    string? CoverUrl,
    IReadOnlyList<RequestTargetSong> Songs);

/// <summary>One song of a request.</summary>
/// <param name="Title">The title.</param>
/// <param name="MbRecordingId">The lower-case recording MBID, when known.</param>
/// <param name="DeezerId">The Deezer track id, when known.</param>
/// <param name="HeldSongId">The library song that already has a file or is already wanted.</param>
/// <param name="HasFile">Whether that song has a file.</param>
public sealed record RequestTargetSong(
    string Title,
    string? MbRecordingId,
    long? DeezerId,
    long? HeldSongId = null,
    bool HasFile = false);

/// <summary>Looks up what a request names.</summary>
public interface IRequestTargetResolver
{
    /// <summary>Reads the song, album or artist and its songs.</summary>
    /// <param name="kind">What is asked for.</param>
    /// <param name="source"><c>musicbrainz</c> or <c>deezer</c>.</param>
    /// <param name="id">The id at that provider.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The target, or <see langword="null"/> when the provider does not know it or it has no songs.</returns>
    Task<RequestTarget?> ResolveAsync(
        MusicRequestKind kind,
        string source,
        string id,
        CancellationToken cancellationToken);
}

/// <summary>The default <see cref="IRequestTargetResolver"/>.</summary>
public sealed class RequestTargetResolver : IRequestTargetResolver
{
    /// <summary>How many songs an artist request takes.</summary>
    public const int ArtistSongs = 10;

    /// <summary>How many top tracks are read, so ten different titles are left once repeats are dropped.</summary>
    internal const int ArtistTopRead = 30;

    private readonly WondarrDbContext _database;
    private readonly IIdentityResolver _identities;
    private readonly IAlbumService _albums;
    private readonly IDeezerClient _deezer;

    /// <summary>Initialises a new instance of the <see cref="RequestTargetResolver"/> class.</summary>
    /// <param name="database">The Wondarr database.</param>
    /// <param name="identities">Reads a song.</param>
    /// <param name="albums">Reads an album's releases and tracklist.</param>
    /// <param name="deezer">Reads an artist and their top tracks.</param>
    public RequestTargetResolver(
        WondarrDbContext database,
        IIdentityResolver identities,
        IAlbumService albums,
        IDeezerClient deezer)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(identities);
        ArgumentNullException.ThrowIfNull(albums);
        ArgumentNullException.ThrowIfNull(deezer);

        _database = database;
        _identities = identities;
        _albums = albums;
        _deezer = deezer;
    }

    /// <summary>The Cover Art Archive's front cover of a release group; it answers 404 when it has none.</summary>
    /// <param name="releaseGroupId">The release-group MBID.</param>
    public static string ReleaseGroupCover(string releaseGroupId) =>
        $"https://coverartarchive.org/release-group/{releaseGroupId}/front-250";

    /// <inheritdoc />
    public Task<RequestTarget?> ResolveAsync(
        MusicRequestKind kind,
        string source,
        string id,
        CancellationToken cancellationToken) => kind switch
        {
            MusicRequestKind.Song => SongAsync(source, id, cancellationToken),
            MusicRequestKind.Album => AlbumAsync(source, id, cancellationToken),
            _ => ArtistAsync(id, cancellationToken),
        };

    private async Task<RequestTarget?> SongAsync(string source, string id, CancellationToken cancellationToken)
    {
        var recordingId = source == AlbumRef.MusicBrainzSource ? id : null;
        long? deezerId = recordingId is null ? long.Parse(id, CultureInfo.InvariantCulture) : null;
        var identity = await _identities.GetIdentityAsync(recordingId, deezerId, cancellationToken).ConfigureAwait(false);

        if (identity is null)
        {
            return null;
        }

        var song = new RequestTargetSong(
            identity.Title,
            identity.MbRecordingId?.ToLowerInvariant(),
            identity.DeezerId ?? deezerId);
        var songs = await MarkHeldAsync([song], cancellationToken).ConfigureAwait(false);

        return new RequestTarget(null, identity.Title, identity.ArtistCredit, identity.CoverUrl, songs);
    }

    private async Task<RequestTarget?> AlbumAsync(string source, string id, CancellationToken cancellationToken)
    {
        string releaseId;
        string title;
        string? cover = null;
        string? credit = null;

        if (source == AlbumRef.MusicBrainzSource)
        {
            var releases = await _albums.GetReleasesAsync(id, cancellationToken).ConfigureAwait(false);
            var release = releases.FirstOrDefault(candidate => candidate.IsDefault);

            if (release is null)
            {
                return null;
            }

            releaseId = release.Id;
            title = release.Title;
            cover = ReleaseGroupCover(id);
        }
        else
        {
            var album = await _deezer
                .GetAlbumAsync(long.Parse(id, CultureInfo.InvariantCulture), cancellationToken)
                .ConfigureAwait(false);

            if (album is null)
            {
                return null;
            }

            releaseId = id;
            title = album.Title;
            cover = album.CoverMedium;
            credit = album.Artist?.Name;
        }

        var tracks = await _albums
            .GetTracklistAsync(new AlbumRef(source, releaseId), cancellationToken)
            .ConfigureAwait(false);

        // A track without either id cannot be added, here or on the Add songs page.
        var songs = (tracks ?? [])
            .Where(track => track.MbRecordingId is not null || track.DeezerTrackId is not null)
            .Select(track => new RequestTargetSong(
                track.Title,
                track.MbRecordingId?.ToLowerInvariant(),
                track.DeezerTrackId))
            .DistinctBy(song => (song.MbRecordingId, song.DeezerId))
            .ToList();

        if (songs.Count == 0)
        {
            return null;
        }

        // The release list carries no artist; the credit most tracks share is the album's.
        credit ??= tracks!
            .GroupBy(track => track.ArtistCredit, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Count())
            .First().Key;

        return new RequestTarget(
            releaseId,
            title,
            credit,
            cover,
            await MarkHeldAsync(songs, cancellationToken).ConfigureAwait(false));
    }

    private async Task<RequestTarget?> ArtistAsync(string id, CancellationToken cancellationToken)
    {
        var artistId = long.Parse(id, CultureInfo.InvariantCulture);
        var artist = await _deezer.GetArtistAsync(artistId, cancellationToken).ConfigureAwait(false);
        var top = artist is null
            ? null
            : await _deezer.GetArtistTopAsync(artistId, ArtistTopRead, cancellationToken).ConfigureAwait(false);

        // Most played first; a second version of a title already taken is not a different song.
        var songs = (top?.Data ?? [])
            .Where(track => track.Id > 0 && !string.IsNullOrWhiteSpace(track.Title))
            .DistinctBy(track => TextMatching.Normalize(track.TitleShort ?? track.Title), StringComparer.Ordinal)
            .Take(ArtistSongs)
            .Select(track => new RequestTargetSong(track.Title, null, track.Id))
            .ToList();

        return songs.Count == 0
            ? null
            : new RequestTarget(
                null,
                artist!.Name,
                null,
                DeezerArtistPictures.BestPhoto(artist),
                await MarkHeldByNameAsync(artist.Name, songs, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Finds the songs that need no add: those with a file, and those already wanted.</summary>
    private async Task<IReadOnlyList<RequestTargetSong>> MarkHeldAsync(
        IReadOnlyList<RequestTargetSong> songs,
        CancellationToken cancellationToken)
    {
        var recordingIds = songs.Select(song => song.MbRecordingId).OfType<string>().ToList();
        var deezerIds = songs.Select(song => song.DeezerId).OfType<long>().Select(id => (long?)id).ToList();

        var held = await _database.Songs
            .AsNoTracking()
            .Where(song => (song.MbRecordingId != null && recordingIds.Contains(song.MbRecordingId))
                || (song.DeezerId != null && deezerIds.Contains(song.DeezerId)))
            .Where(song => song.File != null || song.Monitored)
            .Select(song => new { song.Id, song.MbRecordingId, song.DeezerId, HasFile = song.File != null })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return
        [
            .. songs.Select(song =>
            {
                var match = held.Find(row =>
                    (song.MbRecordingId is not null && row.MbRecordingId == song.MbRecordingId)
                    || (song.DeezerId is not null && row.DeezerId == song.DeezerId));

                return match is null ? song : song with { HeldSongId = match.Id, HasFile = match.HasFile };
            }),
        ];
    }

    /// <summary>
    /// The same for an artist's top tracks. They carry no ISRC, and a library song found through MusicBrainz
    /// may have no Deezer id, so the artist and title decide when the id does not.
    /// </summary>
    private async Task<IReadOnlyList<RequestTargetSong>> MarkHeldByNameAsync(
        string artist,
        IReadOnlyList<RequestTargetSong> songs,
        CancellationToken cancellationToken)
    {
        var marked = await MarkHeldAsync(songs, cancellationToken).ConfigureAwait(false);
        var artistKey = TextMatching.NormalizeArtist(artist);

        var library = await _database.Songs
            .AsNoTracking()
            .Where(song => song.File != null || song.Monitored)
            .Select(song => new { song.Id, song.Title, Artist = song.PrimaryArtist.Name, HasFile = song.File != null })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var byTitle = library
            .Where(song => TextMatching.NormalizeArtist(song.Artist) == artistKey)
            .GroupBy(song => TextMatching.Normalize(song.Title), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(song => song.HasFile).First(), StringComparer.Ordinal);

        return
        [
            .. marked.Select(song =>
                song.HeldSongId is null && byTitle.TryGetValue(TextMatching.Normalize(song.Title), out var match)
                    ? song with { HeldSongId = match.Id, HasFile = match.HasFile }
                    : song),
        ];
    }
}
