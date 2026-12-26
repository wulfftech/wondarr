using System.Globalization;
using System.Security.Claims;
using Wondarr.Api.Authentication;
using Wondarr.Core.Domain;
using Wondarr.Core.Requests;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Wondarr.Api.Requests;

/// <summary>
/// The request page's session: a cookie scheme of its own, sent only to <c>/request</c>, that every request
/// checks against the <c>requester</c> row. It carries the requester's id and stamp, never a Plex token.
/// </summary>
internal static class RequesterSession
{
    /// <summary>The authentication scheme.</summary>
    public const string SchemeName = "Requester";

    /// <summary>The policy of the requester API. It accepts this scheme and nothing else.</summary>
    public const string PolicyName = "Requester";

    /// <summary>The session cookie.</summary>
    public const string CookieName = "WondarrRequest";

    /// <summary>How long a session lasts before plex.tv is asked again.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);

    private const string IdClaim = "requester";
    private const string StampClaim = "stamp";

    /// <summary>Sets the cookie up. An API answers 401 or 403; there is no login page to redirect to.</summary>
    public static void Configure(CookieAuthenticationOptions options)
    {
        options.Cookie.Name = CookieName;
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.CookieManager = new RequestPathCookieManager();
        options.ExpireTimeSpan = Lifetime;
        options.SlidingExpiration = false;
        options.Events.OnValidatePrincipal = ValidateAsync;
        options.Events.OnRedirectToLogin = context => AnswerAsync(context, StatusCodes.Status401Unauthorized);
        options.Events.OnRedirectToAccessDenied = context => AnswerAsync(context, StatusCodes.Status403Forbidden);
    }

    /// <summary>Starts a requester's session.</summary>
    public static Task SignInAsync(HttpContext context, Requester requester)
    {
        var identity = new ClaimsIdentity(
            [
                new Claim(IdClaim, requester.Id.ToString(CultureInfo.InvariantCulture)),
                new Claim(StampClaim, requester.SessionStamp),
            ],
            SchemeName);

        return context.SignInAsync(
            SchemeName,
            new ClaimsPrincipal(identity),
            new AuthenticationProperties { IsPersistent = true });
    }

    /// <summary>The requester behind an authorized request.</summary>
    public static long RequesterId(this ClaimsPrincipal user) =>
        long.Parse(user.FindFirstValue(IdClaim)!, CultureInfo.InvariantCulture);

    private static async Task ValidateAsync(CookieValidatePrincipalContext context)
    {
        var requesters = context.HttpContext.RequestServices.GetRequiredService<IRequesterService>();

        if (long.TryParse(
                context.Principal?.FindFirstValue(IdClaim), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            && await requesters
                .FindSessionAsync(id, context.Principal!.FindFirstValue(StampClaim), context.HttpContext.RequestAborted)
                .ConfigureAwait(false) is not null)
        {
            return;
        }

        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync(SchemeName).ConfigureAwait(false);
    }

    private static Task AnswerAsync(RedirectContext<CookieAuthenticationOptions> context, int status)
    {
        context.Response.StatusCode = status;

        return Task.CompletedTask;
    }

    /// <summary>Limits the cookie to <c>/request</c> under the URL base, so the main app never receives it.</summary>
    private sealed class RequestPathCookieManager : ICookieManager
    {
        private readonly SecureAwareCookieManager _inner = new();

        public string? GetRequestCookie(HttpContext context, string key) => _inner.GetRequestCookie(context, key);

        public void AppendResponseCookie(HttpContext context, string key, string? value, CookieOptions options)
        {
            options.Path = CookiePath(context);
            _inner.AppendResponseCookie(context, key, value, options);
        }

        public void DeleteCookie(HttpContext context, string key, CookieOptions options)
        {
            options.Path = CookiePath(context);
            _inner.DeleteCookie(context, key, options);
        }
    }

    /// <summary>The path both of the page's cookies are sent to.</summary>
    internal static string CookiePath(HttpContext context) => context.Request.PathBase + RequestPageMiddleware.PagePath;
}
