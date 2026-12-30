using System.Security.Claims;
using Wondarr.Api.Authentication.DomainSignIn;
using Wondarr.Api.Authentication.ProxySignIn;
using Wondarr.Core.Authentication;
using Wondarr.Core.Configuration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Wondarr.Api.Authentication;

/// <summary>
/// What the Forms session ticket carries and how it is checked. The ticket holds a credential
/// stamp (<see cref="ICredentialStore.GetStampAsync"/>), so changing the username or password ends
/// every other session (R-036).
/// </summary>
internal static class FormsSession
{
    /// <summary>The claim that holds the credential stamp.</summary>
    public const string StampClaim = "stamp";

    /// <summary>Builds the principal for a sign-in, stamped with the current credentials.</summary>
    public static async Task<ClaimsPrincipal> CreatePrincipalAsync(
        string username,
        ICredentialStore credentials,
        CancellationToken cancellationToken)
    {
        var claims = new List<Claim>
        {
            new("user", username),
            new("AuthType", nameof(AuthenticationMethod.Forms)),
        };

        var stamp = await credentials.GetStampAsync(cancellationToken).ConfigureAwait(false);

        if (stamp is not null)
        {
            claims.Add(new Claim(StampClaim, stamp));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Cookies", "user", "identifier"));
    }

    /// <summary>
    /// Rejects a ticket whose stamp no longer matches the stored credentials. A ticket without a
    /// stamp (issued before stamps existed) is rejected too: it signs in again once. A session the proxy
    /// started, or a domain account, has a stamp of its own and is checked against those settings instead.
    /// </summary>
    public static async Task ValidateAsync(CookieValidatePrincipalContext context)
    {
        if (await IsCurrentAsync(context.HttpContext, context.Principal, context.Properties.IssuedUtc).ConfigureAwait(false))
        {
            return;
        }

        context.RejectPrincipal();

        // A page polls the API all the time. A poll that was on its way while the login was changed must not
        // delete the cookie the change has just issued, so only a page load clears a dead one.
        if (!WebSessionAuthenticationHandler.IsWebRequest(context.HttpContext.Request))
        {
            await context.HttpContext.SignOutAsync(nameof(AuthenticationMethod.Forms)).ConfigureAwait(false);
        }
    }

    private static async Task<bool> IsCurrentAsync(HttpContext context, ClaimsPrincipal? principal, DateTimeOffset? issued)
    {
        var stamp = principal?.FindFirst(StampClaim)?.Value;
        var startedBy = principal?.FindFirst(SessionRights.AuthTypeClaim)?.Value;

        if (startedBy == DomainSession.AuthType)
        {
            return DomainSession.Read(principal!) is { } session &&
                issued is { } started &&
                await context.RequestServices
                    .GetRequiredService<DomainSignInService>()
                    .IsSessionValidAsync(session.Sid, session.PasswordSet, session.Stamp, started, context.RequestAborted)
                    .ConfigureAwait(false);
        }

        if (startedBy == ProxySession.AuthType)
        {
            var proxy = context.RequestServices.GetRequiredService<ProxySignInService>();
            var state = await proxy.GetAsync(context.RequestAborted).ConfigureAwait(false);

            return proxy.IsSessionValid(context.Request, state, principal!.FindFirst("user")?.Value, stamp);
        }

        var credentials = context.RequestServices.GetRequiredService<ICredentialStore>();
        var current = await credentials.GetStampAsync(context.RequestAborted).ConfigureAwait(false);

        return current is not null && string.Equals(current, stamp, StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether the cookie should carry <c>Secure</c>: the request is HTTPS, or a proxy says the
    /// visitor's side was (first <c>X-Forwarded-Proto</c> value). A spoofed header can only make the
    /// caller's own cookie stricter (R-058).
    /// </summary>
    public static bool IsSecureRequest(HttpRequest request)
    {
        if (request.IsHttps)
        {
            return true;
        }

        var forwarded = request.Headers["X-Forwarded-Proto"].ToString();
        var first = forwarded.Split(',', 2)[0].Trim();

        return first.Equals("https", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Adds <c>Secure</c> to every cookie the Forms scheme writes (sign-in and sliding renewal) when
/// <see cref="FormsSession.IsSecureRequest"/> says so.
/// </summary>
internal sealed class SecureAwareCookieManager : ICookieManager
{
    private readonly ChunkingCookieManager _inner = new();

    public string? GetRequestCookie(HttpContext context, string key) => _inner.GetRequestCookie(context, key);

    public void AppendResponseCookie(HttpContext context, string key, string? value, CookieOptions options)
    {
        if (FormsSession.IsSecureRequest(context.Request))
        {
            options.Secure = true;
        }

        _inner.AppendResponseCookie(context, key, value, options);
    }

    public void DeleteCookie(HttpContext context, string key, CookieOptions options)
    {
        if (FormsSession.IsSecureRequest(context.Request))
        {
            options.Secure = true;
        }

        _inner.DeleteCookie(context, key, options);
    }
}
