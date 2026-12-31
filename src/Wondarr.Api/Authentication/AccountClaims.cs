using System.Globalization;
using System.Security.Claims;
using Wondarr.Core.Domain;

namespace Wondarr.Api.Authentication;

/// <summary>Who is behind a request and what they may do (ADR-0017).</summary>
public static class AccountClaims
{
    /// <summary>The claim with the account's id. A caller without an account, such as one with the API key, has none.</summary>
    public const string AccountClaim = "account";

    /// <summary>The claim with the <see cref="AccessLevel"/> name, set anew for every request and never read from the cookie.</summary>
    public const string AccessClaim = "access";

    /// <summary>The account behind the request, or <see langword="null"/> when there is none.</summary>
    /// <param name="user">The caller.</param>
    public static long? AccountId(this ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);

        return long.TryParse(user.FindFirst(AccountClaim)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    /// <summary>The caller's level, or <see langword="null"/> when nothing says so, which allows nothing.</summary>
    /// <param name="user">The caller.</param>
    public static AccessLevel? Access(this ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);

        return Enum.TryParse<AccessLevel>(user.FindFirst(AccessClaim)?.Value, out var level) && Enum.IsDefined(level) ? level : null;
    }

    /// <summary>Whether the caller's level is at least <paramref name="level"/>.</summary>
    /// <param name="user">The caller.</param>
    /// <param name="level">The lowest level that will do.</param>
    public static bool May(this ClaimsPrincipal user, AccessLevel level) => user.Access() >= level;

    /// <summary>The claim for a caller at <paramref name="level"/>.</summary>
    /// <param name="level">The level.</param>
    internal static Claim At(AccessLevel level) => new(AccessClaim, level.ToString());
}

/// <summary>
/// The level an action needs. On a controller it is the default for its actions; an action's own wins. The
/// middleware that enforces it (<see cref="AccessMiddleware"/>) treats an endpoint without one as <see cref="AccessLevel.Admin"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequiresAccessAttribute : Attribute
{
    /// <summary>Initialises a new instance of the <see cref="RequiresAccessAttribute"/> class.</summary>
    /// <param name="level">The lowest level that may call it.</param>
    public RequiresAccessAttribute(AccessLevel level) => Level = level;

    /// <summary>The lowest level that may call it.</summary>
    public AccessLevel Level { get; }
}
