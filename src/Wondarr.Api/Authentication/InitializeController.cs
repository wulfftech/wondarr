// Ported from Lidarr (https://github.com/Lidarr/Lidarr), src/Lidarr.Http/Frontend/InitializeJsonController.cs, GPL-3.0.
// Adapted for Wondarr: only the fields the SPA needs are returned, and the settings come from
// IOptionsMonitor<ServerOptions> rather than a cached config field.

using System.Reflection;
using Wondarr.Core.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Wondarr.Api.Authentication;

/// <summary>
/// Hands the web UI the API root, its client token, the API key and the URL base, as Lidarr's
/// <c>initialize.json</c> does. Guarded by the <c>UI</c> policy, so the key is only served to a
/// caller that already passed the UI's authentication.
/// </summary>
[Authorize(Policy = UiAuthorizationPolicyProvider.PolicyName)]
[ApiController]
[ApiExplorerSettings(IgnoreApi = true)]
public sealed class InitializeController : ControllerBase
{
    private readonly IOptionsMonitor<ServerOptions> _serverOptions;
    private readonly WebClientTokens _tokens;

    /// <summary>Initialises a new instance of the <see cref="InitializeController"/> class.</summary>
    public InitializeController(IOptionsMonitor<ServerOptions> serverOptions, WebClientTokens tokens)
    {
        _serverOptions = serverOptions;
        _tokens = tokens;
    }

    /// <summary>Returns the bootstrap payload.</summary>
    [HttpGet("/initialize.json")]
    public IActionResult Index()
    {
        var options = _serverOptions.CurrentValue;

        // The token is a credential and ends; a cached copy would be handed out after it has.
        Response.Headers.CacheControl = "no-store";

        return Ok(new InitializeResource(
            $"{options.UrlBase}/api/v1",
            _tokens.Create(),
            SessionRights.ManagesAccess(User) ? options.ApiKey : null,
            SessionRights.ManagesAccess(User),
            options.UrlBase,
            "Wondarr",
            InformationalVersion));
    }

    private static string InformationalVersion =>
        typeof(InitializeController).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? "0.0.0";
}

/// <summary>The <c>initialize.json</c> body. Carries the API key, so never log it.</summary>
/// <param name="ApiRoot">The API root, including the URL base.</param>
/// <param name="ClientToken">What the web UI sends in <c>X-Wondarr-Client</c> with every API request.</param>
/// <param name="ApiKey">The configured API key, or <see langword="null"/> for a session that may not have it.</param>
/// <param name="ManagesAccess">Whether this session may change who gets in (<see cref="SessionRights"/>).</param>
/// <param name="UrlBase">The configured URL base, or an empty string.</param>
/// <param name="InstanceName">The display name of this instance.</param>
/// <param name="Version">The informational version of the running assembly.</param>
public sealed record InitializeResource(
    string ApiRoot,
    string ClientToken,
    string? ApiKey,
    bool ManagesAccess,
    string UrlBase,
    string InstanceName,
    string Version);
