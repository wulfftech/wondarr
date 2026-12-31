using Wondarr.Api.Authentication;
using Wondarr.Core.Domain;
using Wondarr.Core.MediaServers;
using Wondarr.Core.Notifications;
using Microsoft.AspNetCore.Mvc;

namespace Wondarr.Api.MediaServers;

/// <summary>
/// The Jellyfin, Navidrome and autopulse settings. All the rules live in <see cref="IMediaServerConnectionService"/>;
/// this controller only maps resources and turns a refusal into an RFC 7807 problem.
/// <para>
/// No action returns a key or a password: a stored secret is shown as <see cref="NotificationSecrets.Mask"/>.
/// </para>
/// </summary>
[ApiController]
[RequiresAccess(AccessLevel.Admin)]
[Route("api/v1/mediaserver")]
public sealed class MediaServerController : ControllerBase
{
    private readonly IMediaServerConnectionService _servers;

    /// <summary>Initialises a new instance of the <see cref="MediaServerController"/> class.</summary>
    /// <param name="servers">The service that owns both connections.</param>
    public MediaServerController(IMediaServerConnectionService servers)
    {
        ArgumentNullException.ThrowIfNull(servers);

        _servers = servers;
    }

    /// <summary>Reads the connections.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    [HttpGet]
    [Produces("application/json")]
    public async Task<ActionResult<MediaServerStateResource>> Get(CancellationToken cancellationToken)
    {
        var jellyfin = await _servers.GetJellyfinAsync(cancellationToken).ConfigureAwait(false);
        var navidrome = await _servers.GetNavidromeAsync(cancellationToken).ConfigureAwait(false);
        var autopulse = await _servers.GetAutopulseAsync(cancellationToken).ConfigureAwait(false);

        return Ok(new MediaServerStateResource(
            JellyfinResource.From(jellyfin),
            NavidromeResource.From(navidrome),
            AutopulseResource.From(autopulse)));
    }

    /// <summary>Saves the Jellyfin connection. The server does not have to be up.</summary>
    /// <param name="resource">The connection to save.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    [HttpPut("jellyfin")]
    [Consumes("application/json")]
    [Produces("application/json")]
    public async Task<ActionResult<JellyfinResource>> PutJellyfin(
        [FromBody] JellyfinUpdateResource resource,
        CancellationToken cancellationToken)
    {
        try
        {
            var state = await _servers.SaveJellyfinAsync(resource.ToInput(), cancellationToken).ConfigureAwait(false);

            return Ok(JellyfinResource.From(state));
        }
        catch (Exception exception) when (IsRefusal(exception))
        {
            return Refusal(exception);
        }
    }

    /// <summary>Forgets the Jellyfin connection.</summary>
    /// <param name="cancellationToken">Cancels the write.</param>
    [HttpDelete("jellyfin")]
    public async Task<IActionResult> DeleteJellyfin(CancellationToken cancellationToken)
    {
        await _servers.RemoveJellyfinAsync(cancellationToken).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Tests the Jellyfin connection a request describes, saved or not. Always 200 once the request is
    /// valid: whether the connection works is the answer, not the status code.
    /// </summary>
    /// <param name="resource">The connection to test.</param>
    /// <param name="cancellationToken">Cancels the test.</param>
    [HttpPost("jellyfin/test")]
    [Consumes("application/json")]
    [Produces("application/json")]
    public async Task<ActionResult<MediaServerTestResource>> TestJellyfin(
        [FromBody] JellyfinUpdateResource resource,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _servers.TestJellyfinAsync(resource.ToInput(), cancellationToken).ConfigureAwait(false);

            return Ok(MediaServerTestResource.From(result));
        }
        catch (Exception exception) when (IsRefusal(exception))
        {
            return Refusal(exception);
        }
    }

    /// <summary>Saves the Navidrome connection. The server does not have to be up.</summary>
    /// <param name="resource">The connection to save.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    [HttpPut("navidrome")]
    [Consumes("application/json")]
    [Produces("application/json")]
    public async Task<ActionResult<NavidromeResource>> PutNavidrome(
        [FromBody] NavidromeUpdateResource resource,
        CancellationToken cancellationToken)
    {
        try
        {
            var state = await _servers.SaveNavidromeAsync(resource.ToInput(), cancellationToken).ConfigureAwait(false);

            return Ok(NavidromeResource.From(state));
        }
        catch (Exception exception) when (IsRefusal(exception))
        {
            return Refusal(exception);
        }
    }

    /// <summary>Forgets the Navidrome connection.</summary>
    /// <param name="cancellationToken">Cancels the write.</param>
    [HttpDelete("navidrome")]
    public async Task<IActionResult> DeleteNavidrome(CancellationToken cancellationToken)
    {
        await _servers.RemoveNavidromeAsync(cancellationToken).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Tests the Navidrome connection a request describes, saved or not. Always 200 once the request is
    /// valid: whether the connection works is the answer, not the status code.
    /// </summary>
    /// <param name="resource">The connection to test.</param>
    /// <param name="cancellationToken">Cancels the test.</param>
    [HttpPost("navidrome/test")]
    [Consumes("application/json")]
    [Produces("application/json")]
    public async Task<ActionResult<MediaServerTestResource>> TestNavidrome(
        [FromBody] NavidromeUpdateResource resource,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _servers.TestNavidromeAsync(resource.ToInput(), cancellationToken).ConfigureAwait(false);

            return Ok(MediaServerTestResource.From(result));
        }
        catch (Exception exception) when (IsRefusal(exception))
        {
            return Refusal(exception);
        }
    }

    /// <summary>Saves the autopulse connection. autopulse does not have to be up.</summary>
    /// <param name="resource">The connection to save.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    [HttpPut("autopulse")]
    [Consumes("application/json")]
    [Produces("application/json")]
    public async Task<ActionResult<AutopulseResource>> PutAutopulse(
        [FromBody] AutopulseUpdateResource resource,
        CancellationToken cancellationToken)
    {
        try
        {
            var state = await _servers.SaveAutopulseAsync(resource.ToInput(), cancellationToken).ConfigureAwait(false);

            return Ok(AutopulseResource.From(state));
        }
        catch (Exception exception) when (IsRefusal(exception))
        {
            return Refusal(exception);
        }
    }

    /// <summary>Forgets the autopulse connection.</summary>
    /// <param name="cancellationToken">Cancels the write.</param>
    [HttpDelete("autopulse")]
    public async Task<IActionResult> DeleteAutopulse(CancellationToken cancellationToken)
    {
        await _servers.RemoveAutopulseAsync(cancellationToken).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Tests the autopulse connection a request describes, saved or not, without queueing a scan.
    /// Always 200 once the request is valid: whether the connection works is the answer, not the status code.
    /// </summary>
    /// <param name="resource">The connection to test.</param>
    /// <param name="cancellationToken">Cancels the test.</param>
    [HttpPost("autopulse/test")]
    [Consumes("application/json")]
    [Produces("application/json")]
    public async Task<ActionResult<MediaServerTestResource>> TestAutopulse(
        [FromBody] AutopulseUpdateResource resource,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _servers.TestAutopulseAsync(resource.ToInput(), cancellationToken).ConfigureAwait(false);

            return Ok(MediaServerTestResource.From(result));
        }
        catch (Exception exception) when (IsRefusal(exception))
        {
            return Refusal(exception);
        }
    }

    private static bool IsRefusal(Exception exception) =>
        exception is NotificationValidationException or SecretReentryException;

    /// <summary>A rejected field, or a secret that has to be entered again, as a validation problem on that field.</summary>
    private ActionResult Refusal(Exception exception)
    {
        switch (exception)
        {
            case NotificationValidationException validation:
                ModelState.AddModelError(validation.Field, validation.Detail);

                break;
            case SecretReentryException reentry:
                ModelState.AddModelError(reentry.Field, reentry.Message);

                break;
        }

        return ValidationProblem(ModelState);
    }
}
