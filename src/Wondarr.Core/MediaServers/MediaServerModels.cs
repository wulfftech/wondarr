namespace Wondarr.Core.MediaServers;

/// <summary>The media servers Wondarr can ask to scan, besides Plex.</summary>
public enum MediaServerKind
{
    /// <summary>A Jellyfin server.</summary>
    Jellyfin,

    /// <summary>A Navidrome server.</summary>
    Navidrome,

    /// <summary>An autopulse instance, which scans Jellyfin, Plex and the rest on its own host.</summary>
    Autopulse,
}

/// <summary>
/// A media server refused or failed a request. The message names the method and the path, never a
/// key, a password, a token or a response body, so it may be logged and shown as it is.
/// </summary>
public class MediaServerException : Exception
{
    /// <summary>Initialises a new instance of the <see cref="MediaServerException"/> class.</summary>
    /// <param name="message">A description that carries no secret.</param>
    public MediaServerException(string message)
        : base(message)
    {
    }

    /// <summary>Initialises a new instance of the <see cref="MediaServerException"/> class.</summary>
    /// <param name="message">A description that carries no secret.</param>
    /// <param name="innerException">The transport failure behind this one.</param>
    public MediaServerException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The server refused the credentials, or the account may not do what was asked. Retrying cannot help.</summary>
public sealed class MediaServerUnauthorizedException : MediaServerException
{
    /// <summary>Initialises a new instance of the <see cref="MediaServerUnauthorizedException"/> class.</summary>
    /// <param name="message">A description that carries no secret.</param>
    public MediaServerUnauthorizedException(string message)
        : base(message)
    {
    }
}

/// <summary>What a Jellyfin server says about itself.</summary>
/// <param name="ServerName">The name the administrator gave it.</param>
/// <param name="Version">Its version.</param>
public sealed record JellyfinServerInfo(string? ServerName, string? Version);

/// <summary>One Jellyfin library, with the folders it reads.</summary>
/// <param name="Name">The library's name.</param>
/// <param name="CollectionType">Its type (<c>music</c>, <c>movies</c>), or <see langword="null"/> for a mixed one.</param>
/// <param name="Locations">The folders it reads, as the Jellyfin server writes them.</param>
/// <param name="ItemId">The library's item id.</param>
public sealed record JellyfinVirtualFolder(
    string Name,
    string? CollectionType,
    IReadOnlyList<string> Locations,
    string? ItemId);

/// <summary>What a Navidrome server says about itself.</summary>
/// <param name="Type">The server software (<c>navidrome</c>).</param>
/// <param name="ServerVersion">Its version.</param>
public sealed record NavidromeServerInfo(string? Type, string? ServerVersion);

/// <summary>One Navidrome user, as far as Wondarr needs.</summary>
/// <param name="Username">The user name.</param>
/// <param name="AdminRole">Whether the user is an administrator, which scanning needs.</param>
public sealed record NavidromeUserInfo(string Username, bool AdminRole);

/// <summary>Whether Navidrome is scanning right now.</summary>
/// <param name="Scanning">Whether a scan is running.</param>
public sealed record NavidromeScanStatus(bool Scanning);
