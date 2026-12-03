using Wondarr.Core.Metadata;
using Wondarr.Core.Organizer;

namespace Wondarr.Core.Songs.ArtistImages;

/// <summary>One song file of an artist, as far as the local art search needs it.</summary>
/// <param name="Path">The song file's path.</param>
/// <param name="VariousArtists">Whether the song sits on a Various Artists album.</param>
internal sealed record ArtistSongFile(string Path, bool VariousArtists);

/// <summary>
/// Finds artwork that already sits beside the user's music. It only reads, and it only looks inside the
/// library and reference roots it is given: a root's own folder is never searched, so a library's
/// <c>folder.jpg</c> is never taken for one artist's picture, and nothing above or beside a root is read.
/// </summary>
internal static class ArtistLocalArt
{
    /// <summary>How many folders one search looks into at most, so a huge catalogue costs a bounded number of reads.</summary>
    public const int MaxFolders = 25;

    /// <summary>How many song files are opened at most in search of a cover inside them.</summary>
    public const int MaxEmbeddedFiles = 5;

    /// <summary>The biggest local image served, in bytes.</summary>
    public const long MaxBytes = 20L * 1024 * 1024;

    /// <summary>The most directory entries read from one folder.</summary>
    private const int MaxEntries = 2000;

    private static readonly string[] ArtistPictureNames = ["artist", "poster", "folder"];
    private static readonly string[] AlbumCoverNames = ["cover", "folder"];
    private static readonly string[] Extensions = [".jpg", ".png"];

    /// <summary>
    /// Looks for <c>artist</c>, <c>poster</c> or <c>folder</c> (jpg or png) in a folder on a song's path whose name
    /// is the artist's name.
    /// </summary>
    /// <param name="artistName">The artist's name; folders are compared after the usual text folding.</param>
    /// <param name="roots">The library and reference roots.</param>
    /// <param name="songs">The artist's song files.</param>
    /// <returns>The picture, or <see langword="null"/> when there is none.</returns>
    public static LocalImage? FindArtistPicture(string artistName, IReadOnlyList<string> roots, IEnumerable<ArtistSongFile> songs)
    {
        var wanted = FolderNames(artistName);

        if (wanted.Count == 0)
        {
            return null;
        }

        var looked = new HashSet<string>(StringComparer.Ordinal);

        foreach (var song in songs.OrderBy(song => song.Path, StringComparer.Ordinal))
        {
            if (!TryLocate(roots, song.Path, out var root, out var folders))
            {
                continue;
            }

            var folder = root;

            foreach (var name in folders)
            {
                folder = Path.Combine(folder, name);

                if (!wanted.Contains(Fold(name)) || !looked.Add(PathKey(folder)))
                {
                    continue;
                }

                if (looked.Count > MaxFolders)
                {
                    return null;
                }

                if (FindIn(folder, ArtistPictureNames, roots) is { } found)
                {
                    return found;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Looks for <c>cover</c> or <c>folder</c> (jpg or png) in the folder of one of the songs. Albums that are not
    /// Various Artists come first, and the order is by path, so the same request always picks the same cover.
    /// </summary>
    /// <param name="roots">The library and reference roots.</param>
    /// <param name="songs">The artist's song files.</param>
    /// <returns>The cover, or <see langword="null"/> when there is none.</returns>
    public static LocalImage? FindAlbumCover(IReadOnlyList<string> roots, IEnumerable<ArtistSongFile> songs)
    {
        var folders = new Dictionary<string, bool>(StringComparer.Ordinal);

        foreach (var song in songs)
        {
            if (!TryLocate(roots, song.Path, out var root, out var directories) || directories.Count == 0)
            {
                // A song straight in the root has no folder of its own: the root's cover is not this album's.
                continue;
            }

            var folder = Path.Combine([root, .. directories]);

            // One non-Various-Artists song makes the folder a plain album.
            folders[folder] = folders.GetValueOrDefault(folder, true) && song.VariousArtists;
        }

        var ordered = folders
            .OrderBy(entry => entry.Value)
            .ThenBy(entry => entry.Key, StringComparer.Ordinal)
            .Take(MaxFolders);

        foreach (var (folder, _) in ordered)
        {
            if (FindIn(folder, AlbumCoverNames, roots) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>
    /// The song files to look inside for a cover: only files in a root, albums that are not Various Artists first,
    /// and one file per folder, because an album's songs carry the same cover.
    /// </summary>
    /// <param name="roots">The library and reference roots.</param>
    /// <param name="songs">The artist's song files.</param>
    /// <returns>At most <see cref="MaxEmbeddedFiles"/> paths.</returns>
    public static IReadOnlyList<string> EmbeddedCoverCandidates(IReadOnlyList<string> roots, IEnumerable<ArtistSongFile> songs) =>
    [
        .. songs
            .Where(song => TryLocate(roots, song.Path, out _, out _))
            .OrderBy(song => song.VariousArtists)
            .ThenBy(song => song.Path, StringComparer.Ordinal)
            .DistinctBy(song => Path.GetDirectoryName(song.Path), StringComparer.Ordinal)
            .Take(MaxEmbeddedFiles)
            .Select(song => song.Path),
    ];

    /// <summary>
    /// Works out which root a file is under and the folders between the root and the file. The deepest matching
    /// root wins; a file that is not strictly inside any root, or whose path cannot be read, is not located.
    /// </summary>
    private static bool TryLocate(IReadOnlyList<string> roots, string filePath, out string root, out List<string> folders)
    {
        root = string.Empty;
        folders = [];

        try
        {
            var full = Path.GetFullPath(filePath);
            var best = roots
                .Where(candidate => PathRules.IsStrictlyInside(candidate, full))
                .OrderByDescending(candidate => Path.GetFullPath(candidate).Length)
                .FirstOrDefault();

            if (best is null)
            {
                return false;
            }

            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(best));

            var directory = Path.GetDirectoryName(full) ?? root;
            var relative = Path.GetRelativePath(root, directory);

            if (relative != "." && relative.StartsWith("..", StringComparison.Ordinal))
            {
                return false;
            }

            folders = relative == "."
                ? []
                : [.. relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)];

            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>Looks in one folder for the first of <paramref name="names"/> (with a jpg or png extension) that is a usable image.</summary>
    private static LocalImage? FindIn(string folder, string[] names, IReadOnlyList<string> roots)
    {
        Dictionary<string, string> files;

        try
        {
            if (!Directory.Exists(folder))
            {
                return null;
            }

            // Names are compared without regard to case, which a case-sensitive file system would not do for us.
            files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var file in Directory.EnumerateFiles(folder).Take(MaxEntries))
            {
                files.TryAdd(Path.GetFileName(file), file);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // An unmounted share, a missing folder or no permission: no art, not an error.
            return null;
        }

        foreach (var name in names)
        {
            foreach (var extension in Extensions)
            {
                if (files.TryGetValue(name + extension, out var path) && Check(path, roots) is { } image)
                {
                    return image;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Accepts a file only when it is a reasonably small JPEG, PNG or WebP by its bytes and, if it is a link, points
    /// at a place inside one of the roots.
    /// </summary>
    private static LocalImage? Check(string path, IReadOnlyList<string> roots)
    {
        try
        {
            var info = new FileInfo(path);

            if (!info.Exists || info.Length is < ImageSniffer.HeaderLength or > MaxBytes)
            {
                return null;
            }

            if (info.LinkTarget is not null)
            {
                var target = info.ResolveLinkTarget(returnFinalTarget: true);

                if (target is null || !roots.Any(root => PathRules.IsStrictlyInside(root, target.FullName)))
                {
                    return null;
                }
            }

            var header = new byte[ImageSniffer.HeaderLength];

            using (var stream = new FileStream(
                info.FullName,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete))
            {
                stream.ReadExactly(header);
            }

            return ImageSniffer.Sniff(header) is { } sniffed ? new LocalImage(info.FullName, sniffed.ContentType) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// The folded folder names an artist can have: its own name, and what the organiser's naming code makes of it
    /// ("AC/DC" is written as "AC+DC", and a library may use "Beatles, The" or a cleaned name), with and without
    /// ASCII folding. The names come from <see cref="NamingTemplate"/> itself, so its rules are not copied here.
    /// </summary>
    internal static HashSet<string> FolderNames(string artistName)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var values = new NamingValues { ArtistName = artistName, TrackTitle = "x" };

        void Add(string? candidate)
        {
            var folded = candidate is null ? string.Empty : Fold(candidate);

            if (folded.Length > 0)
            {
                names.Add(folded);
            }
        }

        Add(artistName);

        foreach (var template in new[] { "{Artist Name}", "{Artist NameThe}", "{Artist CleanName}" })
        {
            foreach (var asciiFold in new[] { false, true })
            {
                try
                {
                    Add(NamingTemplate.Render(template, values, new NamingOptions(asciiFold)));
                }
                catch (ArgumentException)
                {
                    // A template the naming code refuses gives no name.
                }
            }
        }

        return names;
    }

    /// <summary>A name as folders and artists are compared: without diacritics, ignoring case and outer spaces.</summary>
    internal static string Fold(string name) => TextFolding.RemoveDiacritics(name.Trim()).ToUpperInvariant();

    private static string PathKey(string path) => PathRules.Comparison == StringComparison.Ordinal ? path : path.ToUpperInvariant();
}

/// <summary>An image found on disk.</summary>
/// <param name="Path">Its full path.</param>
/// <param name="ContentType">The media type its bytes show.</param>
internal sealed record LocalImage(string Path, string ContentType);
