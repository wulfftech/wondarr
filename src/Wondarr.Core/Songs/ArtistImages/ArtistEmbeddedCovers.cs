using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ATL;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Wondarr.Core.Configuration;

namespace Wondarr.Core.Songs.ArtistImages;

/// <summary>
/// The album cover inside an artist's song files, copied once into <c>&lt;config&gt;/cache/artist-covers</c>. Music
/// often sits on a network share, so the copy is served until the song file changes. The music itself is only read.
/// </summary>
public sealed partial class ArtistEmbeddedCovers
{
    /// <summary>Marks a song file that holds no usable cover, so it is not opened again.</summary>
    private const string NoCoverExtension = ".none";

    private static readonly string[] CoverExtensions = [".jpg", ".png", ".webp"];

    private readonly string _directory;
    private readonly ILogger _logger;

    /// <summary>Initialises a new instance of the <see cref="ArtistEmbeddedCovers"/> class.</summary>
    /// <param name="paths">Where the cache folder lives.</param>
    /// <param name="logger">The logger.</param>
    public ArtistEmbeddedCovers(WondarrPaths paths, ILogger<ArtistEmbeddedCovers>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(paths);

        _directory = Path.Combine(paths.ConfigDir, "cache", "artist-covers");
        _logger = logger ?? NullLogger<ArtistEmbeddedCovers>.Instance;
    }

    /// <summary>Finds the first of <paramref name="files"/> that holds a cover.</summary>
    /// <param name="artistId">The artist the files belong to; one copy is kept per artist.</param>
    /// <param name="files">The song files to try, best first.</param>
    /// <returns>The cached copy of the cover, or <see langword="null"/> when none of the files has one.</returns>
    internal LocalImage? Find(long artistId, IEnumerable<string> files)
    {
        foreach (var file in files)
        {
            try
            {
                if (FindIn(artistId, file) is { } cover)
                {
                    return cover;
                }
            }
            catch (Exception exception)
            {
                // A file ATL cannot read, a share that went away, a full disk: the next file gets its turn.
                LogUnreadable(exception);
            }
        }

        return null;
    }

    private LocalImage? FindIn(long artistId, string file)
    {
        var info = new FileInfo(file);

        if (!info.Exists)
        {
            return null;
        }

        var stamp = string.Create(CultureInfo.InvariantCulture, $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}");
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(stamp)));
        var prefix = string.Create(CultureInfo.InvariantCulture, $"{artistId}-");
        var copy = Path.Combine(_directory, prefix + hash);

        if (File.Exists(copy + NoCoverExtension))
        {
            return null;
        }

        if (CoverExtensions.Select(extension => copy + extension).FirstOrDefault(File.Exists) is { } cached)
        {
            return new LocalImage(cached, ImageSniffer.ContentTypeOf(Path.GetExtension(cached)));
        }

        var pictures = new Track(info.FullName).EmbeddedPictures;
        var picture = pictures.FirstOrDefault(candidate => candidate.PicType == PictureInfo.PIC_TYPE.Front) ?? pictures.FirstOrDefault();
        var bytes = picture?.PictureData;
        var image = bytes is { Length: > 0 and <= (int)ArtistLocalArt.MaxBytes } ? ImageSniffer.Sniff(bytes) : null;

        Directory.CreateDirectory(_directory);

        if (bytes is null || image is null)
        {
            File.WriteAllBytes(copy + NoCoverExtension, []);

            return null;
        }

        var target = copy + image.Extension;
        var temporary = $"{copy}.{Guid.NewGuid():N}.tmp";

        File.WriteAllBytes(temporary, bytes);
        File.Move(temporary, target, overwrite: true);

        // The song file was changed, moved or replaced: copies made from the old one are never asked for again.
        foreach (var old in Directory.EnumerateFiles(_directory, prefix + "*"))
        {
            if (CoverExtensions.Contains(Path.GetExtension(old)) && !string.Equals(old, target, StringComparison.Ordinal))
            {
                File.Delete(old);
            }
        }

        return new LocalImage(target, image.ContentType);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "The cover inside a song file could not be read")]
    private partial void LogUnreadable(Exception exception);
}
