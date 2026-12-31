using System.Text.RegularExpressions;
using Wondarr.Api.Middleware;
using Wondarr.Api.Songs;
using Wondarr.Core.Albums;
using Wondarr.Core.Domain;
using Wondarr.Core.Identity;
using Wondarr.Core.Metadata.Deezer;
using Wondarr.Core.Metadata.Http;
using Wondarr.Core.Requests;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Wondarr.Api.Requests;

/// <summary>
/// What somebody who requests can do, the same on the request page and in the app: search, preview, ask, and
/// follow their own requests. Which requester is asking, and whether they may, is the derived controller's, and so are
/// the routes of the requests themselves, which differ between the two.
/// </summary>
[MetadataUnavailableFilter]
public abstract partial class RequestingController : ControllerBase
{
    private const int SearchLimit = 20;
    private const int MaxTermLength = 200;

    private readonly IMusicRequestService _requests;
    private readonly RequestPageLimits _limits;

    /// <summary>Initialises a new instance of the <see cref="RequestingController"/> class.</summary>
    /// <param name="requests">Makes and lists requests.</param>
    /// <param name="limits">How often each of these may be used.</param>
    protected RequestingController(IMusicRequestService requests, RequestPageLimits limits)
    {
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(limits);

        _requests = requests;
        _limits = limits;
    }

    /// <summary>The requester behind this call. Every read and cancel is filtered by it.</summary>
    protected abstract long RequesterId { get; }

    /// <summary>Who is asking has a session, and what is left of their week's limit.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    [HttpGet("me")]
    public async Task<ActionResult<MeResource>> Me(CancellationToken cancellationToken)
    {
        var allowance = await _requests.GetAllowanceAsync(RequesterId, cancellationToken).ConfigureAwait(false);

        return Ok(new MeResource(allowance.Left));
    }

    /// <summary>Searches for songs, albums or artists.</summary>
    /// <param name="kind">What to search for.</param>
    /// <param name="term">What was typed.</param>
    /// <param name="identities">Searches songs.</param>
    /// <param name="albums">Searches albums.</param>
    /// <param name="deezer">Searches artists.</param>
    /// <param name="cancellationToken">Cancels the search.</param>
    [HttpGet("search")]
    public async Task<ActionResult<IReadOnlyList<SearchResultResource>>> Search(
        [FromQuery] MusicRequestKind kind,
        [FromQuery] string? term,
        [FromServices] IIdentityResolver identities,
        [FromServices] IAlbumService albums,
        [FromServices] IDeezerClient deezer,
        CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(kind) || string.IsNullOrWhiteSpace(term) || term.Length > MaxTermLength)
        {
            return Problem(
                title: "Invalid search",
                detail: $"Enter 1 to {MaxTermLength} characters",
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (_limits.Search(HttpContext, RequesterId, out var place) is { } refused)
        {
            return refused;
        }

        using (place)
        {
            var results = kind switch
            {
                MusicRequestKind.Song => (await identities
                        .SearchPartialAsync(term, SearchLimit, cancellationToken)
                        .ConfigureAwait(false))
                    .Items.Select(SearchResultResource.From).OfType<SearchResultResource>().ToList(),
                MusicRequestKind.Album => (await albums
                        .SearchPartialAsync(term, SearchLimit, cancellationToken)
                        .ConfigureAwait(false))
                    .Items.Select(SearchResultResource.From).OfType<SearchResultResource>().ToList(),
                _ => await SearchArtistsAsync(deezer, term, cancellationToken).ConfigureAwait(false),
            };

            var statuses = await _requests
                .GetStatusesAsync(RequesterId, [.. results.Select(result => result.ToLookup())], cancellationToken)
                .ConfigureAwait(false);

            return Ok(results
                .Select(result => statuses.TryGetValue(result.ToLookup(), out var status)
                    ? result with { Status = status }
                    : result)
                .ToList());
        }
    }

    /// <summary>A fresh 30 s preview address for one song.</summary>
    /// <param name="deezerId">The song's Deezer id.</param>
    /// <param name="isrc">Its ISRC, when it has no Deezer id.</param>
    /// <param name="deezer">Answers with the address.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    [HttpGet("preview")]
    public async Task<ActionResult<PreviewResource>> Preview(
        [FromQuery] long? deezerId,
        [FromQuery] string? isrc,
        [FromServices] IDeezerClient deezer,
        CancellationToken cancellationToken)
    {
        if (deezerId is null or <= 0 && (isrc is null || !IsrcPattern().IsMatch(isrc)))
        {
            return NotFound();
        }

        if (_limits.Preview(HttpContext, RequesterId) is { } refused)
        {
            return refused;
        }

        var trackId = deezerId is > 0
            ? deezerId
            : (await deezer.GetTrackByIsrcAsync(isrc!, cancellationToken).ConfigureAwait(false))?.Id;
        var url = trackId is { } id
            ? await deezer.GetFreshPreviewUrlAsync(id, cancellationToken).ConfigureAwait(false)
            : null;

        return string.IsNullOrWhiteSpace(url) ? NotFound() : Ok(new PreviewResource(url));
    }

    /// <summary>The requester's own requests, newest first.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    protected async Task<ActionResult<IReadOnlyList<OwnRequestResource>>> ListOwnAsync(CancellationToken cancellationToken)
    {
        var views = await _requests.ListForAsync(RequesterId, cancellationToken).ConfigureAwait(false);

        return Ok(views.Select(OwnRequestResource.From).ToList());
    }

    /// <summary>Asks for a song, an album or an artist.</summary>
    /// <param name="resource">What to ask for.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>What it reads as now; 409 when it does not fit the week's limit.</returns>
    protected async Task<ActionResult<RequestAnswerResource>> CreateOwnAsync(
        RequestInputResource resource,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);

        // The JSON reader takes any integer for an enum.
        if (!Enum.IsDefined(resource.Kind))
        {
            return Problem(title: "Invalid request", statusCode: StatusCodes.Status400BadRequest);
        }

        if (_limits.Request(HttpContext, RequesterId) is { } refused)
        {
            return refused;
        }

        // Somebody is waiting: a provider that asks for a long pause answers as unavailable instead.
        using var interactive = InteractiveRequests.Begin();

        try
        {
            var outcome = await _requests
                .CreateAsync(
                    RequesterId,
                    resource.Kind,
                    resource.Source ?? string.Empty,
                    resource.Id ?? string.Empty,
                    cancellationToken)
                .ConfigureAwait(false);

            return outcome switch
            {
                RequestOutcome.Accepted accepted => Ok(new RequestAnswerResource(accepted.View.Status)),
                RequestOutcome.AlreadyHeld held => Ok(new RequestAnswerResource(held.Status)),
                RequestOutcome.Refused => AccessOff(),
                RequestOutcome.OverLimit over => Problem(
                    title: "Over the weekly limit",
                    detail: $"{Songs(over.Songs)}, {over.Left} left this week",
                    statusCode: StatusCodes.Status409Conflict),
                _ => Problem(title: "Not found", detail: "No songs found", statusCode: StatusCodes.Status404NotFound),
            };
        }
        catch (ArgumentException)
        {
            return Problem(title: "Invalid request", statusCode: StatusCodes.Status400BadRequest);
        }
    }

    /// <summary>Takes back a request the owner has not answered.</summary>
    /// <param name="id">The request; somebody else's is not found.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    protected async Task<IActionResult> CancelOwnAsync(long id, CancellationToken cancellationToken) =>
        await _requests.CancelAsync(RequesterId, id, cancellationToken).ConfigureAwait(false)
            ? NoContent()
            : NotFound();

    /// <summary>The answer when access was turned off while a request was being looked up.</summary>
    protected virtual ActionResult AccessOff() => Unauthorized();

    private static async Task<List<SearchResultResource>> SearchArtistsAsync(
        IDeezerClient deezer,
        string term,
        CancellationToken cancellationToken)
    {
        using var interactive = InteractiveRequests.Begin();
        var found = await deezer.SearchArtistsAsync(term.Trim(), SearchLimit, cancellationToken).ConfigureAwait(false);

        return [.. found.Data.Where(artist => artist.Id > 0).Select(SearchResultResource.From)];
    }

    [GeneratedRegex("^[A-Za-z]{2}[A-Za-z0-9]{3}[0-9]{7}$", RegexOptions.CultureInvariant)]
    private static partial Regex IsrcPattern();

    private static string Songs(int count) => count == 1 ? "1 song" : $"{count} songs";
}
