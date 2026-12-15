using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Wondarr.Core.MediaServers;

/// <summary>Where a Navidrome server is and who signs in to it.</summary>
/// <param name="Server">The server URL.</param>
/// <param name="Username">The user name.</param>
/// <param name="Password">The password. A secret: never logged, never in a URL.</param>
public sealed record NavidromeCredentials(Uri Server, string Username, string Password);

/// <summary>Talks to a Navidrome server through its Subsonic API.</summary>
public interface INavidromeClient
{
    /// <summary>Checks that the server answers and the credentials work.</summary>
    /// <param name="credentials">Where to ask, and as whom.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <exception cref="MediaServerUnauthorizedException">Navidrome refused the credentials.</exception>
    /// <exception cref="MediaServerException">The request failed in any other way.</exception>
    Task<NavidromeServerInfo> PingAsync(NavidromeCredentials credentials, CancellationToken cancellationToken);

    /// <summary>Reads the signed-in user's own account, which says whether it may scan.</summary>
    /// <param name="credentials">Where to ask, and as whom.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    Task<NavidromeUserInfo> GetUserAsync(NavidromeCredentials credentials, CancellationToken cancellationToken);

    /// <summary>Asks whether a scan is running. A scan requested during one would be lost.</summary>
    /// <param name="credentials">Where to ask, and as whom.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    Task<NavidromeScanStatus> GetScanStatusAsync(NavidromeCredentials credentials, CancellationToken cancellationToken);

    /// <summary>Starts a quick scan, which reads only the folders that changed. Can take seconds to answer.</summary>
    /// <param name="credentials">Where to ask, and as whom.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    Task StartScanAsync(NavidromeCredentials credentials, CancellationToken cancellationToken);
}

/// <summary>
/// The Navidrome client. Every call is a <c>POST</c> with a form body, so the user name, the salted
/// token and the salt never sit in a URL; the password itself is never sent, only
/// <c>md5(password + salt)</c> with a new random salt per request, which is what the Subsonic API asks.
/// </summary>
public sealed class NavidromeClient : INavidromeClient
{
    /// <summary>The name of the <see cref="HttpClient"/> this client sends with.</summary>
    public const string ClientName = "navidrome";

    /// <summary>The Subsonic API version Wondarr speaks.</summary>
    public const string ApiVersion = "1.16.1";

    /// <summary>How Wondarr identifies itself to Navidrome.</summary>
    public const string ApplicationName = "wondarr";

    private const string Subject = "The Navidrome server";

    // Subsonic codes: 40 wrong user or password, 41 token auth unsupported, 43 and 44 token or
    // credentials missing or invalid. 50 is "not authorized for this operation": not an admin.
    private static readonly int[] BadCredentialCodes = [40, 41, 43, 44];

    private readonly IHttpClientFactory _factory;

    /// <summary>Initialises a new instance of the <see cref="NavidromeClient"/> class.</summary>
    /// <param name="factory">The factory holding the <c>navidrome</c> client.</param>
    public NavidromeClient(IHttpClientFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);

        _factory = factory;
    }

    /// <inheritdoc />
    public async Task<NavidromeServerInfo> PingAsync(
        NavidromeCredentials credentials,
        CancellationToken cancellationToken)
    {
        using var body = await CallAsync(credentials, "ping", null, cancellationToken).ConfigureAwait(false);

        return new NavidromeServerInfo(Text(body.RootElement, "type"), Text(body.RootElement, "serverVersion"));
    }

    /// <inheritdoc />
    public async Task<NavidromeUserInfo> GetUserAsync(
        NavidromeCredentials credentials,
        CancellationToken cancellationToken)
    {
        using var body = await CallAsync(
                credentials,
                "getUser",
                [new KeyValuePair<string, string>("username", credentials.Username)],
                cancellationToken)
            .ConfigureAwait(false);

        if (!body.RootElement.TryGetProperty("user", out var user) || user.ValueKind != JsonValueKind.Object)
        {
            throw Unreadable("getUser");
        }

        var admin = user.TryGetProperty("adminRole", out var flag) && flag.ValueKind == JsonValueKind.True;

        return new NavidromeUserInfo(Text(user, "username") ?? credentials.Username, admin);
    }

    /// <inheritdoc />
    public async Task<NavidromeScanStatus> GetScanStatusAsync(
        NavidromeCredentials credentials,
        CancellationToken cancellationToken)
    {
        using var body = await CallAsync(credentials, "getScanStatus", null, cancellationToken).ConfigureAwait(false);

        if (!body.RootElement.TryGetProperty("scanStatus", out var status) || status.ValueKind != JsonValueKind.Object)
        {
            throw Unreadable("getScanStatus");
        }

        return new NavidromeScanStatus(
            status.TryGetProperty("scanning", out var scanning) && scanning.ValueKind == JsonValueKind.True);
    }

    /// <inheritdoc />
    public async Task StartScanAsync(NavidromeCredentials credentials, CancellationToken cancellationToken)
    {
        // No fullScan and no target: a quick scan reads only the folders whose contents changed.
        using var body = await CallAsync(credentials, "startScan", null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends one method and returns the <c>subsonic-response</c> object once it says <c>ok</c>.
    /// Navidrome reports errors with HTTP 200 most of the time and sometimes with a 4xx or 5xx that
    /// still carries the envelope, so the envelope is read whatever the status.
    /// </summary>
    private async Task<JsonDocument> CallAsync(
        NavidromeCredentials credentials,
        string method,
        IEnumerable<KeyValuePair<string, string>>? extra,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentException.ThrowIfNullOrWhiteSpace(credentials.Username);
        ArgumentException.ThrowIfNullOrEmpty(credentials.Password);

        var salt = NewSalt();

        var form = new List<KeyValuePair<string, string>>
        {
            new("u", credentials.Username),
            new("t", Token(credentials.Password, salt)),
            new("s", salt),
            new("v", ApiVersion),
            new("c", ApplicationName),
            new("f", "json"),
        };

        if (extra is not null)
        {
            form.AddRange(extra);
        }

        var absolute = credentials.Server.AbsoluteUri;
        var directory = absolute.EndsWith('/') ? credentials.Server : new Uri(absolute + "/", UriKind.Absolute);

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(directory, "rest/" + method))
        {
            Content = new FormUrlEncodedContent(form),
        };

        var http = _factory.CreateClient(ClientName);
        var response = await MediaServerHttp.SendAsync(http, request, Subject, cancellationToken).ConfigureAwait(false);

        var document = TryParseEnvelope(response.Body, out var envelope);

        if (document is null)
        {
            if (response.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw MediaServerHttp.Refused(request, Subject, response.Status);
            }

            if (!response.IsSuccess)
            {
                throw new MediaServerException(
                    $"{Subject} answered {(int)response.Status} for {request.Method} {MediaServerHttp.Path(request)}.");
            }

            throw Unreadable(method);
        }

        using (document)
        {
            var status = Text(envelope, "status");

            if (string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase))
            {
                // Cloned out of the parsed envelope, which is disposed with this scope.
                return JsonDocument.Parse(envelope.GetRawText());
            }

            throw ReadError(envelope, method);
        }
    }

    private static JsonDocument? TryParseEnvelope(string body, out JsonElement envelope)
    {
        envelope = default;

        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        JsonDocument document;

        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }

        if (document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty("subsonic-response", out var inner)
            && inner.ValueKind == JsonValueKind.Object)
        {
            envelope = inner;

            return document;
        }

        document.Dispose();

        return null;
    }

    /// <summary>
    /// Turns a failed envelope into the exception to throw. Only the numeric code is repeated: the
    /// server's own message is response content and stays out of exceptions and logs.
    /// </summary>
    private static MediaServerException ReadError(JsonElement envelope, string method)
    {
        var code = -1;

        if (envelope.TryGetProperty("error", out var error)
            && error.ValueKind == JsonValueKind.Object
            && error.TryGetProperty("code", out var number)
            && number.ValueKind == JsonValueKind.Number
            && number.TryGetInt32(out var parsed))
        {
            code = parsed;
        }

        if (BadCredentialCodes.Contains(code))
        {
            return new MediaServerUnauthorizedException(
                $"{Subject} refused the user name or password for {method} (error {code}).");
        }

        if (code == 50)
        {
            return new MediaServerUnauthorizedException(
                $"{Subject} does not let this user do {method}: the user must be an admin (error 50).");
        }

        return new MediaServerException(
            code < 0
                ? $"{Subject} reported an error for {method}."
                : $"{Subject} reported error {code} for {method}.");
    }

    private static MediaServerException Unreadable(string method) =>
        new($"{Subject} returned an unreadable answer for {method}.");

    /// <summary>A new random salt, 16 lowercase hex characters, for one request.</summary>
    private static string NewSalt() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    /// <summary>The Subsonic token: lowercase hex <c>md5(password + salt)</c>.</summary>
#pragma warning disable CA5351 // Subsonic's token authentication mandates MD5; it is the protocol, not a choice of ours.
    private static string Token(string password, string salt) =>
        Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(password + salt)));
#pragma warning restore CA5351

    private static string? Text(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object
        && parent.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
