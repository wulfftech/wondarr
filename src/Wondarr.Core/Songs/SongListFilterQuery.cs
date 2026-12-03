using Microsoft.EntityFrameworkCore;
using Wondarr.Core.Domain;
using Wondarr.Core.Persistence;

namespace Wondarr.Core.Songs;

/// <summary>
/// The one place a <see cref="SongListFilter"/> becomes a query, so the song list and the artist posters can
/// never disagree about which songs a filter matches.
/// </summary>
public static class SongListFilterQuery
{
    /// <summary>The escape character of the <c>LIKE</c> patterns the term filter builds.</summary>
    private const string LikeEscape = "\\";

    /// <summary>Narrows <paramref name="query"/> to the songs <paramref name="filter"/> matches.</summary>
    /// <param name="query">The songs to narrow.</param>
    /// <param name="filter">The filters; every one that is set applies (AND).</param>
    /// <param name="database">The database, for the quality profiles the cutoff filter reads.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The narrowed query.</returns>
    public static async Task<IQueryable<Song>> ApplyFilterAsync(
        this IQueryable<Song> query,
        SongListFilter filter,
        WondarrDbContext database,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(database);

        if (filter.ArtistId is { } id)
        {
            // Any credited artist, not just the primary one: a featured guest still owns the song.
            query = query.Where(song => song.Artists.Any(credit => credit.ArtistId == id));
        }

        if (filter.Monitored is { } wanted)
        {
            query = query.Where(song => song.Monitored == wanted);
        }

        if (!string.IsNullOrWhiteSpace(filter.Term))
        {
            var pattern = "%" + EscapeLike(filter.Term.Trim()) + "%";
            query = query.Where(song =>
                EF.Functions.Like(song.Title, pattern, LikeEscape)
                || EF.Functions.Like(song.ArtistCredit, pattern, LikeEscape));
        }

        if (filter.HasFile is { } hasFile)
        {
            query = hasFile
                ? query.Where(song => song.File != null)
                : query.Where(song => song.File == null);
        }

        if (filter.LibraryId is { } libraryId)
        {
            query = query.Where(song => song.LibraryId == libraryId);
        }

        if (filter.QualityProfileId is { } profileId)
        {
            query = query.Where(song => song.QualityProfileId == profileId);
        }

        if (filter.QualityId is { } qualityId)
        {
            query = query.Where(song => song.File != null && song.File.QualityId == qualityId);
        }

        if (!string.IsNullOrWhiteSpace(filter.Tag))
        {
            // An exact match in SQL: every writer stores tags through SongTags.Normalize (lower-case,
            // trimmed), so the filter value is normalised the same way rather than the column.
            var tag = filter.Tag.Trim().ToLowerInvariant();
            query = query.Where(song => song.Tags.Contains(tag));
        }

        if (filter.CutoffMet is { } cutoffMet)
        {
            // The cutoff lives in the profile's item list (JSON), so it cannot be a SQL predicate:
            // decide on the narrowed set in memory, then let SQL sort and page the surviving ids.
            // A song without a file meets no cutoff and misses none, so it is in neither answer.
            var candidates = await query
                .Where(song => song.File != null)
                .Select(song => new { song.Id, song.QualityProfileId, song.File!.QualityId })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var profiles = await database.QualityProfiles
                .AsNoTracking()
                .ToDictionaryAsync(profile => profile.Id, cancellationToken)
                .ConfigureAwait(false);

            var matching = candidates
                .Where(candidate => (profiles.TryGetValue(candidate.QualityProfileId, out var profile)
                    && profile.MeetsCutoff(candidate.QualityId)) == cutoffMet)
                .Select(candidate => candidate.Id)
                .ToList();

            query = query.Where(song => matching.Contains(song.Id));
        }

        return query;
    }

    /// <summary>Makes <c>%</c>, <c>_</c> and the escape character itself match literally in a <c>LIKE</c> pattern.</summary>
    private static string EscapeLike(string term) =>
        term.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
}
