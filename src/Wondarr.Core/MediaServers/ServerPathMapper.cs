namespace Wondarr.Core.MediaServers;

/// <summary>
/// Translates a path in Wondarr's file system into the path a media server sees, for any server that
/// keeps a library under a root of its own: Plex per library, Jellyfin per library through its path
/// map. The two differ whenever the server runs somewhere else — another container, with the library
/// mounted under a different folder — and a scan request with Wondarr's own path silently scans
/// nothing. Windows and POSIX server paths both work, whatever Wondarr itself runs on.
/// </summary>
internal static class ServerPathMapper
{
    /// <summary>
    /// Maps a path under a library for the server. Without a configured server root, or for a path
    /// outside the library's own root, the path is returned unchanged: guessing would be worse than
    /// passing it through, and the request is then logged against the path the server was actually given.
    /// </summary>
    /// <param name="localRoot">The library root as Wondarr sees it.</param>
    /// <param name="serverRoot">The same folder as the server sees it, or blank when the paths are shared.</param>
    /// <param name="localPath">The path as Wondarr sees it.</param>
    /// <returns>The path as the server should see it.</returns>
    public static string ToServerPath(string? localRoot, string? serverRoot, string localPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localPath);

        if (string.IsNullOrWhiteSpace(serverRoot))
        {
            return localPath;
        }

        var plexRoot = WithoutTrailingSeparators(serverRoot.Trim());
        var separator = SeparatorOf(plexRoot);

        var rawRoot = localRoot ?? string.Empty;
        var root = rawRoot.TrimEnd('/', '\\');

        if (root.Length == 0 && rawRoot.Length == 0)
        {
            // No root at all: nothing says which paths this library owns.
            return localPath;
        }

        string remainder;

        if (root.Length == 0)
        {
            // A root that is nothing but a separator ("/", "\") is the whole file system: the
            // separator belongs to the root itself, so it has already been consumed.
            if (localPath.Length == 0 || localPath[0] != rawRoot[0])
            {
                return localPath;
            }

            remainder = localPath[1..];
        }
        else if (localPath.StartsWith(root, StringComparison.Ordinal))
        {
            remainder = localPath[root.Length..];
        }
        else
        {
            return localPath;
        }

        if (remainder.Length == 0)
        {
            return plexRoot;
        }

        // The root has to end at a separator, whether or not it was written with one: "…/music2"
        // merely starts with "…/music" and is a different folder.
        if (root.Length > 0 && remainder[0] != '/' && remainder[0] != '\\')
        {
            return localPath;
        }

        var relative = TranslateSeparators(remainder.TrimStart('/', '\\'), rawRoot, separator);

        if (relative.Length == 0)
        {
            return plexRoot;
        }

        // A bare drive root ("D:\") already ends with the separator.
        return plexRoot.EndsWith(separator) ? plexRoot + relative : plexRoot + separator + relative;
    }

    /// <summary>
    /// Whether <paramref name="path"/> is <paramref name="location"/> or a folder below it, as the
    /// server writes both. Segment-aware (<c>/music2</c> is not inside <c>/music</c>) and case-aware
    /// the way a Windows path is: a Windows server's paths compare without regard to case, any other
    /// server's compare exactly. Both separators are accepted on a Windows path.
    /// </summary>
    /// <param name="location">A folder the server watches.</param>
    /// <param name="path">The path to test, as the server sees it.</param>
    public static bool IsInside(string? location, string? path)
    {
        if (string.IsNullOrWhiteSpace(location) || string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var windows = IsWindowsPath(location.Trim()) || IsWindowsPath(path.Trim());
        var comparison = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        var root = Normalize(location, windows);
        var candidate = Normalize(path, windows);

        if (root.Length == 0)
        {
            // The location is the whole file system ("/").
            return true;
        }

        if (!candidate.StartsWith(root, comparison))
        {
            return false;
        }

        return candidate.Length == root.Length
            || root.EndsWith('/')
            || candidate[root.Length] == '/';
    }

    /// <summary>
    /// The separator to join with: the server root's own. A drive letter or a backslash anywhere means
    /// the server is on Windows, whatever Wondarr itself runs on.
    /// </summary>
    public static char SeparatorOf(string serverRoot) => IsWindowsPath(serverRoot) ? '\\' : '/';

    /// <summary>Whether a path is written the Windows way: a drive letter, or the start of a UNC path.</summary>
    public static bool IsWindowsPath(string path) =>
        path.Contains('\\') || (path.Length >= 2 && path[1] == ':');

    /// <summary>Trims trailing separators, keeping a bare root such as <c>/</c> or <c>D:\</c> whole.</summary>
    public static string WithoutTrailingSeparators(string serverRoot)
    {
        var trimmed = serverRoot.TrimEnd('/', '\\');

        if (trimmed.Length == 0)
        {
            return serverRoot.Length == 0 ? serverRoot : serverRoot[..1];
        }

        // "D:" is not a folder; the separator has to stay.
        return trimmed.EndsWith(':') ? trimmed + SeparatorOf(trimmed) : trimmed;
    }

    /// <summary>
    /// Rewrites the relative part in the separators the server uses, and only those it really uses
    /// the other way round: a Linux file name may legally contain a backslash, and turning it into a
    /// separator would ask the server to scan a folder that does not exist.
    /// </summary>
    /// <param name="relative">The path below the root, with the root's separator already trimmed.</param>
    /// <param name="localRoot">The library root as Wondarr sees it, which says how it is written.</param>
    /// <param name="separator">The separator the server root is written with.</param>
    private static string TranslateSeparators(string relative, string localRoot, char separator)
    {
        if (separator == '\\')
        {
            // A Windows server root gets a Windows path throughout.
            return relative.Replace('/', '\\');
        }

        return IsWindowsPath(localRoot) ? relative.Replace('\\', '/') : relative;
    }

    /// <summary>Forward slashes throughout (on a Windows path), no trailing separator.</summary>
    private static string Normalize(string path, bool windows)
    {
        var text = path.Trim();

        if (windows)
        {
            text = text.Replace('\\', '/');
        }

        return text.TrimEnd('/');
    }
}
