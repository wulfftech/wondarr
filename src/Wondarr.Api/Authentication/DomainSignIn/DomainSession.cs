using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Wondarr.ActiveDirectory;
using Wondarr.Core.Configuration;

namespace Wondarr.Api.Authentication.DomainSignIn;

/// <summary>The session a domain account starts. It uses the login cookie, marked with who started it.</summary>
internal static class DomainSession
{
    /// <summary>The <c>AuthType</c> claim of such a session.</summary>
    public const string AuthType = "Domain";

    /// <summary>How long a session lasts. Use does not extend it.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    private const string SidClaim = "sid";
    private const string PasswordClaim = "pwd";

    /// <summary>Starts a session. The account counts by its identifier, so it is never mistaken for Wondarr's own login.</summary>
    public static Task SignInAsync(HttpContext context, DomainUser user, DomainSignInSettings settings, bool remember)
    {
        var identity = new ClaimsIdentity(
            [
                new Claim("user", $"{settings.ShortDomainName}\\{user.Name}"),
                new Claim(SessionRights.AuthTypeClaim, AuthType),
                new Claim(SidClaim, user.Sid),
                new Claim(PasswordClaim, user.PasswordSet.ToString(CultureInfo.InvariantCulture)),
                new Claim(FormsSession.StampClaim, settings.Stamp),
            ],
            "Cookies",
            "user",
            "identifier");

        return context.SignInAsync(
            nameof(AuthenticationMethod.Forms),
            new ClaimsPrincipal(identity),
            new AuthenticationProperties
            {
                IsPersistent = remember,
                AllowRefresh = false,
                ExpiresUtc = context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow().Add(Lifetime),
            });
    }

    /// <summary>Reads back what <see cref="SignInAsync"/> wrote; <see langword="null"/> when a part is missing.</summary>
    public static (string Sid, long PasswordSet, string Stamp)? Read(ClaimsPrincipal principal) =>
        principal.FindFirst(SidClaim)?.Value is { } sid &&
        long.TryParse(principal.FindFirst(PasswordClaim)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var passwordSet) &&
        principal.FindFirst(FormsSession.StampClaim)?.Value is { } stamp
            ? (sid, passwordSet, stamp)
            : null;
}
