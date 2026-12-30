using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Wondarr.Api.Authentication.DomainSignIn;
using Wondarr.Api.Authentication.ProxySignIn;

namespace Wondarr.Api.Authentication;

/// <summary>
/// Which sessions may decide who gets in. Someone who comes in through the proxy or the domain has the whole app except what
/// would still let them in after they are taken off the list: the API key, the backups that hold it, Wondarr's
/// own login and the sign-in settings. Those need Wondarr's own login or the API key.
/// </summary>
internal static class SessionRights
{
    /// <summary>The claim that says how a session was started.</summary>
    public const string AuthTypeClaim = "AuthType";

    /// <summary>Whether <paramref name="user"/> may see the API key and change who gets in.</summary>
    public static bool ManagesAccess(ClaimsPrincipal user) =>
        !user.HasClaim(AuthTypeClaim, ProxySession.AuthType) && !user.HasClaim(AuthTypeClaim, DomainSession.AuthType);
}

/// <summary>Answers 403 to a session that may not decide who gets in (<see cref="SessionRights"/>).</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class ManagesAccessAttribute : Attribute, IAuthorizationFilter
{
    /// <inheritdoc />
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!SessionRights.ManagesAccess(context.HttpContext.User))
        {
            context.Result = Refusal();
        }
    }

    /// <summary>The answer.</summary>
    internal static ObjectResult Refusal() => new(new ProblemDetails
    {
        Status = StatusCodes.Status403Forbidden,
        Title = "Sign in with Wondarr's own login to do this.",
    })
    {
        StatusCode = StatusCodes.Status403Forbidden,
    };
}
