namespace Wondarr.Core.Songs.ArtistImages;

/// <summary>The kind of image a run of bytes is, by what the bytes say rather than what anyone claimed.</summary>
/// <param name="Extension">The file extension to store it under, with the dot.</param>
/// <param name="ContentType">The media type to serve it as.</param>
internal sealed record SniffedImage(string Extension, string ContentType);

/// <summary>Recognises the three image formats an artist picture may be: JPEG, PNG and WebP.</summary>
internal static class ImageSniffer
{
    /// <summary>How many leading bytes <see cref="Sniff"/> needs.</summary>
    public const int HeaderLength = 12;

    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] JpegMagic = [0xFF, 0xD8, 0xFF];

    /// <summary>The media type of an extension <see cref="Sniff"/> gives.</summary>
    /// <param name="extension">The extension, with the dot.</param>
    public static string ContentTypeOf(string extension) => extension switch
    {
        ".png" => "image/png",
        ".webp" => "image/webp",
        _ => "image/jpeg",
    };

    /// <summary>Reads the format from the first bytes of a file.</summary>
    /// <param name="header">At least the first <see cref="HeaderLength"/> bytes, or the whole file when shorter.</param>
    /// <returns>The format, or <see langword="null"/> when it is none of the three.</returns>
    public static SniffedImage? Sniff(ReadOnlySpan<byte> header)
    {
        if (header.StartsWith(JpegMagic))
        {
            return new SniffedImage(".jpg", "image/jpeg");
        }

        if (header.StartsWith(PngMagic))
        {
            return new SniffedImage(".png", "image/png");
        }

        // WebP is a RIFF container: "RIFF", a four-byte size, then "WEBP".
        if (header.Length >= HeaderLength
            && header[..4].SequenceEqual("RIFF"u8)
            && header.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            return new SniffedImage(".webp", "image/webp");
        }

        return null;
    }
}
