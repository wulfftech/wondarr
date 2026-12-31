// Ported from Lidarr (https://github.com/Lidarr/Lidarr), src/Lidarr.Http/Frontend/InitializeJsonController.cs, GPL-3.0.
// Adapted for Wondarr: only the fields the SPA needs are returned, and the settings come from
// IOptionsMonitor<ServerOptions> rather than a cached config field.

using System.Reflection;
using Wondarr.Api.Authentication.DomainSignIn;
using Wondarr.Api.Authentication.ProxySignIn;
using Wondarr.Core.Authentication;
using Wondarr.Core.Configuration;
using Wondarr.Core.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Wondarr.Api.Authentication;

/// <summary>
/// Hands the web UI the API root, its client token, the API key and the URL base, as Lidarr's
/// <c>initialize.json</c> does, and says who is asking. Guarded by the <c>UI</c> policy, and the key is only
/// served to an Admin.
/// </summary>
[Authorize(Policy = UiAuthorizationPolicyProvider.PolicyName)]
[ApiController]
[ApiExplorerSettings(IgnoreApi = true)]
[RequiresAccess(AccessLevel.Read)]
public sealed class InitializeController : ControllerBase
{
    private readonly IOptionsMonitor<ServerOptions> _serverOptions;
    private readonly WebClientTokens _tokens;
    private readonly IAccountService _accounts;

    /// <summary>Initialises a new instance of the <see cref="InitializeController"/> class.</summary>
    public InitializeController(IOptionsMonitor<ServerOptions> serverOptions, WebClientTokens tokens, IAccountService accounts)
    {
        _serverOptions = serverOptions;
        _tokens = tokens;
        _accounts = accounts;
    }

    /// <summary>Returns the bootstrap payload.</summary>
    [HttpGet("/initialize.json")]
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        var options = _serverOptions.CurrentValue;
        var account = User.AccountId() is { } id ? await _accounts.FindAsync(id, cancellationToken).ConfigureAwait(false) : null;

        // Nobody is behind a caller the home network lets in without a login; they may do everything.
        var access = User.AccountId() is null ? AccessLevel.Admin : User.Access() ?? AccessLevel.Read;

        // The token is a credential and ends; a cached copy would be handed out after it has.
        Response.Headers.CacheControl = "no-store";

        return Ok(new InitializeResource(
            $"{options.UrlBase}/api/v1",
            _tokens.Create(),
            access == AccessLevel.Admin ? options.ApiKey : null,
            new SignedInUser(account?.Id, account is null ? null : FormsSession.NameOf(account), access, SourceOf(User), account?.HasPassword == true),
            options.UrlBase,
            "Wondarr",
            InformationalVersion));
    }

    private static UserSource SourceOf(System.Security.Claims.ClaimsPrincipal user) => user.FindFirst(FormsSession.AuthTypeClaim)?.Value switch
    {
        nameof(AuthenticationMethod.Forms) => UserSource.Local,
        DomainSession.AuthType => UserSource.Domain,
        ProxySession.AuthType => UserSource.Proxy,
        _ => UserSource.None,
    };

    private static string InformationalVersion =>
        typeof(InitializeController).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? "0.0.0";
}

/// <summary>The <c>initialize.json</c> body. Carries the API key, so never log it.</summary>
/// <param name="ApiRoot">The API root, including the URL base.</param>
/// <param name="ClientToken">What the web UI sends in <c>X-Wondarr-Client</c> with every API request.</param>
/// <param name="ApiKey">The configured API key, or <see langword="null"/> below Admin.</param>
/// <param name="User">Who is signed in.</param>
/// <param name="UrlBase">The configured URL base, or an empty string.</param>
/// <param name="InstanceName">The display name of this instance.</param>
/// <param name="Version">The informational version of the running assembly.</param>
public sealed record InitializeResource(
    string ApiRoot,
    string ClientToken,
    string? ApiKey,
    SignedInUser User,
    string UrlBase,
    string InstanceName,
    string Version);

/// <summary>Who is behind the page.</summary>
/// <param name="Id">The user, or <see langword="null"/> for a caller who did not have to sign in.</param>
/// <param name="Name">What to call them.</param>
/// <param name="Access">What they may do.</param>
/// <param name="Source">How they came in.</param>
/// <param name="HasPassword">Whether they have a Wondarr password they can change.</param>
public sealed record SignedInUser(long? Id, string? Name, AccessLevel Access, UserSource Source, bool HasPassword);

/// <summary>How somebody came in.</summary>
public enum UserSource
{
    /// <summary>With a Wondarr password.</summary>
    Local,

    /// <summary>With a domain account.</summary>
    Domain,

    /// <summary>Through the proxy.</summary>
    Proxy,

    /// <summary>Without signing in.</summary>
    None,
}
