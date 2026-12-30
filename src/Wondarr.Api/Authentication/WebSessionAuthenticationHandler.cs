using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace Wondarr.Api.Authentication;

/// <summary>
/// Lets the web UI call the API on its own session, without the API key: a request that passes the <c>UI</c>
/// policy (a login, the local-network bypass, or no authentication at all) is let in.
/// <para>
/// The request has to carry <see cref="HeaderName"/>. A browser sends the session cookie, and is on the local
/// network, for any page that makes it send a request; only the web UI's own pages can add this header,
/// because for another site the browser asks permission first and Wondarr never gives it (CSRF).
/// </para>
/// </summary>
public sealed class WebSessionAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    /// <summary>The scheme name.</summary>
    public const string SchemeName = "Web";

    /// <summary>The header the web UI sends with every API request.</summary>
    public const string HeaderName = "X-Wondarr-Client";

    /// <summary>The value of <see cref="HeaderName"/>.</summary>
    public const string HeaderValue = "web";

    private readonly IAuthorizationPolicyProvider _policies;
    private readonly IAuthorizationService _authorization;

    /// <summary>Initialises a new instance of the <see cref="WebSessionAuthenticationHandler"/> class.</summary>
    public WebSessionAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IAuthorizationPolicyProvider policies,
        IAuthorizationService authorization)
        : base(options, logger, encoder)
    {
        _policies = policies;
        _authorization = authorization;
    }

    /// <summary>Whether the request says it comes from the web UI.</summary>
    /// <param name="request">The request.</param>
    public static bool IsWebRequest(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        return string.Equals(request.Headers[HeaderName], HeaderValue, StringComparison.Ordinal);
    }

    /// <inheritdoc />
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!IsWebRequest(Request))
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

        // The local-network bypass lets a caller in without a login, so the identity is this scheme's own.
        var identity = new ClaimsIdentity(user.Claims, SchemeName, "user", "identifier");

        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }
}
