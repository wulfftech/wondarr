using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Wondarr.Core.Domain;
using Wondarr.Core.Indexers;
using Wondarr.Core.Logging;
using Wondarr.Core.Notifications;
using Wondarr.Core.Sources;

namespace Wondarr.Sources.Torznab.Indexers;

/// <summary>A Prowlarr row's settings.</summary>
/// <param name="Url">Prowlarr's base URL, for example <c>http://prowlarr:9696</c>.</param>
/// <param name="ApiKey">Prowlarr's API key; a secret, sent only in the <c>X-Api-Key</c> header.</param>
/// <param name="IndexerIds">The Prowlarr indexers to ask, as given; empty asks every enabled indexer of the row's protocol that fits its categories.</param>
/// <param name="Categories">The newznab categories to search.</param>
/// <param name="Tags">The Prowlarr tag labels to ask the indexers of, lowercase and without duplicates; empty when the row does not choose by tag.</param>
/// <param name="MinimumSeeders">Torrents with fewer seeders are skipped, as a Torznab row does; usenet results are not filtered.</param>
public sealed record ProwlarrSettings(string Url, string ApiKey, IReadOnlyList<int> IndexerIds, IReadOnlyList<int> Categories, IReadOnlyList<string> Tags, int MinimumSeeders = IndexerEndpoint.DefaultMinimumSeeders)
{
    /// <summary>Reads a row's (or a draft's) settings.</summary>
    /// <param name="settings">The settings JSON.</param>
    public static ProwlarrSettings Read(JsonElement settings) => new(
        Text(settings, "url").Trim().TrimEnd('/'),
        Text(settings, "apiKey").Trim(),
        Numbers(Text(settings, "indexerIds")),
        Numbers(Text(settings, "categories")) is { Count: > 0 } categories ? categories : [3000],
        Labels(Text(settings, "tags")),
        int.TryParse(Text(settings, "minimumSeeders"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var minimum) ? minimum : IndexerEndpoint.DefaultMinimumSeeders);

    private static string Text(JsonElement settings, string name) =>
        settings.ValueKind == JsonValueKind.Object && settings.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() ?? string.Empty,
                JsonValueKind.Number => value.GetRawText(),
                _ => string.Empty,
            }
            : string.Empty;

    private static List<string> Labels(string text) =>
        [.. text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(label => label.ToLowerInvariant())
            .Distinct()];

    private static List<int> Numbers(string text) =>
        [.. text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : (int?)null)
            .OfType<int>()];
}

/// <summary>
/// The Prowlarr indexer type: one row that searches the indexers behind Prowlarr that fit it (or the
/// ones it names), each on its own through <c>/api/v1/search</c>. The row chooses torrent or usenet.
/// </summary>
public sealed class ProwlarrIndexerType : IIndexerType
{
    private readonly IHttpClientFactory _clients;
    private readonly ISecretRegistry _secrets;

    /// <summary>Initialises a new instance of the <see cref="ProwlarrIndexerType"/> class.</summary>
    /// <param name="clients">Creates the indexer HTTP client.</param>
    /// <param name="secrets">The API key is registered here.</param>
    public ProwlarrIndexerType(IHttpClientFactory clients, ISecretRegistry secrets)
    {
        ArgumentNullException.ThrowIfNull(clients);
        ArgumentNullException.ThrowIfNull(secrets);

        _clients = clients;
        _secrets = secrets;
    }

    /// <inheritdoc />
    public string Type => "prowlarr";

    /// <inheritdoc />
    public DownloadProtocol? Protocol => null;

    /// <inheritdoc />
    public IReadOnlyList<NotificationField> Fields { get; } =
    [
        new("url", "URL", "text", Required: true, HelpText: "Prowlarr's address, for example http://prowlarr:9696", Target: true),
        new("apiKey", "API key", "password", Required: true, Secret: true, HelpText: "Prowlarr's API key (Settings → General)."),
        new("indexerIds", "Indexer ids", "text", Required: false, HelpText: "The Prowlarr indexers to ask, comma-separated, exactly as given; empty ids and empty tags ask every enabled indexer of the row's protocol that has one of the row's categories."),
        new("tags", "Tags", "text", Required: false, HelpText: "Prowlarr tags, comma-separated"),
        new("categories", "Categories", "text", Required: false, HelpText: "The newznab category ids to search, comma-separated; 3000 is music."),
        new("minimumSeeders", "Minimum seeders", "number", Required: false, HelpText: "Releases with fewer seeders than this are skipped."),
    ];

    /// <inheritdoc />
    public IReadOnlyList<string> Validate(JsonElement settings)
    {
        var parsed = ProwlarrSettings.Read(settings);
        var messages = new List<string>();

        if (!Uri.TryCreate(parsed.Url, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
        {
            messages.Add("The URL must be an http(s) address, for example http://prowlarr:9696.");
        }

        if (parsed.ApiKey.Length == 0)
        {
            messages.Add("An API key is required.");
        }

        if (parsed.IndexerIds.Count > 0 && parsed.Tags.Count > 0)
        {
            messages.Add("Set indexer ids or tags, not both.");
        }

        messages.AddRange(parsed.Tags
            .Where(label => !label.All(character => character is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
            .Select(label => $"Tag \"{label}\" is not a Prowlarr tag name."));

        return messages;
    }

    /// <inheritdoc />
    public async Task<ProviderTestResult> TestAsync(JsonElement settings, CancellationToken cancellationToken)
    {
        if (Validate(settings) is { Count: > 0 } problems)
        {
            return new ProviderTestResult(false, problems[0]);
        }

        var parsed = ProwlarrSettings.Read(settings);
        _secrets.Register(parsed.ApiKey);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"{parsed.Url}/api/v1/system/status"));
            request.Headers.Add("X-Api-Key", parsed.ApiKey);
            using var response = await _clients.CreateClient(IndexerHttp.ClientName).SendAsync(request, cancellationToken).ConfigureAwait(false);

            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                return new ProviderTestResult(false, "Prowlarr refused the API key.");
            }

            if (!response.IsSuccessStatusCode)
            {
                return new ProviderTestResult(false, $"Prowlarr answered {(int)response.StatusCode}.");
            }

            return parsed.Tags.Count == 0 ? new ProviderTestResult(true, null) : await TestTagsAsync(parsed, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return new ProviderTestResult(false, "Prowlarr could not be reached.");
        }
    }

    private async Task<ProviderTestResult> TestTagsAsync(ProwlarrSettings settings, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"{settings.Url}/api/v1/tag"));
        request.Headers.Add("X-Api-Key", settings.ApiKey);
        using var response = await _clients.CreateClient(IndexerHttp.ClientName).SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            return new ProviderTestResult(false, $"Prowlarr answered {(int)response.StatusCode}.");
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (ProwlarrUpstreams.ParseTags(body) is not { } tags)
        {
            return new ProviderTestResult(false, "Prowlarr's tag list could not be read.");
        }

        var unknown = settings.Tags.Where(label => !tags.Any(tag => tag.Label == label)).ToList();

        return unknown.Count == 0
            ? new ProviderTestResult(true, null)
            : new ProviderTestResult(false, "Prowlarr has no tag: " + string.Join(", ", unknown));
    }
}

/// <summary>
/// Searches a Prowlarr row. It reads Prowlarr's indexer list (<c>GET /api/v1/indexer</c>) and asks each
/// indexer that fits the row on its own, up to four at once, each with its own time limit:
/// <c>GET /api/v1/search?query=&amp;type=search&amp;categories=&amp;indexerIds=</c> with the key in
/// <c>X-Api-Key</c>. A slow or failing indexer loses only its own results and is left out of the row's
/// searches for a while. When the list cannot be read it makes one request for all indexers, as before.
/// Only the releases of the row's protocol are kept; downloads go through the links Prowlarr proxies.
/// </summary>
public sealed partial class ProwlarrSearchClient : IIndexerClient
{
    private const int MaxInFlight = 4;

    private readonly IHttpClientFactory _clients;
    private readonly ISecretRegistry _secrets;
    private readonly ProwlarrUpstreams _upstreams;
    private readonly ILogger<ProwlarrSearchClient> _logger;

    /// <summary>Initialises a new instance of the <see cref="ProwlarrSearchClient"/> class.</summary>
    /// <param name="clients">Creates the indexer HTTP client.</param>
    /// <param name="secrets">The API key is registered here.</param>
    /// <param name="upstreams">The indexer lists read and the cool-downs of failed indexers.</param>
    /// <param name="logger">Logs the search's path, never the key.</param>
    public ProwlarrSearchClient(IHttpClientFactory clients, ISecretRegistry secrets, ProwlarrUpstreams upstreams, ILogger<ProwlarrSearchClient> logger)
    {
        ArgumentNullException.ThrowIfNull(clients);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(upstreams);
        ArgumentNullException.ThrowIfNull(logger);

        _clients = clients;
        _secrets = secrets;
        _upstreams = upstreams;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<IndexerRelease>> SearchAsync(Indexer indexer, ReleaseQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(indexer);
        ArgumentNullException.ThrowIfNull(query);

        var settings = ProwlarrSettings.Read(NotificationSecrets.Read(indexer.Settings));
        _secrets.Register(settings.ApiKey);

        var list = await ReadListAsync(indexer, settings, cancellationToken).ConfigureAwait(false);

        if (list is null && settings.Tags.Count > 0)
        {
            // The all-at-once request would ask untagged indexers too, so a tagged row fails instead.
            throw new IndexerException("Prowlarr's indexer list could not be read.");
        }

        if (list is null)
        {
            // The list cannot be read: one request for every indexer (or the row's own ids), as before.
            return await SearchAllAtOnceAsync(indexer, query, settings, cancellationToken).ConfigureAwait(false);
        }

        List<(int Id, string Name)> targets;

        if (settings.Tags.Count > 0)
        {
            var tags = await ReadTagsAsync(indexer, settings, cancellationToken).ConfigureAwait(false)
                ?? throw new IndexerException("Prowlarr's tag list could not be read.");
            var tagIds = tags.Where(tag => settings.Tags.Contains(tag.Label)).Select(tag => tag.Id).ToHashSet();

            targets = [.. ProwlarrUpstreams.Fit(ProwlarrUpstreams.WithTags(list, tagIds), indexer.Protocol, settings.Categories).Select(info => (info.Id, info.Name))];

            if (targets.Count == 0)
            {
                // Never broadened: an empty answer is the right one for a tag nobody carries.
                LogNoTaggedIndexer(_logger, indexer.Name, string.Join(", ", settings.Tags));

                return [];
            }
        }
        else if (settings.IndexerIds.Count > 0)
        {
            // The owner chose these: searched as given, whatever Prowlarr's list says about them.
            targets =
            [
                .. settings.IndexerIds.Distinct().Select(id => (id, list.FirstOrDefault(info => info.Id == id)?.Name ?? "#" + id.ToString(CultureInfo.InvariantCulture))),
            ];
        }
        else
        {
            targets = [.. ProwlarrUpstreams.Fit(list, indexer.Protocol, settings.Categories).Select(info => (info.Id, info.Name))];

            if (targets.Count == 0)
            {
                throw new IndexerException("No enabled Prowlarr indexer has a category of this row.");
            }
        }

        var asked = new List<(int Id, string Name)>();
        var cooling = new List<string>();

        foreach (var target in targets)
        {
            if (_upstreams.TryGetCooldown(indexer.Id, target.Id, out _))
            {
                cooling.Add(target.Name);
                LogSkipped(_logger, indexer.Name, target.Name);
            }
            else
            {
                asked.Add(target);
            }
        }

        if (asked.Count == 0)
        {
            throw new IndexerException("Every Prowlarr indexer of this row is cooling down after a failure and is left out for now: " + string.Join(", ", cooling) + ".");
        }

        using var gate = new SemaphoreSlim(MaxInFlight);
        var results = await Task.WhenAll(asked.Select(target => SearchUpstreamAsync(indexer, query, settings, target, gate, cancellationToken))).ConfigureAwait(false);

        if (results.All(result => result.Failure is not null))
        {
            // Every one failed at once: most likely Prowlarr itself is down, so nothing is left out.
            throw new IndexerException("Every Prowlarr indexer failed: " + string.Join("; ", results.Select(result => $"{result.Name} {result.Failure}")) + ".");
        }

        foreach (var failed in results.Where(result => result.Failure is not null))
        {
            _upstreams.StartCooldown(indexer.Id, failed.Id);
            LogUpstreamFailed(_logger, indexer.Name, failed.Name, failed.Failure!, (int)ProwlarrUpstreams.Memory.TotalMinutes);
        }

        return [.. results.SelectMany(result => result.Releases)];
    }

    /// <inheritdoc />
    public async Task<IndexerDownload> DownloadAsync(Indexer indexer, IndexerRelease release, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(release);

        var target = release.DownloadUrl ?? release.MagnetUrl
            ?? throw new IndexerException("The release has no URL to download.");

        if (target.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
        {
            return new IndexerDownload(null, target);
        }

        if (!Uri.TryCreate(target, UriKind.Absolute, out var url))
        {
            throw new IndexerException("The release's download URL is not an absolute address.");
        }

        using var response = await IndexerHttp
            .GetAsync(_clients.CreateClient(IndexerHttp.ClientName), url, release.Protocol == DownloadProtocol.Usenet, cancellationToken)
            .ConfigureAwait(false);

        if (IndexerHttp.TryGetMagnetRedirect(response, out var magnet))
        {
            return new IndexerDownload(null, magnet);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new IndexerException($"Prowlarr answered {(int)response.StatusCode} to the download.", response.StatusCode, response.Headers.RetryAfter);
        }

        return new IndexerDownload(await IndexerHttp.ReadCappedAsync(response, cancellationToken).ConfigureAwait(false), null);
    }

    private static Uri SearchUrl(ProwlarrSettings settings, ReleaseQuery query, IEnumerable<int> indexerIds)
    {
        // Prowlarr binds arrays from repeated parameters: categories=3000&categories=3040.
        var parameters = new List<string>
        {
            "query=" + Uri.EscapeDataString(string.Concat(query.Artist, " ", query.Album)),
            "type=search",
            "limit=100",
        };
        parameters.AddRange(settings.Categories.Select(category => "categories=" + category.ToString(CultureInfo.InvariantCulture)));
        parameters.AddRange(indexerIds.Select(id => "indexerIds=" + id.ToString(CultureInfo.InvariantCulture)));

        return new Uri($"{settings.Url}/api/v1/search?{string.Join('&', parameters)}");
    }

    // A torrent nobody seeds would never finish; the same rule as a Torznab row's. A result
    // that reports no seeder count is given the benefit of the doubt, usenet has none.
    private static IReadOnlyList<IndexerRelease> KeepSeeded(IReadOnlyList<IndexerRelease> releases, Indexer indexer, ProwlarrSettings settings) =>
        indexer.Protocol == DownloadProtocol.Torrent
            ? [.. releases.Where(release => release.Seeders is not { } seeders || seeders >= settings.MinimumSeeders)]
            : releases;

    /// <summary>The one request for every indexer, used when Prowlarr's indexer list cannot be read.</summary>
    private async Task<IReadOnlyList<IndexerRelease>> SearchAllAtOnceAsync(Indexer indexer, ReleaseQuery query, ProwlarrSettings settings, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, SearchUrl(settings, query, settings.IndexerIds));
        request.Headers.Add("X-Api-Key", settings.ApiKey);

        HttpResponseMessage response;

        try
        {
            response = await _clients.CreateClient(IndexerHttp.ClientName).SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            throw new IndexerException("Prowlarr could not be reached.", exception);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The client's own timeout: a failed search the caller hears about, not an empty one.
            throw new IndexerException("Prowlarr did not answer in time.", exception);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new IndexerException($"Prowlarr answered {(int)response.StatusCode}.");
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var releases = KeepSeeded(Parse(body, indexer), indexer, settings);

            LogFound(_logger, releases.Count, indexer.Name);

            return releases;
        }
    }

    /// <summary>Prowlarr's indexer list, from memory when it was read lately; null when it cannot be read.</summary>
    private async Task<IReadOnlyList<ProwlarrIndexerInfo>?> ReadListAsync(Indexer indexer, ProwlarrSettings settings, CancellationToken cancellationToken)
    {
        if (_upstreams.TryGetList(indexer.Id, settings.Url, out var remembered))
        {
            return remembered;
        }

        string reason;

        try
        {
            using var limit = new CancellationTokenSource(_upstreams.RequestLimit, _upstreams.Time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"{settings.Url}/api/v1/indexer"));
            request.Headers.Add("X-Api-Key", settings.ApiKey);
            using var response = await _clients.CreateClient(IndexerHttp.ClientName).SendAsync(request, linked.Token).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false);

                if (ProwlarrUpstreams.ParseList(body) is { } list)
                {
                    _upstreams.StoreList(indexer.Id, settings.Url, list);

                    return list;
                }

                reason = "answered with something that is not an indexer list";
            }
            else
            {
                reason = $"answered {(int)response.StatusCode}";
            }
        }
        catch (HttpRequestException)
        {
            reason = "could not be reached";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            reason = TimedOut();
        }

        // Remembered, so the list is not asked for again on every query, and logged once with it.
        _upstreams.StoreList(indexer.Id, settings.Url, null);
        LogListUnreadable(_logger, indexer.Name, reason);

        return null;
    }

    /// <summary>Prowlarr's tag list, from memory when it was read lately; null when it cannot be read.</summary>
    private async Task<IReadOnlyList<ProwlarrTag>?> ReadTagsAsync(Indexer indexer, ProwlarrSettings settings, CancellationToken cancellationToken)
    {
        if (_upstreams.TryGetTags(indexer.Id, settings.Url, out var remembered))
        {
            return remembered;
        }

        string reason;

        try
        {
            using var limit = new CancellationTokenSource(_upstreams.RequestLimit, _upstreams.Time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"{settings.Url}/api/v1/tag"));
            request.Headers.Add("X-Api-Key", settings.ApiKey);
            using var response = await _clients.CreateClient(IndexerHttp.ClientName).SendAsync(request, linked.Token).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false);

                if (ProwlarrUpstreams.ParseTags(body) is { } tags)
                {
                    _upstreams.StoreTags(indexer.Id, settings.Url, tags);

                    var unknown = settings.Tags.Where(label => !tags.Any(tag => tag.Label == label)).ToList();

                    if (unknown.Count > 0)
                    {
                        LogUnknownTags(_logger, indexer.Name, string.Join(", ", unknown));
                    }

                    return tags;
                }

                reason = "answered with something that is not a tag list";
            }
            else
            {
                reason = $"answered {(int)response.StatusCode}";
            }
        }
        catch (HttpRequestException)
        {
            reason = "could not be reached";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            reason = TimedOut();
        }

        _upstreams.StoreTags(indexer.Id, settings.Url, null);
        LogTagsUnreadable(_logger, indexer.Name, reason);

        return null;
    }

    private async Task<UpstreamResult> SearchUpstreamAsync(
        Indexer indexer,
        ReleaseQuery query,
        ProwlarrSettings settings,
        (int Id, string Name) target,
        SemaphoreSlim gate,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            string reason;

            try
            {
                using var limit = new CancellationTokenSource(_upstreams.RequestLimit, _upstreams.Time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
                var (releases, failure) = await SearchOneAsync(indexer, query, settings, target.Id, linked.Token).ConfigureAwait(false);

                if (failure is null)
                {
                    LogFoundUpstream(_logger, releases.Count, indexer.Name, target.Name);

                    return new UpstreamResult(target.Id, target.Name, releases, null);
                }

                reason = failure;
            }
            catch (HttpRequestException)
            {
                reason = "could not be reached";
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // This upstream's own limit (or the client's timeout): its failure, not the caller's cancellation.
                reason = TimedOut();
            }


            return new UpstreamResult(target.Id, target.Name, [], reason);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<(IReadOnlyList<IndexerRelease> Releases, string? Failure)> SearchOneAsync(
        Indexer indexer,
        ReleaseQuery query,
        ProwlarrSettings settings,
        int upstreamId,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, SearchUrl(settings, query, [upstreamId]));
        request.Headers.Add("X-Api-Key", settings.ApiKey);
        using var response = await _clients.CreateClient(IndexerHttp.ClientName).SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            return ([], $"answered {(int)response.StatusCode}");
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            return (KeepSeeded(Parse(body, indexer), indexer, settings), null);
        }
        catch (IndexerException)
        {
            return ([], "gave an answer that is not a release list");
        }
    }

    private string TimedOut() => $"did not answer within {_upstreams.RequestLimit.TotalSeconds:0.#} s";

    private sealed record UpstreamResult(int Id, string Name, IReadOnlyList<IndexerRelease> Releases, string? Failure);

    /// <summary>Prowlarr's release array, the row's protocol only.</summary>
    /// <param name="body">The JSON answer.</param>
    /// <param name="indexer">The Prowlarr row.</param>
    public static IReadOnlyList<IndexerRelease> Parse(string body, Indexer indexer)
    {
        ArgumentNullException.ThrowIfNull(indexer);

        using var document = ParseJson(body);

        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new IndexerException("Prowlarr's answer is not a release list.");
        }

        var protocol = indexer.Protocol == DownloadProtocol.Usenet ? "usenet" : "torrent";
        var releases = new List<IndexerRelease>();

        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (!string.Equals(Text(item, "protocol"), protocol, StringComparison.OrdinalIgnoreCase)
                || Text(item, "title") is not { Length: > 0 } title
                || Text(item, "guid") is not { Length: > 0 } guid)
            {
                continue;
            }

            var seeders = Number(item, "seeders");
            var leechers = Number(item, "leechers");
            var source = Text(item, "indexer");

            releases.Add(new IndexerRelease(
                title,
                guid,
                Text(item, "downloadUrl"),
                Text(item, "magnetUrl"),
                Text(item, "infoHash")?.ToLowerInvariant(),
                LongNumber(item, "size"),
                DateTimeOffset.TryParse(Text(item, "publishDate"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var published) ? published : null,
                seeders,
                seeders is { } s && leechers is { } l ? s + l : null,
                Number(item, "grabs"),
                Categories(item),
                null,
                Text(item, "infoUrl"),
                indexer.Protocol,
                indexer.Id,
                source is null ? indexer.Name : $"{indexer.Name} ({source})",
                null));
        }

        return releases;
    }

    private static JsonDocument ParseJson(string body)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException exception)
        {
            throw new IndexerException("Prowlarr's answer was not JSON.", exception);
        }
    }

    private static List<int> Categories(JsonElement item) =>
        item.TryGetProperty("categories", out var categories) && categories.ValueKind == JsonValueKind.Array
            ? [.. categories.EnumerateArray().Select(category => Number(category, "id")).OfType<int>()]
            : [];

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? Number(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : null;

    private static long? LongNumber(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : null;

    [LoggerMessage(Level = LogLevel.Debug, Message = "Prowlarr returned {Count} releases for {Indexer}")]
    private static partial void LogFound(ILogger logger, int count, string indexer);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Prowlarr ({Row}) → {Upstream} returned {Count} releases")]
    private static partial void LogFoundUpstream(ILogger logger, int count, string row, string upstream);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Prowlarr ({Row}) → {Upstream} {Reason}; left out of this row's searches for {Minutes} minutes")]
    private static partial void LogUpstreamFailed(ILogger logger, string row, string upstream, string reason, int minutes);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Prowlarr ({Row}) → {Upstream} is cooling down after a failure; skipped")]
    private static partial void LogSkipped(ILogger logger, string row, string upstream);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Prowlarr ({Row}) has no tag named {Labels}; the tags it has are used")]
    private static partial void LogUnknownTags(ILogger logger, string row, string labels);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Prowlarr ({Row}) has no enabled indexer of this row's protocol and categories with the tags {Labels}; nothing was searched")]
    private static partial void LogNoTaggedIndexer(ILogger logger, string row, string labels);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Prowlarr ({Row}) {Reason} when asked for its tag list; this row's search fails until it can be read")]
    private static partial void LogTagsUnreadable(ILogger logger, string row, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Prowlarr ({Row}) {Reason} when asked for its indexer list; searching all its indexers in one request instead")]
    private static partial void LogListUnreadable(ILogger logger, string row, string reason);
}
