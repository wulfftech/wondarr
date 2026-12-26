using System.Globalization;
using System.Text.RegularExpressions;
using Wondarr.Api.Authentication;
using Wondarr.Api.Middleware;
using Wondarr.Api.Songs;
using Wondarr.Core.Albums;
using Wondarr.Core.Domain;
using Wondarr.Core.Identity;
using Wondarr.Core.Metadata.Deezer;
using Wondarr.Core.Metadata.Http;
using Wondarr.Core.Plex;
using Wondarr.Core.Requests;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Wondarr.Api.Requests;

/// <summary>
/// The request page's API (ADR-0015): sign in with Plex, search, ask, and follow one's own requests. It is not
/// part of <c>/api/v1</c>: the API key does not open it, and its cookie opens nothing else.
/// </summary>
[ApiController]
[ApiExplorerSettings(IgnoreApi = true)]
[MetadataUnavailableFilter]
[Authorize(Policy = RequesterSession.PolicyName)]
[Route("request/api")]
public sealed partial class RequestPageController : ControllerBase
{
    /// <summary>The cookie that ties a sign-in to the browser that started it.</summary>
    internal const string PinCookieName = "WondarrRequestSignIn";

    private const string PinPurpose = "Wondarr.Requests.SignIn";
    private const int SearchLimit = 20;
    private const int MaxTermLength = 200;

    private static readonly TimeSpan PinLifetime = TimeSpan.FromMinutes(15);

    private readonly IRequesterService _requesters;
    private readonly IMusicRequestService _requests;
    private readonly RequestPageLimits _limits;
    private readonly ITimeLimitedDataProtector _protector;

    /// <summary>Initialises a new instance of the <see cref="RequestPageController"/> class.</summary>
    /// <param name="requesters">Signs people in.</param>
    /// <param name="requests">Makes and lists requests.</param>
    /// <param name="limits">How often each of these may be used.</param>
    /// <param name="protection">Seals the sign-in cookie.</param>
    public RequestPageController(
        IRequesterService requesters,
        IMusicRequestService requests,
        RequestPageLimits limits,
        IDataProtectionProvider protection)
    {
        ArgumentNullException.ThrowIfNull(requesters);
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(protection);

        _requesters = requesters;
        _requests = requests;
        _limits = limits;
        _protector = protection.CreateProtector(PinPurpose).ToTimeLimitedDataProtector();
    }

    /// <summary>Starts a sign-in: the plex.tv page to go to. It sends the browser back here once it is approved.</summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    [AllowAnonymous]
    [HttpPost("signin")]
    public async Task<ActionResult<SignInStartResource>> StartSignIn(CancellationToken cancellationToken)
    {
        if (_limits.SignInStart(HttpContext) is { } refused)
        {
            return refused;
        }

        PlexPin pin;

        try
        {
            pin = await _requesters.StartSignInAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PlexException)
        {
            return PlexUnavailable();
        }

        // Only this browser can finish the sign-in: the PIN's id is a short number somebody else could guess.
        Response.Cookies.Append(
            PinCookieName,
            _protector.Protect(pin.Id.ToString(CultureInfo.InvariantCulture), PinLifetime),
            PinCookie(PinLifetime));

        // The browser's own name for this site; behind a proxy the request's host and scheme can be another's.
        var origin = Request.Headers.Origin.ToString();
        var forward = origin.Length == 0
            ? string.Empty
            : "&forwardUrl=" + Uri.EscapeDataString($"{origin}{Request.PathBase}{RequestPageMiddleware.PagePath}/");

        return Ok(new SignInStartResource(pin.AuthUrl + forward));
    }

    /// <summary>Checks the sign-in this browser started, and starts the session once plex.tv has approved it.</summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    [AllowAnonymous]
    [HttpPost("signin/check")]
    public async Task<ActionResult<SignInCheckResource>> CheckSignIn(CancellationToken cancellationToken)
    {
        if (_limits.SignInCheck(HttpContext) is { } refused)
        {
            return refused;
        }

        if (ReadPin() is not { } pinId)
        {
            return Ok(new SignInCheckResource(RequesterSignInStatus.Expired));
        }

        RequesterSignIn result;

        try
        {
            result = await _requesters.CompleteSignInAsync(pinId, cancellationToken).ConfigureAwait(false);
        }
        catch (PlexException)
        {
            return PlexUnavailable();
        }

        if (result.Status != RequesterSignInStatus.Pending)
        {
            Response.Cookies.Delete(PinCookieName, PinCookie(null));
        }

        if (result.Requester is { } requester)
        {
            await RequesterSession.SignInAsync(HttpContext, requester).ConfigureAwait(false);
        }

        return Ok(new SignInCheckResource(result.Status));
    }

    /// <summary>Ends the session.</summary>
    [AllowAnonymous]
    [HttpPost("signout")]
    public async Task<IActionResult> EndSession()
    {
        await HttpContext.SignOutAsync(RequesterSession.SchemeName).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>Whether there is a session, and what is left of the week's limit.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    [HttpGet("me")]
    public async Task<ActionResult<MeResource>> Me(CancellationToken cancellationToken)
    {
        var allowance = await _requests.GetAllowanceAsync(User.RequesterId(), cancellationToken).ConfigureAwait(false);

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

        if (_limits.Search(HttpContext, out var place) is { } refused)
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
                .GetStatusesAsync(User.RequesterId(), [.. results.Select(result => result.ToLookup())], cancellationToken)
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

        if (_limits.Preview(HttpContext) is { } refused)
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
    [HttpGet("requests")]
    public async Task<ActionResult<IReadOnlyList<OwnRequestResource>>> List(CancellationToken cancellationToken)
    {
        var views = await _requests.ListForAsync(User.RequesterId(), cancellationToken).ConfigureAwait(false);

        return Ok(views.Select(OwnRequestResource.From).ToList());
    }

    /// <summary>Asks for a song, an album or an artist.</summary>
    /// <param name="resource">What to ask for.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>What it reads as now; 409 when it does not fit the week's limit.</returns>
    [HttpPost("requests")]
    [Consumes("application/json")]
    public async Task<ActionResult<RequestAnswerResource>> Create(
        [FromBody] RequestInputResource resource,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);

        // The JSON reader takes any integer for an enum.
        if (!Enum.IsDefined(resource.Kind))
        {
            return Problem(title: "Invalid request", statusCode: StatusCodes.Status400BadRequest);
        }

        if (_limits.Request(HttpContext) is { } refused)
        {
            return refused;
        }

        // Somebody is waiting: a provider that asks for a long pause answers as unavailable instead.
        using var interactive = InteractiveRequests.Begin();

        try
        {
            var outcome = await _requests
                .CreateAsync(
                    User.RequesterId(),
                    resource.Kind,
                    resource.Source ?? string.Empty,
                    resource.Id ?? string.Empty,
                    cancellationToken)
                .ConfigureAwait(false);

            return outcome switch
            {
                RequestOutcome.Accepted accepted => Ok(new RequestAnswerResource(accepted.View.Status)),
                RequestOutcome.AlreadyHeld held => Ok(new RequestAnswerResource(held.Status)),
                RequestOutcome.Refused => Unauthorized(),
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
    [HttpDelete("requests/{id:long}")]
    public async Task<IActionResult> Cancel(long id, CancellationToken cancellationToken) =>
        await _requests.CancelAsync(User.RequesterId(), id, cancellationToken).ConfigureAwait(false)
            ? NoContent()
            : NotFound();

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

    private long? ReadPin()
    {
        if (Request.Cookies[PinCookieName] is not { Length: > 0 } sealedPin)
        {
            return null;
        }

        try
        {
            return long.Parse(_protector.Unprotect(sealedPin), CultureInfo.InvariantCulture);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // Past its fifteen minutes, or not one of ours.
            return null;
        }
    }

    private CookieOptions PinCookie(TimeSpan? lifetime) => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Secure = FormsSession.IsSecureRequest(Request),
        Path = RequesterSession.CookiePath(HttpContext),
        MaxAge = lifetime,
    };

    private ObjectResult PlexUnavailable() => Problem(
        title: "Plex is unavailable",
        detail: "Plex did not answer. Try again.",
        statusCode: StatusCodes.Status502BadGateway);
}
