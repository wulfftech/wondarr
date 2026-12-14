using System.Net;
using System.Text;
using System.Text.Json;

namespace Wondarr.Core.MediaServers;

/// <summary>Talks to a Jellyfin server (10.8 to 12) with an API key.</summary>
public interface IJellyfinClient
{
    /// <summary>
    /// Tells Jellyfin that folders changed. One call carries every folder; Jellyfin waits about a
    /// minute before it scans, and a path that no longer exists climbs to its nearest existing parent.
    /// </summary>
    /// <param name="server">The server URL.</param>
    /// <param name="apiKey">The API key.</param>
    /// <param name="paths">The folders, as Jellyfin sees them.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <exception cref="MediaServerUnauthorizedException">Jellyfin refused the key.</exception>
    /// <exception cref="MediaServerException">The request failed in any other way.</exception>
    Task NotifyUpdatedAsync(Uri server, string apiKey, IReadOnlyList<string> paths, CancellationToken cancellationToken);

    /// <summary>Reads the server's name and version. Needs an administrator key.</summary>
    /// <param name="server">The server URL.</param>
    /// <param name="apiKey">The API key.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    Task<JellyfinServerInfo> GetServerInfoAsync(Uri server, string apiKey, CancellationToken cancellationToken);

    /// <summary>Lists the server's libraries and the folders they read. Needs an administrator key.</summary>
    /// <param name="server">The server URL.</param>
    /// <param name="apiKey">The API key.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    Task<IReadOnlyList<JellyfinVirtualFolder>> GetVirtualFoldersAsync(
        Uri server,
        string apiKey,
        CancellationToken cancellationToken);
}

/// <summary>
/// The Jellyfin client. The key travels only in the <c>Authorization: MediaBrowser Token="…"</c>
/// header: the <c>X-Emby-Token</c> forms are off by default since Jellyfin 10.11, and a key in a query
/// string lands in proxy logs.
/// </summary>
public sealed class JellyfinClient : IJellyfinClient
{
    /// <summary>The name of the <see cref="HttpClient"/> this client sends with.</summary>
    public const string ClientName = "jellyfin";

    private const string Subject = "The Jellyfin server";

    private readonly IHttpClientFactory _factory;

    /// <summary>Initialises a new instance of the <see cref="JellyfinClient"/> class.</summary>
    /// <param name="factory">The factory holding the <c>jellyfin</c> client.</param>
    public JellyfinClient(IHttpClientFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);

        _factory = factory;
    }

    /// <inheritdoc />
    public async Task NotifyUpdatedAsync(
        Uri server,
        string apiKey,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(paths);

        var body = JsonSerializer.Serialize(new
        {
            Updates = paths.Select(path => new { Path = path, UpdateType = "Modified" }).ToList(),
        });

        using var request = NewRequest(HttpMethod.Post, server, "Library/Media/Updated", apiKey);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");

        var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);

        // 204 is the documented answer; any 2xx took the request.
        Require(response, request);
    }

    /// <inheritdoc />
    public async Task<JellyfinServerInfo> GetServerInfoAsync(
        Uri server,
        string apiKey,
        CancellationToken cancellationToken)
    {
        using var request = NewRequest(HttpMethod.Get, server, "System/Info", apiKey);

        var body = Require(await SendAsync(request, cancellationToken).ConfigureAwait(false), request);

        using var document = Parse(body, request);

        return new JellyfinServerInfo(
            Text(document.RootElement, "ServerName"),
            Text(document.RootElement, "Version"));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<JellyfinVirtualFolder>> GetVirtualFoldersAsync(
        Uri server,
        string apiKey,
        CancellationToken cancellationToken)
    {
        using var request = NewRequest(HttpMethod.Get, server, "Library/VirtualFolders", apiKey);

        var body = Require(await SendAsync(request, cancellationToken).ConfigureAwait(false), request);

        using var document = Parse(body, request);

        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw Unreadable(request);
        }

        var folders = new List<JellyfinVirtualFolder>();

        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var locations = new List<string>();

            if (item.TryGetProperty("Locations", out var array) && array.ValueKind == JsonValueKind.Array)
            {
                locations.AddRange(array.EnumerateArray()
                    .Where(location => location.ValueKind == JsonValueKind.String)
                    .Select(location => location.GetString()!)
                    .Where(location => location.Length > 0));
            }

            folders.Add(new JellyfinVirtualFolder(
                Text(item, "Name") ?? string.Empty,
                Text(item, "CollectionType"),
                locations,
                Text(item, "ItemId")));
        }

        return folders;
    }

    private static HttpRequestMessage NewRequest(HttpMethod method, Uri server, string relative, string apiKey)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);

        var absolute = server.AbsoluteUri;
        var directory = absolute.EndsWith('/') ? server : new Uri(absolute + "/", UriKind.Absolute);

        var request = new HttpRequestMessage(method, new Uri(directory, relative));
        request.Headers.TryAddWithoutValidation("Authorization", $"MediaBrowser Token=\"{apiKey}\"");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");

        return request;
    }

    private async Task<MediaServerResponse> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var http = _factory.CreateClient(ClientName);

        return await MediaServerHttp.SendAsync(http, request, Subject, cancellationToken).ConfigureAwait(false);
    }

    private static string Require(MediaServerResponse response, HttpRequestMessage request)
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

        return response.Body;
    }

    private static JsonDocument Parse(string body, HttpRequestMessage request)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            throw Unreadable(request);
        }

        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException exception)
        {
            throw new MediaServerException(UnreadableMessage(request), exception);
        }
    }

    private static MediaServerException Unreadable(HttpRequestMessage request) => new(UnreadableMessage(request));

    private static string UnreadableMessage(HttpRequestMessage request) =>
        $"{Subject} returned an unreadable answer for {request.Method} {MediaServerHttp.Path(request)}.";

    private static string? Text(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object
        && parent.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
