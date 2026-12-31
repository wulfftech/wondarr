using Microsoft.AspNetCore.Http;

namespace Wondarr.Api.Authentication;

/// <summary>
/// A cookie that remembers one thing about this browser and holds no secret. Without it, signing in by itself starts again.
/// </summary>
internal sealed class BrowserMark
{
    private readonly string _name;
    private readonly TimeSpan _lifetime;

    private BrowserMark(string name, TimeSpan lifetime)
    {
        _name = name;
        _lifetime = lifetime;
    }

    /// <summary>
    /// The person signed out here. For a minute, or until they sign in again, nothing signs them in by itself, or the
    /// login page and the other open tabs would put them straight back in. It does not last until the browser closes:
    /// many browsers never do, and one sign-out would turn automatic sign-in off for good.
    /// </summary>
    public static BrowserMark SignedOut { get; } = new("WondarrSignedOut", TimeSpan.FromMinutes(1));

    /// <summary>Whether this browser has the mark.</summary>
    public bool IsSet(HttpRequest request) => request.Cookies.ContainsKey(_name);

    /// <summary>Makes the mark.</summary>
    public void Set(HttpContext context) => context.Response.Cookies.Append(_name, "1", Options(context, _lifetime));

    /// <summary>Takes it away, when there is one.</summary>
    public void Clear(HttpContext context)
    {
        if (IsSet(context.Request))
        {
            context.Response.Cookies.Delete(_name, Options(context));
        }
    }

    private static CookieOptions Options(HttpContext context, TimeSpan? lifetime = null) => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        MaxAge = lifetime,
        Secure = FormsSession.IsSecureRequest(context.Request),
        Path = context.Request.PathBase.HasValue ? context.Request.PathBase.Value : "/",
    };
}
