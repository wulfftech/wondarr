using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Wondarr.Core.Domain;

namespace Wondarr.Api.Authentication;

/// <summary>
/// Lets the web UI call the API on its own session, without the API key: a request that passes the <c>UI</c>
/// policy (a login, the local-network bypass, or no authentication at all) is let in.
/// <para>
/// The request has to carry the token of <see cref="WebClientTokens"/> in <see cref="HeaderName"/>. That does
/// two things. It proves the caller got past whatever guards <c>/initialize.json</c>, which matters when a proxy
/// does the sign-in and lets <c>/api</c> through. And it stops another site's page from using a visitor's
/// session (CSRF): it cannot read the token, and the browser does not let it send the header.
/// </para>
/// </summary>
public sealed class WebSessionAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    /// <summary>The scheme name.</summary>
    public const string SchemeName = "Web";

    /// <summary>The header the web UI sends with every API request.</summary>
    public const string HeaderName = "X-Wondarr-Client";

    private readonly IAuthorizationPolicyProvider _policies;
    private readonly IAuthorizationService _authorization;
    private readonly WebClientTokens _tokens;

    /// <summary>Initialises a new instance of the <see cref="WebSessionAuthenticationHandler"/> class.</summary>
    public WebSessionAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IAuthorizationPolicyProvider policies,
        IAuthorizationService authorization,
        WebClientTokens tokens)
        : base(options, logger, encoder)
    {
        _policies = policies;
        _authorization = authorization;
        _tokens = tokens;
    }

    /// <summary>Whether the request says it comes from the web UI. It proves nothing.</summary>
    /// <param name="request">The request.</param>
    public static bool IsWebRequest(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        return request.Headers.ContainsKey(HeaderName);
    }

    /// <inheritdoc />
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!IsWebRequest(Request) || !_tokens.IsValid(Request.Headers[HeaderName]))
        {
            return AuthenticateResult.NoResult();
        }

        // The key opens everything, whoever's cookie comes along with it, and two answers would have to be weighed up.
        if ((await Context.AuthenticateAsync("API").ConfigureAwait(false)).Succeeded)
        {
            return AuthenticateResult.NoResult();
        }

        var policy = await _policies.GetPolicyAsync(UiAuthorizationPolicyProvider.PolicyName).ConfigureAwait(false);

        if (policy is null)
        {
            return AuthenticateResult.NoResult();
        }

        // The UI policy names exactly one scheme: the configured method.
        var session = await Context.AuthenticateAsync(policy.AuthenticationSchemes.Single()).ConfigureAwait(false);
        var user = session.Principal ?? new ClaimsPrincipal(new ClaimsIdentity());
        var result = await _authorization.AuthorizeAsync(user, Context, policy).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            return AuthenticateResult.NoResult();
        }

        // The local-network bypass lets a caller in without a login, so the identity is this scheme's own. Such a
        // caller may do everything, as before there were users; one with a good session counts as that user.
        var claims = session.Succeeded ? user.Claims : [AccountClaims.At(AccessLevel.Admin)];
        var identity = new ClaimsIdentity(claims, SchemeName, "user", "identifier");

        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }
}
