using Wondarr.Api.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Wondarr.Api.SystemInfo;

/// <summary>Mints the token the web UI opens the event stream with.</summary>
[ApiController]
[Route("api/v1/system/event-token")]
public sealed class EventTokenController : ControllerBase
{
    private readonly EventTokenService _tokens;

    /// <summary>Initialises a new instance of the <see cref="EventTokenController"/> class.</summary>
    /// <param name="tokens">Mints and checks the tokens.</param>
    public EventTokenController(EventTokenService tokens) => _tokens = tokens;

    /// <summary>Mints a token for <c>/signalr/events</c>, good for an hour.</summary>
    /// <returns>The token.</returns>
    [HttpPost]
    [Produces("application/json")]
    [ProducesResponseType<EventTokenResource>(StatusCodes.Status200OK)]
    public IActionResult Create() =>
        Ok(new EventTokenResource(_tokens.Mint(), (int)EventTokenService.Lifetime.TotalSeconds));
}

/// <summary>An event stream token.</summary>
/// <param name="Token">Send as <c>?access_token=</c> to <c>/signalr/events</c>.</param>
/// <param name="ExpiresInSeconds">How long the token, and a stream opened with it, lasts.</param>
public sealed record EventTokenResource(string Token, int ExpiresInSeconds);
