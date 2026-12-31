using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Wondarr.Core.Domain;

namespace Wondarr.Api.Authentication.ProxySignIn;

/// <summary>The session the proxy's word starts. It uses the login cookie, marked with who started it.</summary>
internal static class ProxySession
{
    /// <summary>The <c>AuthType</c> claim of such a session.</summary>
    public const string AuthType = "Proxy";

    /// <summary>How long a session lasts. Use does not extend it.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    /// <summary>Starts a session for a person the proxy named.</summary>
    public static Task SignInAsync(HttpContext context, Account account, ProxySignInState state) =>
        FormsSession.SignInAsync(
            context,
            account,
            [new Claim(FormsSession.AuthTypeClaim, AuthType), new Claim(FormsSession.ListStampClaim, state.Settings.Stamp)],
            new AuthenticationProperties
            {
                AllowRefresh = false,
                ExpiresUtc = context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow().Add(Lifetime),
            });
}
