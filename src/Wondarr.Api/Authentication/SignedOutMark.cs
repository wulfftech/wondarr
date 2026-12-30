using Microsoft.AspNetCore.Http;

namespace Wondarr.Api.Authentication;

/// <summary>
/// Remembers, until the browser closes, that the person signed out here. Without it a sign-in that needs no
/// typing would put them straight back in. It holds no secret; losing it costs a click.
/// </summary>
internal static class SignedOutMark
{
    /// <summary>The cookie.</summary>
    public const string CookieName = "WondarrSignedOut";

    /// <summary>Whether the person signed out in this browser.</summary>
    public static bool IsSet(HttpRequest request) => request.Cookies.ContainsKey(CookieName);

    /// <summary>Remembers it.</summary>
    public static void Set(HttpContext context) => context.Response.Cookies.Append(CookieName, "1", Options(context));

    /// <summary>Forgets it, when there is anything to forget.</summary>
    public static void Clear(HttpContext context)
    {
        if (IsSet(context.Request))
        {
            context.Response.Cookies.Delete(CookieName, Options(context));
        }
    }

    private static CookieOptions Options(HttpContext context) => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Secure = FormsSession.IsSecureRequest(context.Request),
        Path = context.Request.PathBase.HasValue ? context.Request.PathBase.Value : "/",
    };
}
