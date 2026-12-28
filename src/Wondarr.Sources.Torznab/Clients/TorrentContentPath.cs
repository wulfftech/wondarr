namespace Wondarr.Sources.Torznab.Clients;

/// <summary>
/// Whether two torrents of one client can hold the same files, told from the content paths the client
/// reports (a file for a torrent of one file, else its folder). Deleting one torrent's data then deletes the
/// other's.
/// </summary>
public static class TorrentContentPath
{
    private static readonly char[] Separators = ['/', '\\'];

    /// <summary>
    /// Whether the paths are equal or one lies inside the other, by whole segments. A path that is missing,
    /// or that cannot be compared as it stands, counts as overlapping; letter case is ignored, because the
    /// client may run on a file system that ignores it.
    /// </summary>
    /// <param name="first">A path as the client reports it, before any remote path mapping.</param>
    /// <param name="second">The path to compare it with.</param>
    public static bool Overlap(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second))
        {
            return true;
        }

        var a = Segments(first);
        var b = Segments(second);

        // The shorter path is the other's parent, or the same path, when all its segments lead the longer one's.
        return a.Contains("..")
            || b.Contains("..")
            || a.Zip(b).All(pair => string.Equals(pair.First, pair.Second, StringComparison.OrdinalIgnoreCase));
    }

    private static List<string> Segments(string path) =>
        [.. path.Split(Separators, StringSplitOptions.RemoveEmptyEntries).Where(segment => segment != ".")];
}
