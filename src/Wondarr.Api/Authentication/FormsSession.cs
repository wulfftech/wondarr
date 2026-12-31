using System.Globalization;
using System.Security.Claims;
using Wondarr.Api.Authentication.DomainSignIn;
using Wondarr.Api.Authentication.ProxySignIn;
using Wondarr.Core.Authentication;
using Wondarr.Core.Configuration;
using Wondarr.Core.Domain;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Wondarr.Api.Authentication;

/// <summary>
/// What the login cookie carries and how it is checked. It names the user, how the session was started and the
/// stamps it started with, and never the level: that is worked out from the user's row, and the list of the domain
/// or proxy, for every request (ADR-0017).
/// </summary>
internal static class FormsSession
{
    /// <summary>The claim that says how a session was started.</summary>
    public const string AuthTypeClaim = "AuthType";

    /// <summary>The claim with the user's stamp. A new password, or disabling them, makes a new one and so ends the session (R-036).</summary>
    public const string StampClaim = "stamp";

    /// <summary>The claim with the stamp of the domain or proxy settings, which ends every session they started.</summary>
    public const string ListStampClaim = "listStamp";

    /// <summary>What a cookie may hold beside the user and their stamp.</summary>
    private static readonly string[] KeptClaims = [AuthTypeClaim, ListStampClaim, DomainSession.SidClaim, DomainSession.PasswordClaim];

    /// <summary>What the menu and the log call somebody.</summary>
    /// <param name="account">The user.</param>
    public static string NameOf(Account account) => account.DomainName ?? account.Username ?? account.ProxyName ?? string.Empty;

    /// <summary>Starts a session for somebody who signed in with a Wondarr password.</summary>
    public static Task SignInAsync(HttpContext context, Account account, bool remember) =>
        SignInAsync(
            context,
            account,
            [new Claim(AuthTypeClaim, nameof(AuthenticationMethod.Forms))],
            new AuthenticationProperties { IsPersistent = remember });

    /// <summary>Starts a session.</summary>
    public static Task SignInAsync(HttpContext context, Account account, IEnumerable<Claim> claims, AuthenticationProperties properties) =>
        context.SignInAsync(nameof(AuthenticationMethod.Forms), Principal(account, claims), properties);

    /// <summary>
    /// Keeps the browser that changed a login signed in: its cookie is written again with the new stamp. A cookie of
    /// somebody else is left alone.
    /// </summary>
    /// <param name="context">The request.</param>
    /// <param name="session">The session, read before the change, while it was still good.</param>
    /// <param name="account">The user after the change.</param>
    public static Task RenewAsync(HttpContext context, AuthenticateResult session, Account account) =>
        session.Succeeded && session.Principal.AccountId() == account.Id
            ? SignInAsync(context, account, Kept(session.Principal), session.Properties)
            : Task.CompletedTask;

    /// <summary>
    /// Works out who a cookie stands for now and what they may do, or rejects it: the user is gone or disabled, or
    /// one of its stamps is not the current one. A cookie from before there were users names none and is rejected too.
    /// </summary>
    public static async Task ValidateAsync(CookieValidatePrincipalContext context)
    {
        if (await ReadAsync(context.HttpContext, context.Principal, context.Properties.IssuedUtc).ConfigureAwait(false) is { } principal)
        {
            // For this request only: the handler renews a cookie from a copy it made before this.
            context.ReplacePrincipal(principal);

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

    private static async Task<ClaimsPrincipal?> ReadAsync(HttpContext context, ClaimsPrincipal? cookie, DateTimeOffset? issued)
    {
        if (cookie?.AccountId() is not { } id)
        {
            return null;
        }

        var account = await context.RequestServices
            .GetRequiredService<IAccountService>()
            .FindAsync(id, context.RequestAborted)
            .ConfigureAwait(false);

        if (account is not { Enabled: true, SessionStamp.Length: > 0 } ||
            !string.Equals(cookie.FindFirst(StampClaim)?.Value, account.SessionStamp, StringComparison.Ordinal) ||
            !await IsCurrentAsync(context, cookie, issued, account).ConfigureAwait(false))
        {
            return null;
        }

        return Principal(account, [.. Kept(cookie), AccountClaims.At(await LevelAsync(context, account).ConfigureAwait(false))]);
    }

    /// <summary>Whether what started the session still would.</summary>
    private static async Task<bool> IsCurrentAsync(HttpContext context, ClaimsPrincipal cookie, DateTimeOffset? issued, Account account)
    {
        switch (cookie.FindFirst(AuthTypeClaim)?.Value)
        {
            case nameof(AuthenticationMethod.Forms):
                return account.HasPassword;

            case DomainSession.AuthType:
                return DomainSession.Read(cookie) is { } session &&
                    session.Sid == account.DomainSid &&
                    issued is { } started &&
                    await context.RequestServices
                        .GetRequiredService<DomainSignInService>()
                        .IsSessionValidAsync(session.Sid, session.PasswordSet, session.Stamp, started, context.RequestAborted)
                        .ConfigureAwait(false);

            case ProxySession.AuthType:
                var proxy = context.RequestServices.GetRequiredService<ProxySignInService>();
                var state = await proxy.GetAsync(context.RequestAborted).ConfigureAwait(false);

                return proxy.IsSessionValid(context.Request, state, account.ProxyName, cookie.FindFirst(ListStampClaim)?.Value);

            default:
                return false;
        }
    }

    /// <summary>Their own level, or else what the domain or proxy list gives them now. Somebody who is on neither may read.</summary>
    private static async Task<AccessLevel> LevelAsync(HttpContext context, Account account)
    {
        if (account.Access is { } own)
        {
            return own;
        }

        if (account.DomainSid is not null)
        {
            return await context.RequestServices
                .GetRequiredService<DomainSignInService>()
                .ListedAccessAsync(account, context.RequestAborted)
                .ConfigureAwait(false) ?? AccessLevel.Read;
        }

        if (account.ProxyName is not null)
        {
            var state = await context.RequestServices
                .GetRequiredService<ProxySignInService>()
                .GetAsync(context.RequestAborted)
                .ConfigureAwait(false);

            return ProxySignInService.ListedAccess(state.Settings, account.ProxyName) ?? AccessLevel.Read;
        }

        return AccessLevel.Read;
    }

    private static IEnumerable<Claim> Kept(ClaimsPrincipal principal) =>
        principal.Claims.Where(claim => KeptClaims.Contains(claim.Type, StringComparer.Ordinal));

    private static ClaimsPrincipal Principal(Account account, IEnumerable<Claim> claims) => new(new ClaimsIdentity(
        [
            new Claim("user", NameOf(account)),
            new Claim(AccountClaims.AccountClaim, account.Id.ToString(CultureInfo.InvariantCulture)),
            new Claim(StampClaim, account.SessionStamp),
            .. claims,
        ],
        "Cookies",
        "user",
        "identifier"));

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
