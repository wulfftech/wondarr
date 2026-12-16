using System.Net;
using System.Text;

namespace Wondarr.Core.MediaServers;

/// <summary>An autopulse instance and the trigger Wondarr talks to it through.</summary>
/// <param name="Server">The autopulse URL.</param>
/// <param name="Username">The user name for HTTP Basic, or blank when autopulse has authentication off.</param>
/// <param name="Password">The password. May be empty.</param>
/// <param name="Trigger">The name of the <c>manual</c> trigger, as it is called in autopulse's configuration.</param>
public sealed record AutopulseConnection(Uri Server, string Username, string Password, string Trigger);

/// <summary>Talks to an autopulse instance through its <c>manual</c> trigger.</summary>
public interface IAutopulseClient
{
    /// <summary>Tells autopulse that a folder changed. autopulse queues the scan and answers at once.</summary>
    /// <param name="connection">The instance and trigger.</param>
    /// <param name="path">The folder, as autopulse should be told it.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <exception cref="MediaServerUnauthorizedException">autopulse refused the credentials.</exception>
    /// <exception cref="MediaServerException">The trigger does not exist, or the request failed in any other way.</exception>
    Task NotifyUpdatedAsync(AutopulseConnection connection, string path, CancellationToken cancellationToken);

    /// <summary>
    /// Checks the address, the credentials and the trigger name without queueing a scan.
    /// </summary>
    /// <param name="connection">The instance and trigger.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <exception cref="MediaServerUnauthorizedException">autopulse refused the credentials.</exception>
    /// <exception cref="MediaServerException">The trigger does not exist, or the request failed in any other way.</exception>
    Task CheckAsync(AutopulseConnection connection, CancellationToken cancellationToken);
}

/// <summary>
/// The autopulse client. A scan is <c>GET /triggers/{name}?path=…</c> on a <c>manual</c> trigger, with
/// HTTP Basic when a user name is set. The credentials travel only in the <c>Authorization</c> header.
/// </summary>
/// <remarks>
/// The check cannot be a GET without a path: autopulse parses the query before it looks the trigger up,
/// so a missing path is a 400 whether the trigger exists or not. It is a <c>POST</c> of <c>{}</c>
/// instead: autopulse checks the credentials, then the trigger name (404), and a <c>manual</c> trigger
/// then refuses a body with 400 without queueing anything.
/// </remarks>
public sealed class AutopulseClient : IAutopulseClient
{
    /// <summary>The name of the <see cref="HttpClient"/> this client sends with.</summary>
    public const string ClientName = "autopulse";

    private const string Subject = "autopulse";

    private readonly IHttpClientFactory _factory;

    /// <summary>Initialises a new instance of the <see cref="AutopulseClient"/> class.</summary>
    /// <param name="factory">The factory holding the <c>autopulse</c> client.</param>
    public AutopulseClient(IHttpClientFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);

        _factory = factory;
    }

    /// <inheritdoc />
    public async Task NotifyUpdatedAsync(
        AutopulseConnection connection,
        string path,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        using var request = NewRequest(HttpMethod.Get, connection, $"?path={Uri.EscapeDataString(path)}");

        var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);

        // 200 queued the scan; 204 is autopulse's own filter dropping the path, which is its choice.
        Require(response, request, connection);
    }

    /// <inheritdoc />
    public async Task CheckAsync(AutopulseConnection connection, CancellationToken cancellationToken)
    {
        using var request = NewRequest(HttpMethod.Post, connection, string.Empty);
        request.Content = new StringContent("{}", Encoding.UTF8, "application/json");

        var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);

        // 400 is a manual trigger declining a body: it exists, and nothing was queued. Any other
        // trigger type answers differently, and a trigger that is not manual cannot take a scan.
        if (response.Status == HttpStatusCode.BadRequest)
        {
            return;
        }

        Require(response, request, connection);
    }

    private static HttpRequestMessage NewRequest(HttpMethod method, AutopulseConnection connection, string query)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(connection.Server);
        ArgumentException.ThrowIfNullOrWhiteSpace(connection.Trigger);

        var absolute = connection.Server.AbsoluteUri;
        var directory = absolute.EndsWith('/') ? connection.Server : new Uri(absolute + "/", UriKind.Absolute);

        var request = new HttpRequestMessage(
            method,
            new Uri(directory, $"triggers/{Uri.EscapeDataString(connection.Trigger)}{query}"));

        if (!string.IsNullOrEmpty(connection.Username))
        {
            var credentials = Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{connection.Username}:{connection.Password}"));

            request.Headers.TryAddWithoutValidation("Authorization", $"Basic {credentials}");
        }

        request.Headers.TryAddWithoutValidation("Accept", "application/json");

        return request;
    }

    private async Task<MediaServerResponse> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var http = _factory.CreateClient(ClientName);

        return await MediaServerHttp.SendAsync(http, request, Subject, cancellationToken).ConfigureAwait(false);
    }

    private static void Require(MediaServerResponse response, HttpRequestMessage request, AutopulseConnection connection)
    {
        if (response.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw MediaServerHttp.Refused(request, Subject, response.Status);
        }

        if (response.Status == HttpStatusCode.NotFound)
        {
            throw new MediaServerException($"{Subject} has no trigger named {connection.Trigger}");
        }

        if (!response.IsSuccess)
        {
            throw new MediaServerException(
                $"{Subject} answered {(int)response.Status} for {request.Method} {MediaServerHttp.Path(request)}.");
        }
    }
}
