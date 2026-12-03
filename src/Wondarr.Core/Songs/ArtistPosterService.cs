using Microsoft.EntityFrameworkCore;
using Wondarr.Core.Paging;
using Wondarr.Core.Persistence;

namespace Wondarr.Core.Songs;

/// <summary>One artist on the poster page.</summary>
/// <param name="Id">The artist id.</param>
/// <param name="Name">The artist's display name.</param>
/// <param name="SongCount">How many matching songs credit the artist, in any role.</param>
/// <param name="MissingCount">How many of those songs have no file.</param>
public sealed record ArtistPoster(long Id, string Name, int SongCount, int MissingCount);

/// <summary>The read side of the Library page's poster view.</summary>
public interface IArtistPosterService
{
    /// <summary>
    /// Lists the artists who are the primary artist of at least one song <paramref name="filter"/> matches,
    /// by sort name, with how many of the matching songs they are credited on and how many of those lack a file.
    /// </summary>
    /// <param name="paging">Which page to read; the order is fixed.</param>
    /// <param name="filter">The song filters, the same ones the song list takes.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The page of artists and how many artists match in total.</returns>
    Task<PagedResult<ArtistPoster>> GetPageAsync(
        PagingSpec paging,
        SongListFilter filter,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Backs the poster view. Which artists get a card follows the <em>primary</em> artist, but the counts follow the
/// <c>artistId</c> filter (a credit in any role), because the card opens the song list filtered that way and the
/// two numbers have to be what that list shows.
/// </summary>
public sealed class ArtistPosterService : IArtistPosterService
{
    private readonly WondarrDbContext _database;

    /// <summary>Initialises a new instance of the <see cref="ArtistPosterService"/> class.</summary>
    /// <param name="database">The Wondarr database.</param>
    public ArtistPosterService(WondarrDbContext database)
    {
        ArgumentNullException.ThrowIfNull(database);

        _database = database;
    }

    /// <inheritdoc />
    public async Task<PagedResult<ArtistPoster>> GetPageAsync(
        PagingSpec paging,
        SongListFilter filter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paging);
        ArgumentNullException.ThrowIfNull(filter);

        // The very query the song list applies, so a filter cannot mean one thing here and another there.
        var matching = await _database.Songs
            .AsNoTracking()
            .ApplyFilterAsync(filter, _database, cancellationToken)
            .ConfigureAwait(false);

        var primaryIds = matching.Select(song => song.PrimaryArtistId).Distinct();
        var artists = _database.Artists.AsNoTracking().Where(artist => primaryIds.Contains(artist.Id));

        var total = await artists.CountAsync(cancellationToken).ConfigureAwait(false);
        var page = await artists
            .OrderBy(artist => artist.SortName)
            .ThenBy(artist => artist.Id)
            .Skip(paging.Skip)
            .Take(paging.PageSize)
            .Select(artist => new { artist.Id, artist.Name })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (page.Count == 0)
        {
            return new PagedResult<ArtistPoster>([], total);
        }

        var pageIds = page.Select(artist => artist.Id).ToList();

        // A card opens the list with the artist filter replaced by its own artist, so the counts are taken without
        // the filter: it only chose which artists get a card.
        var counted = filter.ArtistId is null
            ? matching
            : await _database.Songs
                .AsNoTracking()
                .ApplyFilterAsync(filter with { ArtistId = null }, _database, cancellationToken)
                .ConfigureAwait(false);

        // Every credit of these artists on a matching song, whatever the role. An artist credited twice on one
        // song (main and featured) still has one song, so the songs are de-duplicated below.
        var credits = await (
            from credit in _database.SongArtists.AsNoTracking()
            where pageIds.Contains(credit.ArtistId)
            join song in counted on credit.SongId equals song.Id
            select new { credit.ArtistId, SongId = song.Id, HasFile = song.File != null })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var counts = credits
            .GroupBy(credit => credit.ArtistId)
            .ToDictionary(
                group => group.Key,
                group =>
                {
                    var songs = group.GroupBy(credit => credit.SongId).ToList();

                    return (Songs: songs.Count, Missing: songs.Count(song => !song.First().HasFile));
                });

        return new PagedResult<ArtistPoster>(
            [
                .. page.Select(artist =>
                {
                    var (songs, missing) = counts.GetValueOrDefault(artist.Id);

                    return new ArtistPoster(artist.Id, artist.Name, songs, missing);
                }),
            ],
            total);
    }
}
