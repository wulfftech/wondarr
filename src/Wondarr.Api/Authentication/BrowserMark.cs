using Microsoft.AspNetCore.Http;

namespace Wondarr.Api.Authentication;

/// <summary>
/// A cookie that remembers one thing about this browser and holds no secret; losing it costs a click.
/// </summary>
internal sealed class BrowserMark
{
    private readonly string _name;
    private readonly TimeSpan? _lifetime;

    private BrowserMark(string name, TimeSpan? lifetime)
    {
        _name = name;
        _lifetime = lifetime;
    }

    /// <summary>
    /// The person signed out here. Until the browser closes, a sign-in that needs no typing waits for a click, or
    /// it would put them straight back in.
    /// </summary>
    public static BrowserMark SignedOut { get; } = new("WondarrSignedOut", null);

    /// <summary>
    /// Windows sign-in has worked in this browser, so it is tried without asking. Not before that: on a PC outside
    /// the domain the browser would put up a password box of its own.
    /// </summary>
    public static BrowserMark WindowsWorked { get; } = new("WondarrWindows", TimeSpan.FromDays(365));

    /// <summary>Whether this browser has the mark.</summary>
    public bool IsSet(HttpRequest request) => request.Cookies.ContainsKey(_name);

    /// <summary>Makes the mark.</summary>
    public void Set(HttpContext context)
    {
        var options = Options(context);
        options.MaxAge = _lifetime;
        context.Response.Cookies.Append(_name, "1", options);
    }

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
