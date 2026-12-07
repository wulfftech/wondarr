using Wondarr.Core.Identity;

namespace Wondarr.Core.Discover;

/// <summary>What one source returned across every seed of a request.</summary>
/// <param name="Name">The source's name.</param>
/// <param name="Weight">The source's weight.</param>
/// <param name="Status">Whether it answered for at least one seed, failed for all, or had nothing to ask.</param>
/// <param name="Lists">One ranked list per seed the source answered for.</param>
/// <param name="HadFailure">Whether the source failed for at least one seed.</param>
/// <param name="SeedsAsked">How many seeds the source was asked about and did not skip; defaults to the lists it answered.</param>
internal sealed record SourceRun(
    string Name,
    double Weight,
    RecommendationSourceStatus Status,
    IReadOnlyList<IReadOnlyList<RecommendationCandidate>> Lists,
    bool HadFailure = false,
    int? SeedsAsked = null);

/// <summary>The columns of a library song the filters compare a suggestion against.</summary>
/// <param name="MbRecordingId">The recording MBID.</param>
/// <param name="DeezerId">The Deezer track id.</param>
/// <param name="Isrcs">The ISRCs.</param>
/// <param name="Title">The title.</param>
/// <param name="ArtistCredit">The display credit.</param>
/// <param name="ArtistName">The main artist's name.</param>
/// <param name="SongId">The song's id, which a matching suggestion carries so the page can link to it.</param>
internal sealed record LibraryRow(
    string? MbRecordingId,
    long? DeezerId,
    IReadOnlyList<string> Isrcs,
    string Title,
    string ArtistCredit,
    string ArtistName,
    long SongId = 0);

/// <summary>
/// The pure part of Discover: merging what the sources returned into one ranked list, and filtering and
/// capping it. Matching uses <see cref="TextMatching"/>, the same normaliser the identity resolver uses.
/// </summary>
internal static class SuggestionMerger
{
    /// <summary>
    /// Merges the sources' lists. Two candidates are one suggestion when they share a recording MBID, else an
    /// ISRC, else a normalised artist and title (never an empty one). A rank in one seed's list becomes a score of
    /// <c>weight × (n − index) / n</c>. Within a source the scores a song earns across seeds are summed and
    /// divided by the number of seeds asked, so a song several seeds agree on ranks higher and a radio (one
    /// seed) is unchanged; the scores of different sources then add up.
    /// </summary>
    /// <param name="runs">The sources, in the order whose first answer wins a field.</param>
    public static List<DiscoverSuggestion> Merge(IReadOnlyList<SourceRun> runs)
    {
        var groups = new List<Group>();
        var byMbid = new Dictionary<string, Group>(StringComparer.Ordinal);
        var byIsrc = new Dictionary<string, Group>(StringComparer.Ordinal);
        var byText = new Dictionary<string, Group>(StringComparer.Ordinal);

        foreach (var run in runs)
        {
            var asked = Math.Max(run.SeedsAsked ?? run.Lists.Count, 1);

            for (var listIndex = 0; listIndex < run.Lists.Count; listIndex++)
            {
                var list = run.Lists[listIndex];

                for (var index = 0; index < list.Count; index++)
                {
                    var candidate = list[index];

                    if (string.IsNullOrWhiteSpace(candidate.Title) || string.IsNullOrWhiteSpace(candidate.Artist))
                    {
                        continue;
                    }

                    var mbid = NormalizeMbid(candidate.MbRecordingId);
                    var isrc = NormalizeIsrc(candidate.Isrc);
                    var text = TextKey(candidate.Artist, candidate.Title);

                    var group = (mbid is not null && byMbid.TryGetValue(mbid, out var found) ? found : null)
                        ?? (isrc is not null && byIsrc.TryGetValue(isrc, out var foundByIsrc) ? foundByIsrc : null)
                        ?? (text is not null && byText.TryGetValue(text, out var foundByText) ? foundByText : null);

                    if (group is null)
                    {
                        group = new Group(candidate);
                        groups.Add(group);
                    }
                    else
                    {
                        group.Absorb(candidate);
                    }

                    if (mbid is not null)
                    {
                        byMbid.TryAdd(mbid, group);
                    }

                    if (isrc is not null)
                    {
                        byIsrc.TryAdd(isrc, group);
                    }

                    if (text is not null)
                    {
                        byText.TryAdd(text, group);
                    }

                    var score = run.Weight * (list.Count - index) / list.Count;
                    group.Credit(run.Name, listIndex, score, asked);
                }
            }
        }

        return [.. groups.Select(group => group.ToSuggestion()).OrderByDescending(suggestion => suggestion.Score)];
    }

    /// <summary>
    /// Drops the seeds and the dismissed, then keeps the best <paramref name="maxPerArtist"/> of each artist.
    /// What the library already holds (by MBID, ISRC, Deezer id, or artist and title) is kept but flagged
    /// with <see cref="DiscoverSuggestion.InLibrary"/> and the song's id; it does not count towards the
    /// artist cap, so flagging never changes which new songs an artist gets. The input is already
    /// best first, and the output keeps that order.
    /// </summary>
    /// <param name="merged">The merged suggestions, best first.</param>
    /// <param name="library">Every song in the library.</param>
    /// <param name="seeds">The seeds of the request.</param>
    /// <param name="dismissals">What the user turned down.</param>
    /// <param name="maxPerArtist">How many suggestions one artist may keep.</param>
    public static List<DiscoverSuggestion> Filter(
        IReadOnlyList<DiscoverSuggestion> merged,
        IReadOnlyList<LibraryRow> library,
        IReadOnlyList<RecommendationSeed> seeds,
        IReadOnlyList<DiscoverDismissal> dismissals,
        int maxPerArtist)
    {
        var ownedMbids = new Dictionary<string, long>(StringComparer.Ordinal);
        var ownedIsrcs = new Dictionary<string, long>(StringComparer.Ordinal);
        var ownedDeezer = new Dictionary<long, long>();
        var ownedText = new Dictionary<string, long>(StringComparer.Ordinal);

        foreach (var row in library)
        {
            AddIfPresent(ownedMbids, NormalizeMbid(row.MbRecordingId), row.SongId);

            if (row.DeezerId is { } deezerId)
            {
                ownedDeezer.TryAdd(deezerId, row.SongId);
            }

            foreach (var isrc in row.Isrcs)
            {
                AddIfPresent(ownedIsrcs, NormalizeIsrc(isrc), row.SongId);
            }

            AddIfPresent(ownedText, TextKey(row.ArtistName, row.Title), row.SongId);
            AddIfPresent(ownedText, TextKey(row.ArtistCredit, row.Title), row.SongId);
        }

        // The seeds are songs of the library too, but a result is never about its own seed.
        var seedSongIds = seeds.Select(seed => seed.SongId).ToHashSet();
        var seedMbids = new HashSet<string>(StringComparer.Ordinal);
        var seedDeezer = new HashSet<long>();
        var seedText = new HashSet<string>(StringComparer.Ordinal);

        foreach (var seed in seeds)
        {
            AddIfPresent(seedMbids, NormalizeMbid(seed.MbRecordingId));

            if (seed.DeezerId is { } deezerId)
            {
                seedDeezer.Add(deezerId);
            }

            AddIfPresent(seedText, TextKey(seed.Artist, seed.Title));
        }

        var dismissedMbids = new HashSet<string>(StringComparer.Ordinal);
        var dismissedText = new HashSet<string>(StringComparer.Ordinal);

        foreach (var dismissal in dismissals)
        {
            AddIfPresent(dismissedMbids, NormalizeMbid(dismissal.MbRecordingId));
            if (dismissal.ArtistKey.Length > 0 && dismissal.TitleKey.Length > 0)
            {
                dismissedText.Add(dismissal.ArtistKey + "|" + dismissal.TitleKey);
            }
        }

        var perArtist = new Dictionary<string, int>(StringComparer.Ordinal);
        var kept = new List<DiscoverSuggestion>();

        foreach (var suggestion in merged)
        {
            var mbid = NormalizeMbid(suggestion.MbRecordingId);
            var isrc = NormalizeIsrc(suggestion.Isrc);
            var text = TextKey(suggestion.Artist, suggestion.Title);

            var isSeed = (mbid is not null && seedMbids.Contains(mbid))
                || (suggestion.DeezerId is { } seedDeezerId && seedDeezer.Contains(seedDeezerId))
                || (text is not null && seedText.Contains(text));

            long? ownedId = null;
            if (mbid is not null && ownedMbids.TryGetValue(mbid, out var byMbid))
            {
                ownedId = byMbid;
            }
            else if (isrc is not null && ownedIsrcs.TryGetValue(isrc, out var byIsrc))
            {
                ownedId = byIsrc;
            }
            else if (suggestion.DeezerId is { } deezerTrack && ownedDeezer.TryGetValue(deezerTrack, out var byDeezer))
            {
                ownedId = byDeezer;
            }
            else if (text is not null && ownedText.TryGetValue(text, out var byText))
            {
                ownedId = byText;
            }

            var dismissed = (mbid is not null && dismissedMbids.Contains(mbid))
                || (text is not null && dismissedText.Contains(text));

            if (isSeed || dismissed)
            {
                continue;
            }

            if (ownedId is { } songId)
            {
                // A candidate that resolves to a seed's own library row (by ISRC, or by credit and title) is the seed.
                if (seedSongIds.Contains(songId))
                {
                    continue;
                }

                kept.Add(suggestion with { InLibrary = true, SongId = songId });
                continue;
            }

            var artistKey = TextMatching.NormalizeArtist(suggestion.Artist);
            perArtist.TryGetValue(artistKey, out var count);

            if (count >= maxPerArtist)
            {
                continue;
            }

            perArtist[artistKey] = count + 1;
            kept.Add(suggestion);
        }

        return kept;
    }

    private static void AddIfPresent(HashSet<string> set, string? value)
    {
        if (value is not null)
        {
            set.Add(value);
        }
    }

    private static void AddIfPresent(Dictionary<string, long> map, string? key, long songId)
    {
        if (key is not null)
        {
            map.TryAdd(key, songId);
        }
    }

    /// <summary>The artist-and-title key, or <see langword="null"/> when either normalises to nothing.</summary>
    private static string? TextKey(string artist, string title)
    {
        var normalizedArtist = TextMatching.NormalizeArtist(artist);
        var normalizedTitle = TextMatching.Normalize(title);

        return normalizedArtist.Length == 0 || normalizedTitle.Length == 0
            ? null
            : normalizedArtist + "|" + normalizedTitle;
    }

    private static string? NormalizeMbid(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();

    private static string? NormalizeIsrc(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToUpperInvariant();

    /// <summary>One suggestion being assembled from the candidates that agree on what it is.</summary>
    private sealed class Group
    {
        private readonly Dictionary<(string Source, int List), double> _best = [];
        private readonly Dictionary<string, int> _asked = new(StringComparer.Ordinal);
        private readonly List<string> _sources = [];

        private string? _album;
        private string? _coverUrl;
        private string? _mbid;
        private string? _isrc;
        private long? _deezerId;
        private int? _durationMs;

        public Group(RecommendationCandidate first)
        {
            Title = first.Title.Trim();
            Artist = first.Artist.Trim();
            Absorb(first);
        }

        public string Title { get; }

        public string Artist { get; }

        /// <summary>Fills what this suggestion does not know yet from another candidate for the same song.</summary>
        public void Absorb(RecommendationCandidate other)
        {
            _album ??= NullIfEmpty(other.Album);
            _coverUrl ??= NullIfEmpty(other.CoverUrl);
            _mbid ??= NormalizeMbid(other.MbRecordingId);
            _isrc ??= NormalizeIsrc(other.Isrc);
            _deezerId ??= other.DeezerId;
            _durationMs ??= other.DurationMs;
        }

        /// <summary>Records a score from one seed's list; a repeat in the same list keeps the better one.</summary>
        public void Credit(string source, int list, double score, int seedsAsked)
        {
            if (!_asked.ContainsKey(source))
            {
                _sources.Add(source);
                _asked[source] = seedsAsked;
            }

            var key = (source, list);
            if (!_best.TryGetValue(key, out var best) || score > best)
            {
                _best[key] = score;
            }
        }

        public DiscoverSuggestion ToSuggestion() => new(
            Title,
            Artist,
            _album,
            _coverUrl,
            _mbid,
            _isrc,
            _deezerId,
            _durationMs,
            _sources,
            _sources.Sum(source => _best.Where(pair => pair.Key.Source == source).Sum(pair => pair.Value) / _asked[source]));

        private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
