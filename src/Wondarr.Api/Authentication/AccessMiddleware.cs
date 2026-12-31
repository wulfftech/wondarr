using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wondarr.Api.Requests;
using Wondarr.Core.Domain;

namespace Wondarr.Api.Authentication;

/// <summary>
/// Holds every endpoint to the level it names with <see cref="RequiresAccessAttribute"/> (ADR-0017). It runs after
/// authorization, so the caller is known, and it looks at endpoints rather than at controllers, so a route mapped
/// in <c>Program.cs</c> and the event stream are held to it as well. An endpoint that names no level needs Admin.
/// </summary>
public sealed class AccessMiddleware
{
    private readonly RequestDelegate _next;

    /// <summary>Initialises a new instance of the <see cref="AccessMiddleware"/> class.</summary>
    /// <param name="next">The rest of the pipeline.</param>
    public AccessMiddleware(RequestDelegate next) => _next = next;

    /// <summary>
    /// The level an endpoint needs, or <see langword="null"/> when it is open to everyone or, like the request page's
    /// API, has people of its own.
    /// </summary>
    /// <param name="endpoint">The endpoint.</param>
    public static AccessLevel? Needed(Endpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        return endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null || HasPolicy(endpoint, RequesterSession.PolicyName)
            ? null
            : endpoint.Metadata.GetMetadata<RequiresAccessAttribute>()?.Level ?? AccessLevel.Admin;
    }

    /// <summary>The words for a refusal.</summary>
    /// <param name="needed">The level it takes.</param>
    public static string Refusal(AccessLevel needed) => $"This needs the {needed} level.";

    /// <summary>Lets the request on, or answers 403.</summary>
    /// <param name="context">The request.</param>
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.GetEndpoint() is { } endpoint && Needed(endpoint) is { } needed && !(LevelOf(context, endpoint) >= needed))
        {
            await Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: Refusal(needed))
                .ExecuteAsync(context)
                .ConfigureAwait(false);

            return;
        }

        await _next(context).ConfigureAwait(false);
    }

    /// <summary>
    /// The caller's level. The page's own policy lets a caller from the home network in without a login when it is set
    /// to; nobody is behind such a request, and it may do everything, as before there were users.
    /// </summary>
    internal static AccessLevel? LevelOf(HttpContext context, Endpoint endpoint) =>
        context.User.Access() ??
        (context.User.Identity?.IsAuthenticated != true && HasPolicy(endpoint, UiAuthorizationPolicyProvider.PolicyName)
            ? AccessLevel.Admin
            : null);

    private static bool HasPolicy(Endpoint endpoint, string policy) =>
        endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(data => data.Policy == policy);
}

/// <summary>The same answer from inside an action, where the level depends on what is asked for.</summary>
internal static class AccessRefusal
{
    /// <summary>The 403.</summary>
    /// <param name="needed">The level it takes.</param>
    public static ObjectResult For(AccessLevel needed) => new(new ProblemDetails
    {
        Status = StatusCodes.Status403Forbidden,
        Title = AccessMiddleware.Refusal(needed),
    })
    {
        StatusCode = StatusCodes.Status403Forbidden,
    };
}
