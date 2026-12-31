using System.Globalization;
using System.Text.RegularExpressions;
using Wondarr.Api.Authentication;
using Wondarr.Core.Domain;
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
[Authorize(Policy = RequesterSession.PolicyName)]
[Route("request/api")]
public sealed class RequestPageController : RequestingController
{
    /// <summary>The cookie that ties a sign-in to the browser that started it.</summary>
    internal const string PinCookieName = "WondarrRequestSignIn";

    private const string PinPurpose = "Wondarr.Requests.SignIn";
    private static readonly TimeSpan PinLifetime = TimeSpan.FromMinutes(15);

    private readonly IRequesterService _requesters;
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
        : base(requests, limits)
    {
        ArgumentNullException.ThrowIfNull(requesters);
        ArgumentNullException.ThrowIfNull(protection);

        _requesters = requesters;
        _limits = limits;
        _protector = protection.CreateProtector(PinPurpose).ToTimeLimitedDataProtector();
    }

    /// <inheritdoc />
    protected override long RequesterId => User.RequesterId();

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

    /// <summary>The requester's own requests, newest first.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    [HttpGet("requests")]
    public Task<ActionResult<IReadOnlyList<OwnRequestResource>>> List(CancellationToken cancellationToken) =>
        ListOwnAsync(cancellationToken);

    /// <summary>Asks for a song, an album or an artist.</summary>
    /// <param name="resource">What to ask for.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>What it reads as now; 409 when it does not fit the week's limit.</returns>
    [HttpPost("requests")]
    [Consumes("application/json")]
    public Task<ActionResult<RequestAnswerResource>> Create(
        [FromBody] RequestInputResource resource,
        CancellationToken cancellationToken) =>
        CreateOwnAsync(resource, cancellationToken);

    /// <summary>Takes back a request the owner has not answered.</summary>
    /// <param name="id">The request; somebody else's is not found.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    [HttpDelete("requests/{id:long}")]
    public Task<IActionResult> Cancel(long id, CancellationToken cancellationToken) =>
        CancelOwnAsync(id, cancellationToken);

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
