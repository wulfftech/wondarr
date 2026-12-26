using System.Globalization;
using Wondarr.Core.Albums;
using Wondarr.Core.Domain;
using Wondarr.Core.Identity;
using Wondarr.Core.Metadata;
using Wondarr.Core.Metadata.Deezer;
using Wondarr.Core.Requests;

namespace Wondarr.Api.Requests;

// What the request page is told. Nothing here may name a library song, a path, a quality, a library, another
// person or what went wrong behind the scenes (ADR-0015); RequestPageApiTests holds it to that.

/// <summary>A sign-in that was started.</summary>
/// <param name="AuthUrl">The plex.tv page the browser goes to.</param>
public sealed record SignInStartResource(string AuthUrl);

/// <summary>A sign-in check.</summary>
/// <param name="Status"><c>pending</c>, <c>expired</c>, <c>refused</c> or <c>signedIn</c>.</param>
public sealed record SignInCheckResource(RequesterSignInStatus Status);

/// <summary>The signed-in requester.</summary>
/// <param name="SongsLeft">Songs left this week, or <see langword="null"/> without a limit.</param>
public sealed record MeResource(int? SongsLeft);

/// <summary>One search result.</summary>
/// <param name="Kind">What it is.</param>
/// <param name="Source">Its provider.</param>
/// <param name="Id">Its id there, to request it with.</param>
/// <param name="Title">The title, or the artist's name.</param>
/// <param name="Artist">The credit; <see langword="null"/> for an artist.</param>
/// <param name="CoverUrl">The cover or picture at the provider.</param>
/// <param name="DurationMs">A song's length.</param>
/// <param name="Year">The year of the first release.</param>
/// <param name="Type">An album's type.</param>
/// <param name="Versions">A song's version flags, for example <c>live</c>.</param>
/// <param name="DeezerId">A song's Deezer id, for the preview.</param>
/// <param name="Isrc">A song's ISRC, for the preview.</param>
/// <param name="Status">What it reads as, or <see langword="null"/> when it can be requested.</param>
public sealed record SearchResultResource(
    MusicRequestKind Kind,
    string Source,
    string Id,
    string Title,
    string? Artist,
    string? CoverUrl,
    int? DurationMs,
    string? Year,
    string? Type,
    IReadOnlyList<string> Versions,
    long? DeezerId,
    string? Isrc,
    RequestStatus? Status)
{
    internal static SearchResultResource? From(SongCandidate song)
    {
        var recordingId = string.IsNullOrWhiteSpace(song.MbRecordingId) ? null : song.MbRecordingId.ToLowerInvariant();
        var id = recordingId ?? song.DeezerId?.ToString(CultureInfo.InvariantCulture);

        return id is null
            ? null
            : new SearchResultResource(
                MusicRequestKind.Song,
                recordingId is null ? AlbumRef.DeezerSource : AlbumRef.MusicBrainzSource,
                id,
                song.Title,
                song.ArtistCredit,
                song.CoverUrl,
                song.DurationMs,
                song.FirstReleaseDate is { Length: >= 4 } date ? date[..4] : null,
                null,
                VersionFlagNames.ToWireNames(song.Flags),
                song.DeezerId,
                song.Isrcs.Count > 0 ? song.Isrcs[0] : null,
                null);
    }

    internal static SearchResultResource? From(AlbumSearchResult album)
    {
        var id = album.ReleaseGroupId ?? album.DeezerAlbumId?.ToString(CultureInfo.InvariantCulture);

        return id is null
            ? null
            : new SearchResultResource(
                MusicRequestKind.Album,
                album.Source,
                id,
                album.Title,
                album.Artist,
                album.CoverUrl ?? (album.ReleaseGroupId is null ? null : RequestTargetResolver.ReleaseGroupCover(id)),
                null,
                album.Year,
                album.Type,
                [],
                null,
                null,
                null);
    }

    internal static SearchResultResource From(DeezerArtistSearchHit artist) => new(
        MusicRequestKind.Artist,
        AlbumRef.DeezerSource,
        artist.Id.ToString(CultureInfo.InvariantCulture),
        artist.Name,
        null,
        DeezerArtistPictures.BestPhoto(artist),
        null,
        null,
        null,
        [],
        null,
        null,
        null);

    internal RequestLookup ToLookup() => new(Kind, Source, Id, DeezerId);
}

/// <summary>What to request: only an id. Everything else is looked up.</summary>
/// <param name="Kind">What it is.</param>
/// <param name="Source">Its provider.</param>
/// <param name="Id">Its id there.</param>
public sealed record RequestInputResource(MusicRequestKind Kind, string? Source, string? Id);

/// <summary>How a request ended up.</summary>
/// <param name="Status">What the thing reads as now.</param>
public sealed record RequestAnswerResource(RequestStatus Status);

/// <summary>One of the requester's own requests.</summary>
/// <param name="Id">The request.</param>
/// <param name="Kind">What was asked for.</param>
/// <param name="Title">The title, or the artist's name.</param>
/// <param name="Artist">The credit; <see langword="null"/> for an artist.</param>
/// <param name="CoverUrl">The cover or picture at the provider.</param>
/// <param name="Status">What it reads as.</param>
/// <param name="Have">Songs with a file.</param>
/// <param name="Total">Songs asked for, those that could not be added included.</param>
/// <param name="CreatedAt">When it was made.</param>
public sealed record OwnRequestResource(
    long Id,
    MusicRequestKind Kind,
    string Title,
    string? Artist,
    string? CoverUrl,
    RequestStatus Status,
    int Have,
    int Total,
    DateTime CreatedAt)
{
    internal static OwnRequestResource From(RequestView view) => new(
        view.Request.Id,
        view.Request.Kind,
        view.Request.Title,
        view.Request.ArtistCredit,
        view.Request.CoverUrl,
        view.Status,
        view.Have,
        view.Total,
        view.Request.CreatedAt);
}
