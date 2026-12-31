using Microsoft.AspNetCore.Mvc;
using Wondarr.Core.Domain;

namespace Wondarr.Api.Authentication.ProxySignIn;

/// <summary>Settings → General → Proxy sign-in.</summary>
[ApiController]
[RequiresAccess(AccessLevel.Admin)]
[Produces("application/json")]
public sealed class ProxySignInController : ControllerBase
{
    private readonly ProxySignInService _proxy;

    /// <summary>Initialises a new instance of the <see cref="ProxySignInController"/> class.</summary>
    /// <param name="proxy">Keeps the settings and judges a request.</param>
    public ProxySignInController(ProxySignInService proxy) => _proxy = proxy;

    /// <summary>Reads the settings. The first read makes the key.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    [HttpGet("api/v1/config/proxy-sign-in")]
    public async Task<ActionResult<ProxySignInResource>> GetProxySignIn(CancellationToken cancellationToken) =>
        Answer(await _proxy.GetWithKeyAsync(cancellationToken).ConfigureAwait(false));

    /// <summary>Saves the switch, the header and the allowed users. Switching on needs a check that passed.</summary>
    /// <param name="resource">The new values.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    [HttpPut("api/v1/config/proxy-sign-in")]
    [Consumes("application/json")]
    public async Task<ActionResult<ProxySignInResource>> UpdateProxySignIn(
        [FromBody] ProxySignInUpdateResource resource,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);

        try
        {
            return Answer(await _proxy
                .UpdateAsync(resource.Enabled, resource.UserHeader, [.. (resource.AllowedUsers ?? []).Select(ToEntry)], cancellationToken)
                .ConfigureAwait(false));
        }
        catch (ProxySignInException exception)
        {
            return Refused(exception);
        }
    }

    /// <summary>Makes a new key; the old one stops working and the sessions it started end.</summary>
    /// <param name="cancellationToken">Cancels the write.</param>
    [HttpPost("api/v1/config/proxy-sign-in/key")]
    public async Task<ActionResult<ProxySignInResource>> NewProxyKey(CancellationToken cancellationToken) =>
        Answer(await _proxy.NewKeyAsync(cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// Says what the proxy did with this very request, which the settings page sends with a made-up name in the
    /// user header. It sits under <c>/login</c> because that is where the proxy's word is taken: a proxy may
    /// treat <c>/api</c> differently.
    /// </summary>
    /// <param name="resource">The header and the made-up name.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    [HttpPost("login/proxy/check")]
    [Consumes("application/json")]
    public async Task<ActionResult<ProxyCheckResult>> CheckProxy(
        [FromBody] ProxyCheckResource resource,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);

        try
        {
            return Ok(await _proxy
                .CheckAsync(Request, resource.UserHeader, resource.Probe, cancellationToken)
                .ConfigureAwait(false));
        }
        catch (ProxySignInException exception)
        {
            return Refused(exception);
        }
    }

    private ActionResult<ProxySignInResource> Answer(ProxySignInState state)
    {
        // The body holds the key.
        Response.Headers.CacheControl = "no-store";

        return Ok(new ProxySignInResource(
            state.Settings.Enabled,
            ProxySignInService.KeyHeader,
            state.Key,
            state.Settings.UserHeader,
            [.. state.Settings.AllowedUsers.Select(entry => new ProxyUserResource(entry.Name, entry.Access))]));
    }

    // Somebody new may read until told otherwise.
    private static AllowedProxyUser ToEntry(ProxyUserUpdateResource entry) => new(entry.Name ?? string.Empty, entry.Access ?? AccessLevel.Read);

    private ActionResult Refused(ProxySignInException exception)
    {
        ModelState.AddModelError(exception.Field, exception.Message);

        return ValidationProblem(ModelState);
    }
}

/// <summary>The proxy sign-in settings.</summary>
/// <param name="Enabled">Whether the proxy's word is taken.</param>
/// <param name="KeyHeader">The header the proxy has to add the key in.</param>
/// <param name="Key">The key.</param>
/// <param name="UserHeader">The header the name comes in.</param>
/// <param name="AllowedUsers">Who may come in.</param>
public sealed record ProxySignInResource(
    bool Enabled,
    string KeyHeader,
    string? Key,
    string UserHeader,
    IReadOnlyList<ProxyUserResource> AllowedUsers);

/// <summary>Somebody the proxy may name.</summary>
/// <param name="Name">The name the proxy sends.</param>
/// <param name="Access">What they may do.</param>
public sealed record ProxyUserResource(string Name, AccessLevel Access);

/// <summary>Somebody to allow.</summary>
/// <param name="Name">The name the proxy sends.</param>
/// <param name="Access">What they may do; nothing means <c>read</c>.</param>
public sealed record ProxyUserUpdateResource(string? Name, AccessLevel? Access = null);

/// <summary>A change to the proxy sign-in settings.</summary>
/// <param name="Enabled">Whether the proxy's word is taken.</param>
/// <param name="UserHeader">The header the name comes in.</param>
/// <param name="AllowedUsers">Who may come in.</param>
public sealed record ProxySignInUpdateResource(bool Enabled, string? UserHeader, IReadOnlyList<ProxyUserUpdateResource>? AllowedUsers);

/// <summary>A proxy check.</summary>
/// <param name="UserHeader">The header the name is expected in.</param>
/// <param name="Probe">The made-up name the page sent in it.</param>
public sealed record ProxyCheckResource(string? UserHeader, string? Probe);
