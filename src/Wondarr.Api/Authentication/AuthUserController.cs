using Wondarr.Api.Extensions;
using Wondarr.Core.Authentication;
using Wondarr.Core.Configuration;
using Wondarr.Core.Domain;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Wondarr.Api.Authentication;

/// <summary>
/// Somebody's own Wondarr login. A caller without a user, such as one with the API key, means the oldest Admin with a
/// password, who is made when there is none.
/// </summary>
[ApiController]
[RequiresAccess(AccessLevel.Read)]
[Route("api/v1/auth/user")]
public sealed class AuthUserController : ControllerBase
{
    internal const int MaxUsernameLength = AccountService.MaxUsernameLength;
    internal const int MinPasswordLength = 8;

    private readonly IAccountService _accounts;
    private readonly LoginHashLimiter _hashLimiter;

    /// <summary>Initialises a new instance of the <see cref="AuthUserController"/> class.</summary>
    /// <param name="accounts">Keeps the users.</param>
    /// <param name="hashLimiter">Caps how many passwords are hashed at once.</param>
    public AuthUserController(IAccountService accounts, LoginHashLimiter hashLimiter)
    {
        _accounts = accounts;
        _hashLimiter = hashLimiter;
    }

    /// <summary>Reports whether credentials exist, and the username if they do.</summary>
    [HttpGet]
    public async Task<ActionResult<AuthUserResource>> Get(CancellationToken cancellationToken)
    {
        var account = User.AccountId() is { } id
            ? await _accounts.FindAsync(id, cancellationToken).ConfigureAwait(false)
            : await _accounts.FindMainAdminAsync(cancellationToken).ConfigureAwait(false);

        return Ok(new AuthUserResource(account is { HasPassword: true }, account is { HasPassword: true } ? account.Username : null));
    }

    /// <summary>Changes the username and password, or makes the first login. Every other session of the user ends.</summary>
    /// <param name="resource">The new login.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    [HttpPut]
    public async Task<IActionResult> Put([FromBody] UpdateAuthUserResource resource, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(resource.Username) || resource.Username.Length > MaxUsernameLength)
        {
            return ValidationProblem(
                "username",
                $"username must be between 1 and {MaxUsernameLength} characters");
        }

        if (resource.Password is null || resource.Password.Length < MinPasswordLength)
        {
            return ValidationProblem(
                "password",
                $"password must be at least {MinPasswordLength} characters");
        }

        using var lease = _hashLimiter.TryAcquire();

        if (lease is null)
        {
            return new LoginBusyResult();
        }

        // The browser that makes the change usually holds a cookie, also when it sends the key. Read it
        // before the change, while it is still valid, so it can be re-issued with the new stamp.
        var session = await HttpContext.AuthenticateAsync(nameof(AuthenticationMethod.Forms)).ConfigureAwait(false);

        try
        {
            var account = User.AccountId() is { } id
                ? await _accounts.SetOwnLoginAsync(id, resource.Username, resource.Password, cancellationToken).ConfigureAwait(false)
                : await _accounts.SetMainLoginAsync(resource.Username, resource.Password, cancellationToken).ConfigureAwait(false);
            await FormsSession.RenewAsync(HttpContext, session, account).ConfigureAwait(false);

            return NoContent();
        }
        catch (AccountException exception)
        {
            return this.Refused(exception);
        }
    }

    private ActionResult ValidationProblem(string field, string message)
    {
        ModelState.AddModelError(field, message);

        return ValidationProblem(ModelState);
    }
}

/// <summary>The <c>GET /api/v1/auth/user</c> body.</summary>
/// <param name="Configured">Whether a username and password have been set.</param>
/// <param name="Username">The configured username, or <see langword="null"/>.</param>
public sealed record AuthUserResource(bool Configured, string? Username);

/// <summary>The <c>PUT /api/v1/auth/user</c> body.</summary>
/// <param name="Username">The username to store, 1 to 64 characters.</param>
/// <param name="Password">The password to store, at least 8 characters.</param>
public sealed record UpdateAuthUserResource(string? Username, string? Password);
