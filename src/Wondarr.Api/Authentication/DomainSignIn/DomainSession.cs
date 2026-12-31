using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;

namespace Wondarr.Api.Authentication.DomainSignIn;

/// <summary>The session a domain account starts. It uses the login cookie, marked with who started it.</summary>
internal static class DomainSession
{
    /// <summary>The <c>AuthType</c> claim of such a session.</summary>
    public const string AuthType = "Domain";

    /// <summary>How long a session lasts. Use does not extend it.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    /// <summary>The claim with the domain account.</summary>
    public const string SidClaim = "sid";
    
    /// <summary>The claim that says when the password was set that started it.</summary>
    public const string PasswordClaim = "pwd";

    /// <summary>Starts a session for the person a domain sign-in let in.</summary>
    public static Task SignInAsync(HttpContext context, DomainLoginResult result, bool remember) =>
        FormsSession.SignInAsync(
            context,
            result.Account!,
            [
                new Claim(FormsSession.AuthTypeClaim, AuthType),
                new Claim(SidClaim, result.User!.Sid),
                new Claim(PasswordClaim, result.User.PasswordSet.ToString(CultureInfo.InvariantCulture)),
                new Claim(FormsSession.ListStampClaim, result.Settings!.Stamp),
            ],
            new AuthenticationProperties
            {
                IsPersistent = remember,
                AllowRefresh = false,
                ExpiresUtc = context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow().Add(Lifetime),
            });

    /// <summary>Reads back what <see cref="SignInAsync"/> wrote; <see langword="null"/> when a part is missing.</summary>
    public static (string Sid, long PasswordSet, string Stamp)? Read(ClaimsPrincipal principal) =>
        principal.FindFirst(SidClaim)?.Value is { } sid &&
        long.TryParse(principal.FindFirst(PasswordClaim)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var passwordSet) &&
        principal.FindFirst(FormsSession.ListStampClaim)?.Value is { } stamp
            ? (sid, passwordSet, stamp)
            : null;
}
