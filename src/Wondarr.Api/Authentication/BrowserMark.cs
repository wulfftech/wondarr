using Microsoft.AspNetCore.Http;

namespace Wondarr.Api.Authentication;

/// <summary>
/// A cookie that remembers one thing about this browser and holds no secret; losing it costs nothing but a sign-in that comes by itself.
/// </summary>
internal sealed class BrowserMark
{
    private readonly string _name;

    private BrowserMark(string name)
    {
        _name = name;
    }

    /// <summary>
    /// The person signed out here. Until the browser closes or they sign in again, nothing signs them in by itself,
    /// or it would put them straight back in.
    /// </summary>
    public static BrowserMark SignedOut { get; } = new("WondarrSignedOut");

    /// <summary>Whether this browser has the mark.</summary>
    public bool IsSet(HttpRequest request) => request.Cookies.ContainsKey(_name);

    /// <summary>Makes the mark.</summary>
    public void Set(HttpContext context) => context.Response.Cookies.Append(_name, "1", Options(context));

    /// <summary>Takes it away, when there is one.</summary>
    public void Clear(HttpContext context)
    {
        if (IsSet(context.Request))
        {
            context.Response.Cookies.Delete(_name, Options(context));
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
