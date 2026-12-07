using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wondarr.Core.Identity;
using Wondarr.Core.Metadata.Http;
using Wondarr.Core.Paging;
using Wondarr.Core.Persistence;

namespace Wondarr.Core.Discover;

/// <summary>A library song a result was seeded from.</summary>
/// <param name="SongId">The Wondarr song id.</param>
/// <param name="Title">The song's title.</param>
/// <param name="Artist">The main artist's name.</param>
/// <param name="CoverUrl">The song's cover, as the library lists it (its album context's cover), or <see langword="null"/> when it has none.</param>
public sealed record DiscoverSeedInfo(long SongId, string Title, string Artist, string? CoverUrl = null);

/// <summary>Whether one source answered for a result.</summary>
/// <param name="Name">The source: <c>listenbrainz</c>, <c>lastfm</c> or <c>deezer</c>.</param>
/// <param name="Status"><c>answered</c>, <c>skipped</c> (nothing to ask) or <c>failed</c>.</param>
public sealed record DiscoverSourceInfo(string Name, string Status);

/// <summary>One suggested song.</summary>
/// <param name="Title">The title.</param>
/// <param name="Artist">The artist credit.</param>
/// <param name="Album">The album, when a source named one.</param>
/// <param name="CoverUrl">A cover image: the Cover Art Archive's when ListenBrainz gave a release, else Deezer's.</param>
/// <param name="MbRecordingId">The recording MBID, when known.</param>
/// <param name="Isrc">The ISRC, when known.</param>
/// <param name="DeezerId">The Deezer track id, when known.</param>
/// <param name="DurationMs">The duration in milliseconds, when known.</param>
/// <param name="Sources">The sources that suggested it.</param>
/// <param name="Score">The summed, weighted rank score; higher is better.</param>
/// <param name="InLibrary">Whether the library already holds this song.</param>
/// <param name="SongId">The library song it matches, when <paramref name="InLibrary"/>.</param>
public sealed record DiscoverSuggestion(
    string Title,
    string Artist,
    string? Album,
    string? CoverUrl,
    string? MbRecordingId,
    string? Isrc,
    long? DeezerId,
    int? DurationMs,
    IReadOnlyList<string> Sources,
    double Score,
    bool InLibrary = false,
    long? SongId = null);

/// <summary>What Discover answers.</summary>
/// <param name="Mode"><c>radio</c> or <c>mix</c>.</param>
/// <param name="MixSeed">The sample seed of a mix, to send back for the same sample; <see langword="null"/> for a radio.</param>
/// <param name="Seeds">The library songs the result was seeded from.</param>
/// <param name="Sources">Each source and whether it answered.</param>
/// <param name="Suggestions">The ranked suggestions, best first, at most <paramref name="Limit"/>.</param>
/// <param name="Limit">The most suggestions this answer carries.</param>
/// <param name="TotalBeforeLimit">How many suggestions there were after the filters and the artist cap, before the limit.</param>
public sealed record DiscoverResult(
    string Mode,
    int? MixSeed,
    int Limit,
    int TotalBeforeLimit,
    IReadOnlyList<DiscoverSeedInfo> Seeds,
    IReadOnlyList<DiscoverSourceInfo> Sources,
    IReadOnlyList<DiscoverSuggestion> Suggestions);

/// <summary>What a dismissal is made from.</summary>
/// <param name="MbRecordingId">The suggestion's recording MBID, or <see langword="null"/>.</param>
/// <param name="Artist">The suggestion's artist.</param>
/// <param name="Title">The suggestion's title.</param>
public sealed record DiscoverDismissalInput(string? MbRecordingId, string Artist, string Title);

/// <summary>The request cannot be acted on as written.</summary>
public sealed class DiscoverValidationException : Exception
{
    /// <summary>Initialises a new instance of the <see cref="DiscoverValidationException"/> class.</summary>
    /// <param name="message">What is wrong, for the person who made the request.</param>
    public DiscoverValidationException(string message)
        : base(message)
    {
    }
}

/// <summary>Suggests songs from the library's neighbours, and keeps what the user turned down.</summary>
public interface IDiscoverService
{
    /// <summary>A radio seeded by one library song.</summary>
    /// <param name="songId">The seed song.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The result, or <see langword="null"/> when the song does not exist.</returns>
    Task<DiscoverResult?> GetRadioAsync(long songId, int limit, CancellationToken cancellationToken);

    /// <summary>A mix seeded by a random sample of the library.</summary>
    /// <param name="sampleSeed">The sample seed to repeat, or <see langword="null"/> to draw a new sample.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task<DiscoverResult> GetMixAsync(int? sampleSeed, int limit, CancellationToken cancellationToken);

    /// <summary>Lists one page of the dismissals. <c>date</c> (the default), <c>artist</c> and <c>title</c> are the sort keys.</summary>
    /// <param name="paging">The page, size and sort the caller asked for; newest first unless it says ascending.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    Task<PagedResult<DiscoverDismissal>> ListDismissalsAsync(PagingSpec paging, CancellationToken cancellationToken);

    /// <summary>Records a dismissal; one that already exists is returned as it is.</summary>
    /// <param name="input">What was turned down.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <exception cref="DiscoverValidationException">The artist or title is empty, or the MBID is not one.</exception>
    Task<DiscoverDismissal> DismissAsync(DiscoverDismissalInput input, CancellationToken cancellationToken);

    /// <summary>Removes a dismissal, which brings the suggestion back.</summary>
    /// <param name="id">The dismissal id.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns><see langword="false"/> when there is no such dismissal.</returns>
    Task<bool> UndoDismissalAsync(long id, CancellationToken cancellationToken);
}

/// <summary>
/// The Discover service. Per seed it asks every source, merges the answers on recording MBID, then ISRC,
/// then normalised artist and title, scores each suggestion by the weighted ranks its sources gave it,
/// drops what the library holds, the seeds and the dismissals, and keeps at most
/// <see cref="DiscoverOptions.MaxPerArtist"/> per artist. The merged candidates are cached per seed; the
/// filters run on every request, so a dismissal or an add shows at once.
/// </summary>
public sealed partial class DiscoverService : IDiscoverService
{
    /// <summary>The most suggestions one answer may carry.</summary>
    public const int MaxLimit = 200;

    /// <summary>How many suggestions an answer carries when the caller does not say.</summary>
    public const int DefaultLimit = 50;

    /// <summary>How long one request may spend asking sources before it returns what has answered.</summary>
    public static readonly TimeSpan RequestDeadline = TimeSpan.FromSeconds(20);

    /// <summary>How long a result is cached when one source failed and another answered.</summary>
    public static readonly TimeSpan PartialCacheTime = TimeSpan.FromMinutes(5);

    private readonly WondarrDbContext _database;
    private readonly TimeProvider _time;
    private readonly IReadOnlyList<IRecommendationSource> _sources;
    private readonly IMemoryCache _cache;
    private readonly IOptionsMonitor<DiscoverOptions> _options;
    private readonly ILogger<DiscoverService> _logger;

    /// <summary>Initialises a new instance of the <see cref="DiscoverService"/> class.</summary>
    /// <param name="database">The Wondarr database.</param>
    /// <param name="sources">The recommendation sources.</param>
    /// <param name="cache">Holds the merged candidates per seed.</param>
    /// <param name="options">The Discover settings.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="timeProvider">The clock the request deadline runs on; tests drive it with a fake.</param>
    public DiscoverService(
        WondarrDbContext database,
        IEnumerable<IRecommendationSource> sources,
        IMemoryCache cache,
        IOptionsMonitor<DiscoverOptions> options,
        ILogger<DiscoverService> logger,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _database = database;
        _time = timeProvider ?? TimeProvider.System;
        _sources = [.. sources];
        _cache = cache;
        _options = options;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<DiscoverResult?> GetRadioAsync(long songId, int limit, CancellationToken cancellationToken)
    {
        var seeds = await LoadSeedsAsync([songId], cancellationToken).ConfigureAwait(false);
        if (seeds.Count == 0)
        {
            return null;
        }

        var only = seeds[0];
        var key = string.Create(
            CultureInfo.InvariantCulture,
            $"discover:radio:{songId}:{only.MbRecordingId}:{only.DeezerId}:{_options.CurrentValue.ListenBrainzAlgorithm}");
        var run = await RunAsync(key, seeds, cancellationToken).ConfigureAwait(false);

        return await FinishAsync("radio", null, run, limit, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<DiscoverResult> GetMixAsync(int? sampleSeed, int limit, CancellationToken cancellationToken)
    {
        var seed = sampleSeed ?? Random.Shared.Next(1, int.MaxValue);
        var count = _options.CurrentValue.MixSeedCount;

        var ids = await _database.Songs
            .AsNoTracking()
            .OrderBy(song => song.Id)
            .Select(song => song.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var sample = Sample(ids, count, seed);
        var seeds = await LoadSeedsAsync(sample, cancellationToken).ConfigureAwait(false);

        var sampled = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join(',', sample.Select(id => id.ToString(CultureInfo.InvariantCulture)))))).ToLowerInvariant();
        var key = string.Create(
            CultureInfo.InvariantCulture,
            $"discover:mix:{seed}:{count}:{_options.CurrentValue.ListenBrainzAlgorithm}:{sampled}");
        var run = await RunAsync(key, seeds, cancellationToken).ConfigureAwait(false);

        return await FinishAsync("mix", seed, run, limit, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<PagedResult<DiscoverDismissal>> ListDismissalsAsync(
        PagingSpec paging,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(paging);

        var query = _database.DiscoverDismissals.AsNoTracking();
        var total = await query.CountAsync(cancellationToken).ConfigureAwait(false);

        var ordered = paging.SortKey?.ToLowerInvariant() switch
        {
            "artist" => paging.Descending
                ? query.OrderByDescending(row => row.ArtistKey)
                : query.OrderBy(row => row.ArtistKey),
            "title" => paging.Descending
                ? query.OrderByDescending(row => row.TitleKey)
                : query.OrderBy(row => row.TitleKey),
            _ => paging.Descending
                ? query.OrderByDescending(row => row.CreatedAt)
                : query.OrderBy(row => row.CreatedAt),
        };

        // The id breaks ties so a page boundary never repeats or skips a row.
        var records = await (paging.Descending ? ordered.ThenByDescending(row => row.Id) : ordered.ThenBy(row => row.Id))
            .Skip(paging.Skip)
            .Take(paging.PageSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return new PagedResult<DiscoverDismissal>(records, total);
    }

    /// <inheritdoc />
    public async Task<DiscoverDismissal> DismissAsync(DiscoverDismissalInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (string.IsNullOrWhiteSpace(input.Artist) || string.IsNullOrWhiteSpace(input.Title))
        {
            throw new DiscoverValidationException("A dismissal needs an artist and a title.");
        }

        string? mbid = null;
        if (!string.IsNullOrWhiteSpace(input.MbRecordingId))
        {
            if (!Guid.TryParse(input.MbRecordingId.Trim(), out var parsed))
            {
                throw new DiscoverValidationException("mbRecordingId is not a MusicBrainz id.");
            }

            mbid = parsed.ToString("D", CultureInfo.InvariantCulture);
        }

        var artistKey = TextMatching.NormalizeArtist(input.Artist);
        var titleKey = TextMatching.Normalize(input.Title);

        if (artistKey.Length == 0 || titleKey.Length == 0)
        {
            throw new DiscoverValidationException("A dismissal needs an artist and a title with letters or digits in them.");
        }

        var existing = await _database.DiscoverDismissals
            .FirstOrDefaultAsync(
                row => (mbid != null && row.MbRecordingId == mbid)
                    || (row.ArtistKey == artistKey && row.TitleKey == titleKey),
                cancellationToken)
            .ConfigureAwait(false);

        if (existing is not null)
        {
            return existing;
        }

        var row = new DiscoverDismissal
        {
            MbRecordingId = mbid,
            Artist = Truncate(input.Artist.Trim()),
            Title = Truncate(input.Title.Trim()),
            ArtistKey = artistKey,
            TitleKey = titleKey,
        };
        _database.DiscoverDismissals.Add(row);

        try
        {
            await _database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            // A second request dismissed the same song first: the unique index kept one row, and that is the answer.
            _database.Entry(row).State = EntityState.Detached;

            var winner = await _database.DiscoverDismissals
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    candidate => (mbid != null && candidate.MbRecordingId == mbid)
                        || (candidate.ArtistKey == artistKey && candidate.TitleKey == titleKey),
                    cancellationToken)
                .ConfigureAwait(false);

            return winner ?? throw new InvalidOperationException("The dismissal could not be stored.");
        }

        return row;
    }

    /// <inheritdoc />
    public async Task<bool> UndoDismissalAsync(long id, CancellationToken cancellationToken)
    {
        var row = await _database.DiscoverDismissals
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken)
            .ConfigureAwait(false);

        if (row is null)
        {
            return false;
        }

        _database.DiscoverDismissals.Remove(row);
        await _database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return true;
    }

    /// <summary>Picks <paramref name="count"/> ids with a partial Fisher-Yates shuffle that depends only on the seed.</summary>
    internal static List<long> Sample(IReadOnlyList<long> ids, int count, int seed)
    {
        var pool = ids.ToArray();
        var take = Math.Min(Math.Max(count, 0), pool.Length);
        var random = new Random(seed);

        for (var i = 0; i < take; i++)
        {
            var j = random.Next(i, pool.Length);
            (pool[i], pool[j]) = (pool[j], pool[i]);
        }

        return [.. pool.Take(take)];
    }

    private static string Truncate(string value) => value.Length <= 512 ? value : value[..512];

    private async Task<List<RecommendationSeed>> LoadSeedsAsync(
        List<long> ids,
        CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var rows = await _database.Songs
            .AsNoTracking()
            .Where(song => ids.Contains(song.Id))
            .Select(song => new SeedRow(
                song.Id,
                song.Title,
                song.PrimaryArtist.Name,
                song.ArtistCredit,
                song.MbRecordingId,
                song.DeezerId))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var byId = rows.ToDictionary(row => row.Id);

        // Keep the order the ids came in: for a mix it is the order the sample drew them.
        return
        [
            .. ids
                .Where(byId.ContainsKey)
                .Select(id => byId[id])
                .Select(row => new RecommendationSeed(
                    row.Id,
                    row.Title,
                    string.IsNullOrWhiteSpace(row.ArtistName) ? row.ArtistCredit : row.ArtistName,
                    string.IsNullOrWhiteSpace(row.MbRecordingId) ? null : row.MbRecordingId.ToLowerInvariant(),
                    row.DeezerId)),
        ];
    }

    /// <summary>Serves the merged candidates of a seed from the cache, or asks every source and merges.</summary>
    private async Task<CachedRun> RunAsync(
        string cacheKey,
        IReadOnlyList<RecommendationSeed> seeds,
        CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(cacheKey, out CachedRun? cached) && cached is not null)
        {
            return cached;
        }

        // A person is waiting on the page: a source behind a long Retry-After fails at once.
        using var interactive = InteractiveRequests.Begin();

        // The deadline covers every source together; the caller's own cancellation still propagates.
        using var deadline = new CancellationTokenSource(RequestDeadline, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);

        var runs = await Task.WhenAll(_sources.Select(source => AskAsync(source, seeds, linked.Token, cancellationToken)))
            .ConfigureAwait(false);

        var run = new CachedRun(
            seeds,
            [.. runs.Select(item => new DiscoverSourceInfo(item.Name, StatusName(item.Status)))],
            SuggestionMerger.Merge(runs));

        // A request in which no source answered says nothing about the song; try again next time. One in
        // which a source failed is kept only briefly, so the failure does not outlive the outage.
        var hours = _options.CurrentValue.CacheHours;
        if (hours > 0 && runs.Any(item => item.Status == RecommendationSourceStatus.Answered))
        {
            _cache.Set(cacheKey, run, runs.Any(item => item.HadFailure) ? PartialCacheTime : TimeSpan.FromHours(hours));
        }

        return run;
    }

    /// <summary>
    /// Asks one source about each seed in turn, and stops at the first failure. When the request deadline
    /// fires, the seeds not yet asked count as failed; the caller's own cancellation is rethrown.
    /// </summary>
    private async Task<SourceRun> AskAsync(
        IRecommendationSource source,
        IReadOnlyList<RecommendationSeed> seeds,
        CancellationToken cancellationToken,
        CancellationToken callerToken)
    {
        var asked = 0;
        var lists = new List<IReadOnlyList<RecommendationCandidate>>();
        var answered = false;
        var failed = false;

        foreach (var seed in seeds)
        {
            RecommendationSourceResult result;

            try
            {
                result = await source.GetAsync(seed, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !callerToken.IsCancellationRequested)
            {
                LogSourceFailed(_logger, source.Name, exception);
                result = RecommendationSourceResult.Failed;
            }

            if (result.Status != RecommendationSourceStatus.Skipped)
            {
                asked++;
            }

            switch (result.Status)
            {
                case RecommendationSourceStatus.Answered:
                    answered = true;
                    lists.Add(result.Candidates);
                    break;
                case RecommendationSourceStatus.Failed:
                    failed = true;
                    break;
                default:
                    break;
            }

            if (failed)
            {
                break;
            }
        }

        var status = answered
            ? RecommendationSourceStatus.Answered
            : failed ? RecommendationSourceStatus.Failed : RecommendationSourceStatus.Skipped;

        return new SourceRun(source.Name, source.Weight, status, lists, failed, asked);
    }

    /// <summary>Applies the filters that must not be cached: the library, the seeds and the dismissals.</summary>
    private async Task<DiscoverResult> FinishAsync(
        string mode,
        int? mixSeed,
        CachedRun run,
        int limit,
        CancellationToken cancellationToken)
    {
        var library = await _database.Songs
            .AsNoTracking()
            .Select(song => new LibraryRow(
                song.MbRecordingId,
                song.DeezerId,
                song.Isrcs,
                song.Title,
                song.ArtistCredit,
                song.PrimaryArtist.Name,
                song.Id))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var seedIds = run.Seeds.Select(seed => seed.SongId).ToList();
        var covers = seedIds.Count == 0
            ? []
            : await _database.Songs
                .AsNoTracking()
                .Where(song => seedIds.Contains(song.Id))
                .Select(song => new { song.Id, Cover = song.AlbumContext != null ? song.AlbumContext.CoverUrl : null })
                .ToDictionaryAsync(row => row.Id, row => row.Cover, cancellationToken)
                .ConfigureAwait(false);

        var dismissals = await _database.DiscoverDismissals
            .AsNoTracking()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var suggestions = SuggestionMerger.Filter(
            run.Candidates,
            library,
            run.Seeds,
            dismissals,
            _options.CurrentValue.MaxPerArtist);

        var shown = Math.Clamp(limit, 1, MaxLimit);

        // New songs come first and are the only ones the limit and the total count: a library full of
        // high-scoring songs must not push the new ones off the first page. The songs the library already
        // has follow, as far down the ranking as the last new song shown (all of them when the list is short).
        var fresh = suggestions.Where(suggestion => !suggestion.InLibrary).ToList();
        var page = fresh.Take(shown).ToList();
        var cutoff = fresh.Count > shown ? page[^1].Score : double.NegativeInfinity;
        page.AddRange(suggestions.Where(suggestion => suggestion.InLibrary && suggestion.Score >= cutoff));

        return new DiscoverResult(
            mode,
            mixSeed,
            shown,
            fresh.Count,
            [.. run.Seeds.Select(seed => new DiscoverSeedInfo(
                seed.SongId,
                seed.Title,
                seed.Artist,
                covers.TryGetValue(seed.SongId, out var cover) && !string.IsNullOrWhiteSpace(cover) ? cover : null))],
            run.Sources,
            page);
    }

    private static string StatusName(RecommendationSourceStatus status) => status switch
    {
        RecommendationSourceStatus.Answered => "answered",
        RecommendationSourceStatus.Failed => "failed",
        _ => "skipped",
    };

    [LoggerMessage(Level = LogLevel.Debug, Message = "Discover source {Source} failed.")]
    private static partial void LogSourceFailed(ILogger logger, string source, Exception exception);

    private sealed record SeedRow(
        long Id,
        string Title,
        string ArtistName,
        string ArtistCredit,
        string? MbRecordingId,
        long? DeezerId);

    private sealed record CachedRun(
        IReadOnlyList<RecommendationSeed> Seeds,
        IReadOnlyList<DiscoverSourceInfo> Sources,
        IReadOnlyList<DiscoverSuggestion> Candidates);
}
