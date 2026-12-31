using Wondarr.Core.Persistence;

namespace Wondarr.Core.Domain;

/// <summary>Whether a requester's requests wait for the owner.</summary>
public enum RequestApproval
{
    /// <summary>Every request waits for the owner.</summary>
    Ask,

    /// <summary>A request is approved as it arrives.</summary>
    Auto,
}

/// <summary>What a request asks for.</summary>
public enum MusicRequestKind
{
    /// <summary>One song.</summary>
    Song,

    /// <summary>Every song of an album.</summary>
    Album,

    /// <summary>An artist's most played songs.</summary>
    Artist,
}

/// <summary>What the owner has said about a request. Everything later is read from the songs.</summary>
public enum MusicRequestState
{
    /// <summary>Waiting for the owner.</summary>
    Requested,

    /// <summary>Accepted; the songs are being added, or were.</summary>
    Approved,

    /// <summary>Turned down.</summary>
    Declined,
}

/// <summary>
/// A person who may request music, stored in the <c>requester</c> table: somebody who signs in to the request
/// page with Plex (ADR-0015), or a user of the app (ADR-0017). A Plex requester is not an app user: nothing
/// outside <c>/request</c> accepts their session.
/// </summary>
public sealed class Requester : EntityBase
{
    /// <summary>The request page's identity provider: plex.tv.</summary>
    public const string PlexProvider = "plex";

    /// <summary>A user of the app; <see cref="ExternalId"/> is the <see cref="Account"/>'s id.</summary>
    public const string AccountProvider = "account";

    /// <summary>Gets or sets who vouches for the person.</summary>
    public string Provider { get; set; } = PlexProvider;

    /// <summary>Gets or sets the person's id at the provider; unique within it.</summary>
    public string ExternalId { get; set; } = string.Empty;

    /// <summary>Gets or sets the display name, refreshed when they sign in or, for a user of the app, use it.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets whether their requests wait for the owner.</summary>
    public RequestApproval Approval { get; set; } = RequestApproval.Ask;

    /// <summary>Gets or sets how many songs they may request in seven days; 0 is no limit.</summary>
    public int WeeklySongLimit { get; set; }

    /// <summary>Gets or sets a value indicating whether they may request; a Plex requester cannot sign in without it.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Gets or sets the value every session of theirs carries; a new one ends them all.</summary>
    public string SessionStamp { get; set; } = string.Empty;

    /// <summary>Gets or sets when they last used it.</summary>
    public DateTime? LastSeenAt { get; set; }

    /// <summary>Gets or sets their requests.</summary>
    public List<MusicRequest> Requests { get; set; } = [];
}

/// <summary>One request, stored in the <c>music_request</c> table.</summary>
public sealed class MusicRequest : EntityBase
{
    /// <summary>Gets or sets who asked.</summary>
    public long RequesterId { get; set; }

    /// <summary>Gets or sets what was asked for.</summary>
    public MusicRequestKind Kind { get; set; }

    /// <summary>Gets or sets the provider <see cref="SourceId"/> belongs to: <c>musicbrainz</c> or <c>deezer</c>.</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>Gets or sets the recording, release group, track, album or artist id at the provider.</summary>
    public string SourceId { get; set; } = string.Empty;

    /// <summary>Gets or sets the release an album request takes: a release MBID, or the Deezer album id.</summary>
    public string? ReleaseId { get; set; }

    /// <summary>Gets or sets the song or album title, or the artist's name.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the display credit; <see langword="null"/> for an artist.</summary>
    public string? ArtistCredit { get; set; }

    /// <summary>Gets or sets the cover or artist picture at the provider.</summary>
    public string? CoverUrl { get; set; }

    /// <summary>Gets or sets how many songs the request adds, which is what counts against the weekly limit.</summary>
    public int SongCount { get; set; }

    /// <summary>Gets or sets what the owner has said.</summary>
    public MusicRequestState State { get; set; } = MusicRequestState.Requested;

    /// <summary>Gets or sets when it was approved or declined.</summary>
    public DateTime? DecidedAt { get; set; }

    /// <summary>Gets or sets when the add finished.</summary>
    public DateTime? AddedAt { get; set; }

    /// <summary>Gets or sets what went wrong with the add, for the owner only.</summary>
    public string? Message { get; set; }

    /// <summary>Gets or sets who asked.</summary>
    public Requester Requester { get; set; } = null!;

    /// <summary>Gets or sets the songs, fixed when the request was made.</summary>
    public List<MusicRequestItem> Items { get; set; } = [];
}

/// <summary>One song of a request, stored in the <c>music_request_item</c> table.</summary>
public sealed class MusicRequestItem : EntityBase
{
    /// <summary>Gets or sets the request.</summary>
    public long RequestId { get; set; }

    /// <summary>Gets or sets the place in the album or the top list, starting at 0.</summary>
    public int Position { get; set; }

    /// <summary>Gets or sets the song title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the lower-case recording MBID, when known.</summary>
    public string? MbRecordingId { get; set; }

    /// <summary>Gets or sets the Deezer track id, when known.</summary>
    public long? DeezerId { get; set; }

    /// <summary>Gets or sets the library song; <see langword="null"/> before the add, and again when the song is deleted.</summary>
    public long? SongId { get; set; }

    /// <summary>Gets or sets the library song.</summary>
    public Song? Song { get; set; }

    /// <summary>Gets or sets the request.</summary>
    public MusicRequest Request { get; set; } = null!;
}
