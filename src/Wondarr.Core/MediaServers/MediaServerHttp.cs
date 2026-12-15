using System.Net;

namespace Wondarr.Core.MediaServers;

/// <summary>One answer: the status and the body, read (bounded) before the response is disposed.</summary>
/// <param name="Status">The status line.</param>
/// <param name="Body">The response body, or an empty string when there is none.</param>
internal readonly record struct MediaServerResponse(HttpStatusCode Status, string Body)
{
    /// <summary>Whether the status is 2xx.</summary>
    public bool IsSuccess => (int)Status is >= 200 and < 300;
}

/// <summary>
/// Sends media server requests and maps transport failures. Every message here names the method and
/// the path only: no key, password, token or salt, and no response body, ever reaches an exception.
/// </summary>
internal static class MediaServerHttp
{
    /// <summary>The most of a response that is read. A scan and a library list are far smaller.</summary>
    public const int MaxResponseBytes = 1024 * 1024;

    /// <summary>
    /// Sends one request. Only a transport failure, or a body past <see cref="MaxResponseBytes"/>,
    /// throws here: every status is handed back, because Navidrome reports its errors in the body of
    /// a 200 and sometimes of a 4xx, and Jellyfin's callers disagree about what 404 means.
    /// </summary>
    /// <param name="http">The client to send with.</param>
    /// <param name="request">The request to send.</param>
    /// <param name="subject">Who is being called, for example <c>The Jellyfin server</c>.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <exception cref="MediaServerException">The request timed out, could not be made, or was answered with too much.</exception>
    public static async Task<MediaServerResponse> SendAsync(
        HttpClient http,
        HttpRequestMessage request,
        string subject,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(request);

        // HttpClient.Timeout stops at the headers with ResponseHeadersRead, so one linked source covers
        // the headers and the body: a server that drips its body cannot hang the caller.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        if (http.Timeout != Timeout.InfiniteTimeSpan)
        {
            linked.CancelAfter(http.Timeout);
        }

        try
        {
            using var response = await http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token)
                .ConfigureAwait(false);

            var body = await ReadBoundedAsync(response, request, subject, linked.Token).ConfigureAwait(false);

            return new MediaServerResponse(response.StatusCode, body);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The timeout, not the caller's cancellation, which keeps propagating.
            throw new MediaServerException(
                $"{subject} did not answer within {http.Timeout.TotalSeconds:0} seconds.",
                exception);
        }
        catch (HttpRequestException exception)
        {
            throw new MediaServerException($"{subject} could not be reached: {exception.Message}", exception);
        }
    }

    /// <summary>The request's path, without its query.</summary>
    public static string Path(HttpRequestMessage request) =>
        request.RequestUri?.AbsolutePath ?? "the request";

    /// <summary>A refusal of the credentials, worded without any.</summary>
    public static MediaServerUnauthorizedException Refused(
        HttpRequestMessage request,
        string subject,
        HttpStatusCode status) =>
        new($"{subject} refused {request.Method} {Path(request)} with {(int)status}.");

    private static async Task<string> ReadBoundedAsync(
        HttpResponseMessage response,
        HttpRequestMessage request,
        string subject,
        CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is { } declared && declared > MaxResponseBytes)
        {
            throw TooLarge(request, subject);
        }

        try
        {
            await using var stream = await response.Content
                .ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);

            var buffer = new byte[Math.Min(MaxResponseBytes + 1, 81920)];
            using var collected = new MemoryStream();

            while (true)
            {
                var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);

                if (read == 0)
                {
                    break;
                }

                if (collected.Length + read > MaxResponseBytes)
                {
                    throw TooLarge(request, subject);
                }

                collected.Write(buffer, 0, read);
            }

            return System.Text.Encoding.UTF8.GetString(collected.GetBuffer(), 0, (int)collected.Length);
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MediaServerException($"{subject} stopped answering {request.Method} {Path(request)}.", exception);
        }
        catch (HttpRequestException exception)
        {
            throw new MediaServerException($"{subject} could not be read: {exception.Message}", exception);
        }
        catch (IOException exception)
        {
            throw new MediaServerException($"{subject} could not be read for {request.Method} {Path(request)}.", exception);
        }
    }

    private static MediaServerException TooLarge(HttpRequestMessage request, string subject) =>
        new($"{subject} answered {request.Method} {Path(request)} with more than 1 MB.");
}
