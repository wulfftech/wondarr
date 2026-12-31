using Wondarr.Api.Authentication;
using Microsoft.AspNetCore.Http;
using Wondarr.Core.Domain;
using Microsoft.AspNetCore.Mvc;

namespace Wondarr.Api.SystemInfo;

/// <summary>Mints the token the web UI opens the event stream with.</summary>
[ApiController]
[RequiresAccess(AccessLevel.Read)]
[Route("api/v1/system/event-token")]
public sealed class EventTokenController : ControllerBase
{
    private readonly EventTokenService _tokens;

    /// <summary>Initialises a new instance of the <see cref="EventTokenController"/> class.</summary>
    /// <param name="tokens">Mints and checks the tokens.</param>
    public EventTokenController(EventTokenService tokens) => _tokens = tokens;

    /// <summary>Mints a token for <c>/signalr/events</c>, good for an hour, or 15 minutes for a user. The stream carries what the caller's level may see.</summary>
    /// <returns>The token.</returns>
    [HttpPost]
    [Produces("application/json")]
    [ProducesResponseType<EventTokenResource>(StatusCodes.Status200OK)]
    public IActionResult Create()
    {
        var lifetime = User.AccountId() is null ? EventTokenService.Lifetime : EventTokenService.UserLifetime;

        return Ok(new EventTokenResource(_tokens.Mint(User.Access() ?? AccessLevel.Read, lifetime), (int)lifetime.TotalSeconds));
    }
}

/// <summary>An event stream token.</summary>
/// <param name="Token">Send as <c>?access_token=</c> to <c>/signalr/events</c>.</param>
/// <param name="ExpiresInSeconds">How long the token, and a stream opened with it, lasts.</param>
public sealed record EventTokenResource(string Token, int ExpiresInSeconds);
