using Wondarr.Core.MediaServers;

namespace Wondarr.Api.MediaServers;

/// <summary>Where one Wondarr library lives on the Jellyfin server. A blank path means the same path.</summary>
/// <param name="LibraryId">The Wondarr library.</param>
/// <param name="Path">The library root as Jellyfin sees it.</param>
public sealed record LibraryPathResource(long LibraryId, string Path)
{
    /// <summary>Maps the core mapping onto the resource.</summary>
    /// <param name="mapping">The stored mapping.</param>
    public static LibraryPathResource From(LibraryPathMapping mapping)
    {
        ArgumentNullException.ThrowIfNull(mapping);

        return new LibraryPathResource(mapping.LibraryId, mapping.Path);
    }
}

/// <summary>The Jellyfin connection as the Settings UI reads it. The key is the mask, never the key.</summary>
/// <param name="Configured">Whether a connection is stored.</param>
/// <param name="Url">The server URL.</param>
/// <param name="ApiKey">The mask when a key is stored, otherwise <see langword="null"/>.</param>
/// <param name="Paths">The library roots as Jellyfin sees them.</param>
public sealed record JellyfinResource(bool Configured, string? Url, string? ApiKey, List<LibraryPathResource> Paths)
{
    /// <summary>Maps the service's state onto the resource.</summary>
    /// <param name="state">The state the service reports.</param>
    public static JellyfinResource From(JellyfinState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        return new JellyfinResource(
            state.Configured,
            state.Url,
            state.ApiKey,
            [.. state.Paths.Select(LibraryPathResource.From)]);
    }
}

/// <summary>The Navidrome connection as the Settings UI reads it. The password is the mask, never the password.</summary>
/// <param name="Configured">Whether a connection is stored.</param>
/// <param name="Url">The server URL.</param>
/// <param name="Username">The user name.</param>
/// <param name="Password">The mask when a password is stored, otherwise <see langword="null"/>.</param>
public sealed record NavidromeResource(bool Configured, string? Url, string? Username, string? Password)
{
    /// <summary>Maps the service's state onto the resource.</summary>
    /// <param name="state">The state the service reports.</param>
    public static NavidromeResource From(NavidromeState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        return new NavidromeResource(state.Configured, state.Url, state.Username, state.Password);
    }
}

/// <summary>The autopulse connection as the Settings UI reads it. The password is the mask, never the password.</summary>
/// <param name="Configured">Whether a connection is stored.</param>
/// <param name="Url">The autopulse URL.</param>
/// <param name="Username">The user name, blank when authentication is off.</param>
/// <param name="Password">The mask when a password is stored, otherwise <see langword="null"/>.</param>
/// <param name="Trigger">The name of the <c>manual</c> trigger.</param>
/// <param name="Paths">The library roots as autopulse should be told them.</param>
public sealed record AutopulseResource(
    bool Configured,
    string? Url,
    string? Username,
    string? Password,
    string? Trigger,
    List<LibraryPathResource> Paths)
{
    /// <summary>Maps the service's state onto the resource.</summary>
    /// <param name="state">The state the service reports.</param>
    public static AutopulseResource From(AutopulseState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        return new AutopulseResource(
            state.Configured,
            state.Url,
            state.Username,
            state.Password,
            state.Trigger,
            [.. state.Paths.Select(LibraryPathResource.From)]);
    }
}

/// <summary>The media server connections.</summary>
/// <param name="Jellyfin">The Jellyfin connection.</param>
/// <param name="Navidrome">The Navidrome connection.</param>
/// <param name="Autopulse">The autopulse connection.</param>
public sealed record MediaServerStateResource(
    JellyfinResource Jellyfin,
    NavidromeResource Navidrome,
    AutopulseResource Autopulse);

/// <summary>What a save or a test of the Jellyfin connection carries. The key may be the mask.</summary>
/// <param name="Url">The server URL.</param>
/// <param name="ApiKey">The API key, or the mask to keep the stored one.</param>
/// <param name="Paths">The library roots as Jellyfin sees them.</param>
public sealed record JellyfinUpdateResource(string? Url, string? ApiKey, List<LibraryPathResource>? Paths)
{
    /// <summary>Maps the request onto the core input.</summary>
    public JellyfinInput ToInput() => new(
        Url,
        ApiKey,
        Paths?.Where(path => path is not null)
            .Select(path => new LibraryPathMapping(path.LibraryId, path.Path ?? string.Empty))
            .ToList());
}

/// <summary>What a save or a test of the Navidrome connection carries. The password may be the mask.</summary>
/// <param name="Url">The server URL.</param>
/// <param name="Username">The user name.</param>
/// <param name="Password">The password, or the mask to keep the stored one.</param>
public sealed record NavidromeUpdateResource(string? Url, string? Username, string? Password)
{
    /// <summary>Maps the request onto the core input.</summary>
    public NavidromeInput ToInput() => new(Url, Username, Password);
}

/// <summary>What a save or a test of the autopulse connection carries. The password may be the mask.</summary>
/// <param name="Url">The autopulse URL.</param>
/// <param name="Username">The user name, or blank when authentication is off.</param>
/// <param name="Password">The password, or the mask to keep the stored one.</param>
/// <param name="Trigger">The <c>manual</c> trigger's name, or blank for the default.</param>
/// <param name="Paths">The library roots as autopulse should be told them.</param>
public sealed record AutopulseUpdateResource(
    string? Url,
    string? Username,
    string? Password,
    string? Trigger,
    List<LibraryPathResource>? Paths)
{
    /// <summary>Maps the request onto the core input.</summary>
    public AutopulseInput ToInput() => new(
        Url,
        Username,
        Password,
        Trigger,
        Paths?.Where(path => path is not null)
            .Select(path => new LibraryPathMapping(path.LibraryId, path.Path ?? string.Empty))
            .ToList());
}

/// <summary>A Wondarr library no Jellyfin folder contains.</summary>
/// <param name="LibraryId">The Wondarr library.</param>
/// <param name="Name">Its name.</param>
/// <param name="Path">Its root as Jellyfin would be asked for it.</param>
public sealed record UnmatchedLibraryResource(long LibraryId, string Name, string Path);

/// <summary>The outcome of a connection test. A failure is <c>ok: false</c> with HTTP 200.</summary>
/// <param name="Ok">Whether the server answered and the account may scan.</param>
/// <param name="ServerName">The server's name.</param>
/// <param name="Version">The server's version.</param>
/// <param name="Error">Why not.</param>
/// <param name="UnmatchedLibraries">The libraries no Jellyfin folder contains. Always empty for Navidrome.</param>
public sealed record MediaServerTestResource(
    bool Ok,
    string? ServerName,
    string? Version,
    string? Error,
    List<UnmatchedLibraryResource> UnmatchedLibraries)
{
    /// <summary>Maps the service's result onto the resource.</summary>
    /// <param name="result">The result the service reports.</param>
    public static MediaServerTestResource From(MediaServerTestResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        return new MediaServerTestResource(
            result.Ok,
            result.ServerName,
            result.Version,
            result.Error,
            [.. result.UnmatchedLibraries.Select(library =>
                new UnmatchedLibraryResource(library.LibraryId, library.Name, library.Path))]);
    }
}
