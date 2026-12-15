using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Wondarr.Core.Searching;

namespace Wondarr.Sources.Slskd;

/// <summary>
/// slskd refused to enqueue a download. It is not retried here: a rejection is either a bad request
/// or slskd asking Wondarr to slow down, and both need the caller to decide.
/// </summary>
public sealed class SlskdEnqueueException : Exception
{
    /// <summary>Message used when slskd answers 429.</summary>
    public const string RateLimitedMessage = "slskd is rate limiting enqueues";

    /// <summary>The longest piece of slskd's own text that is quoted back.</summary>
    public const int MaxQuotedMessageLength = 300;

    /// <summary>Initialises a new instance of the <see cref="SlskdEnqueueException"/> class.</summary>
    /// <param name="statusCode">The status slskd answered with.</param>
    /// <param name="message">The message to carry, without the status prefix.</param>
    public SlskdEnqueueException(HttpStatusCode statusCode, string message)
        : base($"slskd refused the enqueue ({statusCode}): {message}")
    {
        StatusCode = statusCode;
    }

    /// <summary>The status slskd answered with.</summary>
    public HttpStatusCode StatusCode { get; }
}

/// <summary>
/// slskd could not reach the peer, so the download never started: the peer is offline, or its address
/// could not be resolved in time. The file is fine and the peer may be back later, so the candidate is
/// not blocklisted, and the search service drops the grab without a failed queue item.
/// </summary>
public sealed class SlskdPeerUnreachableException : Exception, ISourceGrabFailure
{
    /// <summary>Initialises a new instance of the <see cref="SlskdPeerUnreachableException"/> class.</summary>
    /// <param name="statusCode">The status slskd answered with.</param>
    /// <param name="reason">slskd's own text, already bounded.</param>
    public SlskdPeerUnreachableException(HttpStatusCode statusCode, string reason)
        : base($"slskd could not reach the peer ({(int)statusCode}): {reason}")
    {
        StatusCode = statusCode;
    }

    /// <summary>The status slskd answered with.</summary>
    public HttpStatusCode StatusCode { get; }

    /// <inheritdoc />
    bool ISourceGrabFailure.BlocklistCandidate => false;

    /// <inheritdoc />
    bool ISourceGrabFailure.NeverStarted => true;
}

/// <summary>
/// slskd's transfer endpoints. Wondarr only ever downloads, and only ever one file at a time, but
/// every call here is deliberately general: the queue tracker reads transfers it did not enqueue.
/// </summary>
public interface ISlskdTransferApi
{
    /// <summary>Enqueues a batch of downloads (<c>POST /api/v0/transfers/downloads/batches</c>).</summary>
    /// <exception cref="SlskdEnqueueException">slskd refused the batch, or is rate limiting.</exception>
    Task<SlskdEnqueueBatchResponse> EnqueueAsync(
        SlskdEnqueueBatchRequest request,
        CancellationToken cancellationToken);

    /// <summary>Reads one transfer (<c>GET /api/v0/transfers/downloads/{username}/{id}</c>); <c>null</c> when slskd no longer has it.</summary>
    Task<SlskdTransfer?> GetAsync(string username, Guid id, CancellationToken cancellationToken);

    /// <summary>Reads every transfer slskd knows about (<c>GET /api/v0/transfers/downloads</c>).</summary>
    Task<IReadOnlyList<SlskdUserTransfers>> ListAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Asks the peer where the transfer sits in its queue
    /// (<c>GET /api/v0/transfers/downloads/{username}/{id}/position</c>); <c>null</c> when slskd does
    /// not know the transfer or the peer has not answered.
    /// </summary>
    Task<int?> GetPlaceInQueueAsync(string username, Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Cancels a transfer (<c>DELETE /api/v0/transfers/downloads/{username}/{id}?remove=…</c>). A
    /// transfer slskd no longer has is the same outcome as cancelling it.
    /// </summary>
    Task CancelAsync(string username, Guid id, bool remove, CancellationToken cancellationToken);

    /// <summary>
    /// Reads the uploads peers are taking from the share, in progress, queued and finished
    /// (<c>GET /api/v0/transfers/uploads</c>, removed ones left out).
    /// </summary>
    Task<IReadOnlyList<SlskdUserTransfers>> ListUploadsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Cancels an upload (<c>DELETE /api/v0/transfers/uploads/{username}/{id}?remove=false</c>). An
    /// upload slskd no longer has is the same outcome as cancelling it.
    /// </summary>
    Task CancelUploadAsync(string username, Guid id, CancellationToken cancellationToken);
}

/// <inheritdoc />
public sealed class SlskdTransferApi : ISlskdTransferApi
{
    /// <summary>Path of slskd's download-transfer collection (slskd's own API version, not Wondarr's).</summary>
    public const string DownloadsPath = "/api/v0/transfers/downloads";

    /// <summary>Path of slskd's upload-transfer collection.</summary>
    public const string UploadsPath = "/api/v0/transfers/uploads";

    /// <summary>Path batches are created at.</summary>
    public const string BatchesPath = DownloadsPath + "/batches";

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly ISlskdEndpoint _endpoint;

    /// <summary>Initialises a new instance of the <see cref="SlskdTransferApi"/> class.</summary>
    /// <param name="http">The typed client, whose base address is slskd's loopback API.</param>
    /// <param name="endpoint">Where slskd is and how Wondarr authenticates to it.</param>
    public SlskdTransferApi(HttpClient http, ISlskdEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(endpoint);

        _http = http;
        _endpoint = endpoint;
    }

    /// <inheritdoc />
    public async Task<SlskdEnqueueBatchResponse> EnqueueAsync(
        SlskdEnqueueBatchRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var message = await RequestAsync(HttpMethod.Post, BatchesPath, cancellationToken).ConfigureAwait(false);
        message.Content = JsonContent.Create(request, options: SerializerOptions);

        using var response = await SendAsync(message, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new SlskdEnqueueException(HttpStatusCode.TooManyRequests, SlskdEnqueueException.RateLimitedMessage);
        }

        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict)
        {
            throw new SlskdEnqueueException(response.StatusCode, await ReadReasonAsync(response, cancellationToken).ConfigureAwait(false));
        }

        // slskd's TransfersController.EnqueueBatchAsync answers 404 (UserOfflineException) for a peer it
        // knows is offline and 500 (the exception's message) for any other failure, which includes the
        // "wait timed out" when the peer's address cannot be resolved. Only those two are the peer's
        // absence; any other 404 or 500 stays an ordinary failure.
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.InternalServerError)
        {
            var reason = await ReadTextAsync(response, cancellationToken).ConfigureAwait(false);

            if (IsUnreachable(response.StatusCode, reason))
            {
                throw new SlskdPeerUnreachableException(response.StatusCode, reason!);
            }
        }

        // 201: everything enqueued. 207: some of it. 200: none of it — the caller reads Failures.
        if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.MultiStatus)
        {
            var result = await response.Content
                .ReadFromJsonAsync<SlskdEnqueueBatchResponse>(SerializerOptions, cancellationToken)
                .ConfigureAwait(false);

            return result ?? new SlskdEnqueueBatchResponse();
        }

        response.EnsureSuccessStatusCode();

        // Unreachable in practice: EnsureSuccessStatusCode throws for anything not handled above.
        return new SlskdEnqueueBatchResponse();
    }

    /// <inheritdoc />
    public async Task<SlskdTransfer?> GetAsync(string username, Guid id, CancellationToken cancellationToken)
    {
        using var message = await RequestAsync(HttpMethod.Get, TransferPath(username, id), cancellationToken).ConfigureAwait(false);

        using var response = await SendAsync(message, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();

        return await response.Content
            .ReadFromJsonAsync<SlskdTransfer>(SerializerOptions, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SlskdUserTransfers>> ListAsync(CancellationToken cancellationToken)
    {
        using var message = await RequestAsync(HttpMethod.Get, DownloadsPath, cancellationToken).ConfigureAwait(false);

        using var response = await SendAsync(message, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var transfers = await response.Content
            .ReadFromJsonAsync<List<SlskdUserTransfers>>(SerializerOptions, cancellationToken)
            .ConfigureAwait(false);

        return transfers ?? [];
    }

    /// <inheritdoc />
    public async Task<int?> GetPlaceInQueueAsync(string username, Guid id, CancellationToken cancellationToken)
    {
        using var message = await RequestAsync(
            HttpMethod.Get, $"{TransferPath(username, id)}/position", cancellationToken).ConfigureAwait(false);

        using var response = await SendAsync(message, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            // Normally a bare number.
            return JsonSerializer.Deserialize<int?>(body, SerializerOptions);
        }
        catch (JsonException)
        {
            // …but some slskd builds answer with the whole transfer.
            try
            {
                return JsonSerializer.Deserialize<SlskdTransfer>(body, SerializerOptions)?.PlaceInQueue;
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    /// <inheritdoc />
    public async Task CancelAsync(string username, Guid id, bool remove, CancellationToken cancellationToken)
    {
        using var message = await RequestAsync(
            HttpMethod.Delete, $"{TransferPath(username, id)}?remove={(remove ? "true" : "false")}", cancellationToken)
            .ConfigureAwait(false);

        using var response = await SendAsync(message, cancellationToken).ConfigureAwait(false);

        // 204 when it was there, 404 when someone got to it first: both mean it is gone.
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        response.EnsureSuccessStatusCode();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SlskdUserTransfers>> ListUploadsAsync(CancellationToken cancellationToken)
    {
        using var message = await RequestAsync(
            HttpMethod.Get, UploadsPath + "?includeRemoved=false", cancellationToken).ConfigureAwait(false);

        using var response = await SendAsync(message, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var transfers = await response.Content
            .ReadFromJsonAsync<List<SlskdUserTransfers>>(SerializerOptions, cancellationToken)
            .ConfigureAwait(false);

        return transfers ?? [];
    }

    /// <inheritdoc />
    public async Task CancelUploadAsync(string username, Guid id, CancellationToken cancellationToken)
    {
        using var message = await RequestAsync(
            HttpMethod.Delete,
            $"{UploadsPath}/{Uri.EscapeDataString(username)}/{id:D}?remove=false",
            cancellationToken).ConfigureAwait(false);

        using var response = await SendAsync(message, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        response.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// slskd's message for a refused enqueue, when it sent one as a plain JSON string. Anything
    /// else — a problem-details object, an empty body, a wall of text — is dropped rather than
    /// quoted, so a response can never put an unbounded or structured body into an exception.
    /// </summary>
    private static async Task<string> ReadReasonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(body))
        {
            return "the request was rejected";
        }

        try
        {
            var text = JsonSerializer.Deserialize<string>(body, SerializerOptions);

            return text is { Length: > 0 and <= SlskdEnqueueException.MaxQuotedMessageLength }
                ? text
                : "the request was rejected";
        }
        catch (JsonException)
        {
            return "the request was rejected";
        }
    }

    /// <summary>
    /// slskd's text for a failed enqueue: a JSON string or plain text (ASP.NET writes a string result as
    /// <c>text/plain</c>), cut to <see cref="SlskdEnqueueException.MaxQuotedMessageLength"/>; <c>null</c> when empty.
    /// </summary>
    private static async Task<string?> ReadTextAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = (await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)).Trim();

        if (body.Length == 0)
        {
            return null;
        }

        if (body[0] == '"')
        {
            try
            {
                body = JsonSerializer.Deserialize<string>(body, SerializerOptions) ?? body;
            }
            catch (JsonException)
            {
                // Not a JSON string after all: keep the raw text.
            }
        }

        return body.Length <= SlskdEnqueueException.MaxQuotedMessageLength
            ? body
            : body[..SlskdEnqueueException.MaxQuotedMessageLength];
    }

    /// <summary>
    /// A 500 is the peer's absence only when slskd's text is the address-lookup timeout; a 404 only when it
    /// is the user-offline answer. Anything else (a locked database that "timed out") stays an ordinary failure.
    /// </summary>
    private static bool IsUnreachable(HttpStatusCode status, string? reason) =>
        reason is not null
        && status switch
        {
            HttpStatusCode.InternalServerError =>
                reason.Contains("GetUserEndPoint", StringComparison.OrdinalIgnoreCase)
                || reason.Contains("TimeoutException", StringComparison.OrdinalIgnoreCase)
                || reason.Contains("The wait timed out", StringComparison.OrdinalIgnoreCase),
            HttpStatusCode.NotFound =>
                reason.Contains("offline", StringComparison.OrdinalIgnoreCase)
                || reason.Contains("not online", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };

    private static string TransferPath(string username, Guid id) =>
        $"{DownloadsPath}/{Uri.EscapeDataString(username)}/{id:D}";

    /// <summary>
    /// Builds an authenticated request to the endpoint slskd is on. The message is not disposed
    /// here: the caller reads the response's content, which the request's content would take with it.
    /// </summary>
    private async Task<HttpRequestMessage> RequestAsync(
        HttpMethod method,
        string path,
        CancellationToken cancellationToken)
    {
        var (baseAddress, apiKey) = await _endpoint.ResolveAsync(cancellationToken).ConfigureAwait(false);

        var message = new HttpRequestMessage(method, new Uri(baseAddress, path));
        message.Headers.Add(SlskdClient.ApiKeyHeader, apiKey);

        return message;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken cancellationToken) =>
        await _http
            .SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
}
