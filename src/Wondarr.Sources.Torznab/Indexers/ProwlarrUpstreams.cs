using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Wondarr.Core.Sources;

namespace Wondarr.Sources.Torznab.Indexers;

/// <summary>One indexer Prowlarr has, as its indexer list describes it.</summary>
/// <param name="Id">Prowlarr's id for the indexer.</param>
/// <param name="Name">The indexer's name.</param>
/// <param name="Enabled">Whether Prowlarr has the indexer switched on.</param>
/// <param name="Protocol">The indexer's protocol, <c>torrent</c> or <c>usenet</c>.</param>
/// <param name="CategoryIds">Every category and sub-category id the indexer reports; empty when it reports none.</param>
/// <param name="TagIds">The ids of the Prowlarr tags the indexer carries; empty when it has none.</param>
public sealed record ProwlarrIndexerInfo(int Id, string Name, bool Enabled, string? Protocol, IReadOnlyList<int> CategoryIds, IReadOnlyList<int> TagIds);

/// <summary>One tag Prowlarr has, as its tag list describes it.</summary>
/// <param name="Id">Prowlarr's id for the tag.</param>
/// <param name="Label">The tag's label, lowercase.</param>
public sealed record ProwlarrTag(int Id, string Label);

/// <summary>
/// What a Prowlarr row remembers about the indexers behind Prowlarr: the indexer list it read (for 10
/// minutes, or the fact that it could not be read) and which of those indexers failed and are left out
/// of its searches for 10 minutes. Memory only: a restart forgets.
/// </summary>
/// <remarks>The store does no I/O; one short lock covers every operation and is never held across an await.</remarks>
public sealed class ProwlarrUpstreams
{
    /// <summary>How long a read indexer list, a failed read and a failed indexer's cool-down are remembered.</summary>
    public static readonly TimeSpan Memory = TimeSpan.FromMinutes(10);

    /// <summary>How long one request to Prowlarr may take; shorter than the HTTP client's own 30 s.</summary>
    public static readonly TimeSpan DefaultRequestLimit = TimeSpan.FromSeconds(20);

    /// <summary>The first id of Prowlarr's custom categories, which say nothing about the kind of music.</summary>
    private const int CustomCategoryStart = 100000;

    private readonly Lock _gate = new();
    private readonly Dictionary<(long Row, string Url), (IReadOnlyList<ProwlarrIndexerInfo>? List, DateTimeOffset Until)> _lists = [];
    private readonly Dictionary<(long Row, string Url), (IReadOnlyList<ProwlarrTag>? Tags, DateTimeOffset Until)> _tags = [];
    private readonly Dictionary<(long Row, int Indexer), DateTimeOffset> _cooldowns = [];

    /// <summary>Initialises a new instance of the <see cref="ProwlarrUpstreams"/> class.</summary>
    /// <param name="time">The clock the memory is measured with, and the one the request limit runs on.</param>
    /// <param name="requestLimit">How long one request may take; <see cref="DefaultRequestLimit"/> when absent.</param>
    public ProwlarrUpstreams(TimeProvider time, TimeSpan? requestLimit = null)
    {
        ArgumentNullException.ThrowIfNull(time);

        Time = time;
        RequestLimit = requestLimit ?? DefaultRequestLimit;
    }

    /// <summary>Gets the clock.</summary>
    public TimeProvider Time { get; }

    /// <summary>Gets how long one request to Prowlarr may take.</summary>
    public TimeSpan RequestLimit { get; }

    /// <summary>Reads Prowlarr's <c>GET /api/v1/indexer</c> answer.</summary>
    /// <param name="body">The JSON answer.</param>
    /// <returns>The indexers; null when the answer is not a JSON array.</returns>
    public static IReadOnlyList<ProwlarrIndexerInfo>? ParseList(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        JsonDocument document;

        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var list = new List<ProwlarrIndexerInfo>();

            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("id", out var id)
                    || id.ValueKind != JsonValueKind.Number
                    || !id.TryGetInt32(out var number))
                {
                    continue;
                }

                var name = item.TryGetProperty("name", out var nameValue) && nameValue.ValueKind == JsonValueKind.String ? nameValue.GetString() : null;
                var protocol = item.TryGetProperty("protocol", out var protocolValue) && protocolValue.ValueKind == JsonValueKind.String ? protocolValue.GetString() : null;
                var enabled = item.TryGetProperty("enable", out var enable) && enable.ValueKind == JsonValueKind.True;

                list.Add(new ProwlarrIndexerInfo(number, string.IsNullOrWhiteSpace(name) ? "#" + number : name, enabled, protocol, CategoryIds(item), TagIds(item)));
            }

            return list;
        }
    }

    /// <summary>Reads Prowlarr's <c>GET /api/v1/tag</c> answer; labels are compared lowercase.</summary>
    /// <param name="body">The JSON answer.</param>
    /// <returns>The tags; null when the answer is not a JSON array.</returns>
    public static IReadOnlyList<ProwlarrTag>? ParseTags(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        JsonDocument document;

        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var tags = new List<ProwlarrTag>();

            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("id", out var id)
                    && id.ValueKind == JsonValueKind.Number
                    && id.TryGetInt32(out var number)
                    && item.TryGetProperty("label", out var label)
                    && label.ValueKind == JsonValueKind.String
                    && label.GetString() is { Length: > 0 } text)
                {
                    tags.Add(new ProwlarrTag(number, text.ToLowerInvariant()));
                }
            }

            return tags;
        }
    }

    /// <summary>
    /// Prowlarr's own sync rule for a tagged app: an indexer is kept when it shares at least one tag with
    /// the row. An untagged indexer is never kept, and nothing is kept when the row has no tag id.
    /// </summary>
    /// <param name="list">Prowlarr's indexers.</param>
    /// <param name="tagIds">The ids of the row's tags.</param>
    public static IReadOnlyList<ProwlarrIndexerInfo> WithTags(IReadOnlyList<ProwlarrIndexerInfo> list, IReadOnlyCollection<int> tagIds)
    {
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(tagIds);

        return [.. list.Where(info => info.TagIds.Any(tagIds.Contains))];
    }

    /// <summary>
    /// The indexers a row searches when it names none: enabled, of the row's protocol, and with a category
    /// in the same thousand-block as one of the row's. An indexer that reports no categories is kept, as
    /// there is no telling.
    /// </summary>
    /// <param name="list">Prowlarr's indexers.</param>
    /// <param name="protocol">The row's protocol.</param>
    /// <param name="categories">The row's categories.</param>
    public static IReadOnlyList<ProwlarrIndexerInfo> Fit(IReadOnlyList<ProwlarrIndexerInfo> list, DownloadProtocol protocol, IReadOnlyList<int> categories)
    {
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(categories);

        var wanted = protocol == DownloadProtocol.Usenet ? "usenet" : "torrent";
        var blocks = categories.Select(category => category / 1000).ToHashSet();

        return
        [
            .. list.Where(info => info.Enabled
                && string.Equals(info.Protocol, wanted, StringComparison.OrdinalIgnoreCase)
                && (info.CategoryIds.Count == 0 || info.CategoryIds.Any(id => blocks.Contains(id / 1000)))),
        ];
    }

    /// <summary>Gets what a row remembers of Prowlarr's indexer list.</summary>
    /// <param name="rowId">The Prowlarr row.</param>
    /// <param name="url">The row's Prowlarr address; a row whose address changed does not reuse the old list.</param>
    /// <param name="list">The remembered list; null when the remembered fact is that it could not be read.</param>
    /// <returns>Whether the row remembers anything, a failed read included.</returns>
    public bool TryGetList(long rowId, string url, out IReadOnlyList<ProwlarrIndexerInfo>? list)
    {
        lock (_gate)
        {
            if (_lists.TryGetValue((rowId, url), out var entry))
            {
                if (entry.Until > Time.GetUtcNow())
                {
                    list = entry.List;

                    return true;
                }

                _lists.Remove((rowId, url));
            }
        }

        list = null;

        return false;
    }

    /// <summary>
    /// Remembers the list a row read, or (null) that it could not read one, for <see cref="Memory"/>. A good
    /// list always replaces what was there; a failed read is kept only when no live list is remembered.
    /// </summary>
    /// <param name="rowId">The Prowlarr row.</param>
    /// <param name="url">The row's Prowlarr address.</param>
    /// <param name="list">The indexers, or null for a failed read.</param>
    public void StoreList(long rowId, string url, IReadOnlyList<ProwlarrIndexerInfo>? list)
    {
        lock (_gate)
        {
            var now = Time.GetUtcNow();

            // A failed read never replaces a list another search stored meanwhile.
            if (list is null && _lists.TryGetValue((rowId, url), out var existing) && existing.List is not null && existing.Until > now)
            {
                return;
            }

            _lists[(rowId, url)] = (list, now + Memory);
        }
    }

    /// <summary>Gets what a row remembers of Prowlarr's tag list.</summary>
    /// <param name="rowId">The Prowlarr row.</param>
    /// <param name="url">The row's Prowlarr address.</param>
    /// <param name="tags">The remembered list; null when the remembered fact is that it could not be read.</param>
    /// <returns>Whether the row remembers anything, a failed read included.</returns>
    public bool TryGetTags(long rowId, string url, out IReadOnlyList<ProwlarrTag>? tags)
    {
        lock (_gate)
        {
            if (_tags.TryGetValue((rowId, url), out var entry))
            {
                if (entry.Until > Time.GetUtcNow())
                {
                    tags = entry.Tags;

                    return true;
                }

                _tags.Remove((rowId, url));
            }
        }

        tags = null;

        return false;
    }

    /// <summary>
    /// Remembers the tag list a row read, or (null) that it could not read one, for <see cref="Memory"/>,
    /// under the same rule as <see cref="StoreList"/>.
    /// </summary>
    /// <param name="rowId">The Prowlarr row.</param>
    /// <param name="url">The row's Prowlarr address.</param>
    /// <param name="tags">The tags, or null for a failed read.</param>
    public void StoreTags(long rowId, string url, IReadOnlyList<ProwlarrTag>? tags)
    {
        lock (_gate)
        {
            var now = Time.GetUtcNow();

            if (tags is null && _tags.TryGetValue((rowId, url), out var existing) && existing.Tags is not null && existing.Until > now)
            {
                return;
            }

            _tags[(rowId, url)] = (tags, now + Memory);
        }
    }

    /// <summary>Gets the end of an indexer's cool-down on a row, when it is cooling down now.</summary>
    /// <param name="rowId">The Prowlarr row.</param>
    /// <param name="indexerId">Prowlarr's id for the indexer.</param>
    /// <param name="until">The instant the cool-down ends.</param>
    public bool TryGetCooldown(long rowId, int indexerId, [NotNullWhen(true)] out DateTimeOffset? until)
    {
        lock (_gate)
        {
            if (_cooldowns.TryGetValue((rowId, indexerId), out var end))
            {
                if (end > Time.GetUtcNow())
                {
                    until = end;

                    return true;
                }

                _cooldowns.Remove((rowId, indexerId));
            }
        }

        until = null;

        return false;
    }

    /// <summary>Leaves an indexer out of a row's searches for <see cref="Memory"/>.</summary>
    /// <param name="rowId">The Prowlarr row.</param>
    /// <param name="indexerId">Prowlarr's id for the indexer.</param>
    public void StartCooldown(long rowId, int indexerId)
    {
        lock (_gate)
        {
            _cooldowns[(rowId, indexerId)] = Time.GetUtcNow() + Memory;
        }
    }

    private static List<int> TagIds(JsonElement item) =>
        item.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array
            ? [.. tags.EnumerateArray().Where(tag => tag.ValueKind == JsonValueKind.Number && tag.TryGetInt32(out _)).Select(tag => tag.GetInt32())]
            : [];

    private static List<int> CategoryIds(JsonElement item)
    {
        var ids = new List<int>();

        if (item.TryGetProperty("capabilities", out var capabilities)
            && capabilities.ValueKind == JsonValueKind.Object
            && capabilities.TryGetProperty("categories", out var categories)
            && categories.ValueKind == JsonValueKind.Array)
        {
            foreach (var category in categories.EnumerateArray())
            {
                Add(category, ids);

                if (category.ValueKind == JsonValueKind.Object
                    && category.TryGetProperty("subCategories", out var subs)
                    && subs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var sub in subs.EnumerateArray())
                    {
                        Add(sub, ids);
                    }
                }
            }
        }

        return ids;
    }

    private static void Add(JsonElement category, List<int> ids)
    {
        if (category.ValueKind == JsonValueKind.Object
            && category.TryGetProperty("id", out var id)
            && id.ValueKind == JsonValueKind.Number
            && id.TryGetInt32(out var number)
            && number < CustomCategoryStart)
        {
            ids.Add(number);
        }
    }
}
