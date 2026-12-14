using Wondarr.Core.Domain;
using Wondarr.Core.MediaServers;
using Wondarr.Core.Organizer;

namespace Wondarr.Core.Plex;

/// <summary>
/// Translates a path in Wondarr's file system into the path the Plex Media Server sees. The two
/// differ whenever Plex runs somewhere else — another container, with the library mounted under a
/// different folder — and a refresh with Wondarr's own path silently scans nothing.
/// </summary>
public static class PlexPathMapper
{
    /// <summary>
    /// Maps a library path for the Plex server. Without a configured Plex root, or for a path outside
    /// the library's own root, the path is returned unchanged: guessing would be worse than passing
    /// it through, and the refresh is then logged against the path Plex was actually given.
    /// </summary>
    /// <param name="library">The library the path belongs to.</param>
    /// <param name="localPath">The path as Wondarr sees it.</param>
    /// <returns>The path as the Plex server should see it.</returns>
    public static string ToServerPath(Library library, string localPath)
    {
        ArgumentNullException.ThrowIfNull(library);

        return ServerPathMapper.ToServerPath(library.RootPath, library.PlexLibraryPath, localPath);
    }

    /// <summary>
    /// The reverse of <see cref="ToServerPath"/>: maps a folder the Plex server reports back to the
    /// path Wondarr sees it at.
    /// </summary>
    /// <param name="library">The library whose Plex root the path may sit under.</param>
    /// <param name="serverPath">The path as the Plex server reports it.</param>
    /// <returns>
    /// The path in Wondarr's file system, or <see langword="null"/> when the path is not under the
    /// library's Plex root (or, without a Plex root, not under the library's own root).
    /// </returns>
    public static string? ToLocalPath(Library library, string serverPath)
    {
        ArgumentNullException.ThrowIfNull(library);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverPath);

        var configured = library.PlexLibraryPath;

        if (string.IsNullOrWhiteSpace(configured))
        {
            // Without a Plex root the two sides share their paths.
            return !string.IsNullOrEmpty(library.RootPath) && PathRules.IsInside(library.RootPath, serverPath)
                ? serverPath
                : null;
        }

        var plexRoot = ServerPathMapper.WithoutTrailingSeparators(configured.Trim());
        var normalized = serverPath.Trim();
        var trimmed = normalized.TrimEnd('/', '\\');

        if (trimmed.Length == 0)
        {
            trimmed = normalized;
        }

        // Windows paths are case-insensitive, and so are the ones a Windows Plex server reports.
        var comparison = ServerPathMapper.IsWindowsPath(plexRoot) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (!trimmed.StartsWith(plexRoot, comparison))
        {
            return null;
        }

        var remainder = trimmed[plexRoot.Length..];

        if (remainder.Length == 0)
        {
            return library.RootPath;
        }

        // "…/music2" merely starts with "…/music" and is a different folder.
        if (!plexRoot.EndsWith('/') && !plexRoot.EndsWith('\\') && remainder[0] != '/' && remainder[0] != '\\')
        {
            return null;
        }

        var relative = remainder.TrimStart('/', '\\');

        if (relative.Length == 0)
        {
            return library.RootPath;
        }

        // Only a Windows Plex server writes its folders with backslashes; on any other a backslash is
        // part of a name.
        var slashed = ServerPathMapper.IsWindowsPath(plexRoot) ? relative.Replace('\\', '/') : relative;

        return Path.Combine(library.RootPath ?? string.Empty, slashed.Replace('/', Path.DirectorySeparatorChar));
    }
}
