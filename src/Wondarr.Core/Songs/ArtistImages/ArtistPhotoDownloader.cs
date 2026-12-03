using System.Net;
using Microsoft.Extensions.Logging;

namespace Wondarr.Core.Songs.ArtistImages;

/// <summary>An image the downloader accepted.</summary>
/// <param name="Bytes">The image bytes.</param>
/// <param name="Image">What the bytes are.</param>
internal sealed record DownloadedPhoto(byte[] Bytes, SniffedImage Image);

/// <summary>Downloads one artist photo from Deezer's image servers, within tight limits.</summary>
internal interface IArtistPhotoDownloader
{
    /// <summary>Fetches the photo at <paramref name="url"/>.</summary>
    /// <param name="url">The photo URL Deezer gave.</param>
    /// <param name="cancellationToken">Cancels the download.</param>
    /// <returns>The photo, or <see langword="null"/> when the URL, a redirect, the size or the content is not acceptable.</returns>
    /// <exception cref="HttpRequestException">The network failed.</exception>
    Task<DownloadedPhoto?> DownloadAsync(string url, CancellationToken cancellationToken);
}

/// <summary>
/// The only code that fetches a picture from the internet for an artist. It follows no redirect it has not
/// checked: every URL must be https on a <c>*.dzcdn.net</c> host (default port, no credentials), the body is cut off
/// at <see cref="MaxBytes"/>, and what is kept has to be a JPEG, PNG or WebP by its bytes. The HTTP client behind
/// it is registered with automatic redirects off, so a redirect is seen here and judged like the first URL.
/// </summary>
internal sealed partial class ArtistPhotoDownloader(IHttpClientFactory httpClientFactory, ILogger<ArtistPhotoDownloader> logger)
    : IArtistPhotoDownloader
{
    /// <summary>The name the photo client is registered under.</summary>
    public const string ClientName = "wondarr-artist-photo";

    /// <summary>How long one download may take.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    /// <summary>The largest photo that is kept, in bytes.</summary>
    public const int MaxBytes = 5 * 1024 * 1024;

    /// <summary>How many redirects are followed.</summary>
    public const int MaxRedirects = 3;

    private const string AllowedHostSuffix = ".dzcdn.net";

    /// <summary>Whether Wondarr may download from <paramref name="uri"/>.</summary>
    /// <param name="uri">The address.</param>
    public static bool IsAllowed(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);

        return uri.IsAbsoluteUri
            && uri.Scheme == Uri.UriSchemeHttps
            && uri.IsDefaultPort
            && string.IsNullOrEmpty(uri.UserInfo)
            && uri.IdnHost.EndsWith(AllowedHostSuffix, StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public async Task<DownloadedPhoto?> DownloadAsync(string url, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var current))
        {
            LogRefused("the address is not a URL");

            return null;
        }

        using var client = httpClientFactory.CreateClient(ClientName);

        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!IsAllowed(current))
            {
                LogHostRefused(current.Host);

                return null;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            using var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                if (response.Headers.Location is not { } location)
                {
                    LogRefused("a redirect without a destination");

                    return null;
                }

                current = location.IsAbsoluteUri ? location : new Uri(current, location);

                continue;
            }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                LogStatusRefused((int)response.StatusCode);

                return null;
            }

            if (response.Content.Headers.ContentLength is { } length && length > MaxBytes)
            {
                LogRefused("the photo is larger than the limit");

                return null;
            }

            var bytes = await ReadBoundedAsync(response, cancellationToken).ConfigureAwait(false);

            if (bytes is null)
            {
                LogRefused("the photo is larger than the limit");

                return null;
            }

            // The declared type is only a claim: what is kept is what the bytes say.
            if (ImageSniffer.Sniff(bytes) is not { } image)
            {
                LogRefused("the bytes are not a JPEG, PNG or WebP");

                return null;
            }

            return new DownloadedPhoto(bytes, image);
        }

        LogRefused("too many redirects");

        return null;
    }

    /// <summary>Reads at most <see cref="MaxBytes"/>, or returns <see langword="null"/> when the body is longer.</summary>
    private static async Task<byte[]?> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

        using var buffer = new MemoryStream();
        var chunk = new byte[81920];

        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);

            if (read == 0)
            {
                return buffer.ToArray();
            }

            if (buffer.Length + read > MaxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Artist photo not downloaded: {Reason}")]
    private partial void LogRefused(string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Artist photo not downloaded: {Host} is not an https Deezer image server")]
    private partial void LogHostRefused(string host);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Artist photo not downloaded: the server answered {StatusCode}")]
    private partial void LogStatusRefused(int statusCode);
}
