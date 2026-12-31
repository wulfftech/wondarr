using Microsoft.AspNetCore.Mvc;
using Wondarr.Api.Authentication;
using Wondarr.Api.Paging;
using Wondarr.Core.Domain;
using Wondarr.Core.Paging;
using Wondarr.Core.Songs;
using Wondarr.Core.Songs.ArtistImages;

namespace Wondarr.Api.Songs;

/// <summary>
/// The artist list the Library UI browses, its poster view and the pictures on the posters. Every rule lives in
/// <see cref="IArtistService"/>, <see cref="IArtistPosterService"/> and <see cref="IArtistImageService"/>; this
/// controller only maps their answers onto resources.
/// </summary>
[ApiController]
[RequiresAccess(AccessLevel.Read)]
[Route("api/v1/artist")]
public sealed class ArtistController : ControllerBase
{
    private const string PosterSortKey = "name";

    private readonly IArtistService _artists;
    private readonly IArtistPosterService _posters;
    private readonly IArtistImageService _images;

    /// <summary>Initialises a new instance of the <see cref="ArtistController"/> class.</summary>
    /// <param name="artists">The artist service.</param>
    /// <param name="posters">The poster service.</param>
    /// <param name="images">The artist picture service.</param>
    public ArtistController(IArtistService artists, IArtistPosterService posters, IArtistImageService images)
    {
        ArgumentNullException.ThrowIfNull(artists);
        ArgumentNullException.ThrowIfNull(posters);
        ArgumentNullException.ThrowIfNull(images);

        _artists = artists;
        _posters = posters;
        _images = images;
    }

    /// <summary>Lists every artist, sort name first, with how many songs credit them.</summary>
    /// <param name="cancellationToken">Cancels the query.</param>
    [HttpGet]
    [Produces("application/json")]
    public async Task<ActionResult<List<ArtistResource>>> GetArtists(CancellationToken cancellationToken)
    {
        var artists = await _artists.GetAllAsync(cancellationToken).ConfigureAwait(false);

        return Ok(artists.Select(artist => artist.ToResource()).ToList());
    }

    /// <summary>
    /// Lists one card per artist who is the primary artist of at least one song the filters match, by sort name.
    /// The filters are those of <c>GET /api/v1/song</c> and combine with AND. The counts are of the matching songs
    /// the artist is credited on in any role, which is what the song list shows for <c>artistId</c>.
    /// </summary>
    /// <param name="artistId">Only songs an artist is credited on, in any role.</param>
    /// <param name="monitored">Only songs with this monitored flag.</param>
    /// <param name="term">A case-insensitive substring of the title or the artist credit.</param>
    /// <param name="hasFile">Only songs that do (or do not) hold a file.</param>
    /// <param name="libraryId">Only songs filed in this library.</param>
    /// <param name="qualityProfileId">Only songs on this quality profile.</param>
    /// <param name="qualityId">Only songs whose file has this quality.</param>
    /// <param name="tag">Only songs carrying this tag.</param>
    /// <param name="cutoffMet">Only songs whose file meets (or misses) the profile's cutoff; songs without a file match neither.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    [HttpGet("poster")]
    [Produces("application/json")]
    public async Task<ActionResult<PagingResource<ArtistPosterResource>>> GetPosters(
        long? artistId,
        bool? monitored,
        string? term,
        bool? hasFile,
        long? libraryId,
        long? qualityProfileId,
        long? qualityId,
        string? tag,
        bool? cutoffMet,
        CancellationToken cancellationToken)
    {
        var requested = Request.ToPagingSpec();

        // The order is fixed (sort name, then id), whatever the query asked for; the envelope says so.
        var paging = new PagingSpec(requested.Page, requested.PageSize, PosterSortKey, descending: false);
        var filter = new SongListFilter
        {
            ArtistId = artistId,
            Monitored = monitored,
            Term = term,
            HasFile = hasFile,
            LibraryId = libraryId,
            QualityProfileId = qualityProfileId,
            QualityId = qualityId,
            Tag = tag,
            CutoffMet = cutoffMet,
        };

        var page = await _posters.GetPageAsync(paging, filter, cancellationToken).ConfigureAwait(false);

        return Ok(page.ToPagingResource(paging, PosterSortKey, poster => poster.ToResource()));
    }

    /// <summary>Reads one artist.</summary>
    /// <param name="id">The artist id.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    [HttpGet("{id:long}")]
    [Produces("application/json")]
    public async Task<ActionResult<ArtistResource>> GetArtist(long id, CancellationToken cancellationToken)
    {
        // The song count only exists on the summary list, so one artist is read from it rather than
        // from a second, count-less query.
        var artists = await _artists.GetAllAsync(cancellationToken).ConfigureAwait(false);
        var artist = artists.FirstOrDefault(summary => summary.Artist.Id == id);

        return artist is null ? NotFound() : Ok(artist.ToResource());
    }

    /// <summary>
    /// Answers the artist's picture. With <paramref name="preferLocal"/> (the default) the order is an artist picture
    /// beside the music, an album cover beside the music or inside a song file, then the Deezer photo; without it the
    /// Deezer photo comes first. Nothing is ever written beside the music.
    /// </summary>
    /// <param name="id">The artist id.</param>
    /// <param name="preferLocal">Whether art on disk is tried before Deezer.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <returns>200 with the image; 404 when the artist is unknown or no source has a picture.</returns>
    [HttpGet("{id:long}/image")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetImage(long id, [FromQuery] bool preferLocal = true, CancellationToken cancellationToken = default)
    {
        var image = await _images.FindAsync(id, preferLocal, cancellationToken).ConfigureAwait(false);

        if (image is null)
        {
            return NotFound();
        }

        // The user's own file may change, so the browser has to ask whether it is still good; Wondarr's cached copy
        // changes at most monthly.
        Response.Headers.CacheControl = image.IsLocal ? "private, no-cache" : "private, max-age=3600";
        Response.Headers.XContentTypeOptions = "nosniff";

        return PhysicalFile(image.Path, image.ContentType);
    }
}
