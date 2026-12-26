using Wondarr.Core.Requests;
using Microsoft.AspNetCore.Http;

namespace Wondarr.Api.Requests;

/// <summary>
/// Stands in front of everything under <c>/request</c>: while the page is off it does not exist, and a write
/// that did not come from the page itself is refused.
/// </summary>
public sealed class RequestPageMiddleware
{
    /// <summary>The one prefix the page, its assets and its API live under.</summary>
    public const string PagePath = "/request";

    /// <summary>The page's API.</summary>
    public const string ApiPath = "/request/api";

    private readonly RequestDelegate _next;

    /// <summary>Initialises a new instance of the <see cref="RequestPageMiddleware"/> class.</summary>
    /// <param name="next">The rest of the pipeline.</param>
    public RequestPageMiddleware(RequestDelegate next) => _next = next;

    /// <summary>Checks a request under the prefix; every other request passes untouched.</summary>
    /// <param name="context">The request.</param>
    /// <param name="settings">Says whether the page is on.</param>
    public async Task InvokeAsync(HttpContext context, IRequestSettingsService settings)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(settings);

        if (!context.Request.Path.StartsWithSegments(PagePath))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        if (!(await settings.GetAsync(context.RequestAborted).ConfigureAwait(false)).Enabled)
        {
            await Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not Found")
                .ExecuteAsync(context)
                .ConfigureAwait(false);
            return;
        }

        if (context.Request.Path.StartsWithSegments(ApiPath))
        {
            if (!IsRead(context.Request.Method) && !IsSameOrigin(context.Request))
            {
                await Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Forbidden")
                    .ExecuteAsync(context)
                    .ConfigureAwait(false);
                return;
            }

            context.Response.Headers.CacheControl = "no-store";
        }

        await _next(context).ConfigureAwait(false);
    }

    private static bool IsRead(string method) => HttpMethods.IsGet(method) || HttpMethods.IsHead(method);

    /// <summary>
    /// Whether the browser says the request came from this site. <c>Sec-Fetch-Site</c> settles it where it is
    /// sent (HTTPS and localhost); over plain HTTP the <c>Origin</c> has to name the host that was asked.
    /// </summary>
    private static bool IsSameOrigin(HttpRequest request)
    {
        var site = request.Headers["Sec-Fetch-Site"].ToString();

        return site.Length > 0
            ? site == "same-origin"
            : Uri.TryCreate(request.Headers.Origin.ToString(), UriKind.Absolute, out var origin)
                && string.Equals(
                    origin.Authority,
                    request.Host.Value,
                    StringComparison.OrdinalIgnoreCase);
    }
}
