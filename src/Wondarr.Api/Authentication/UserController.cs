using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wondarr.ActiveDirectory;
using Wondarr.Api.Authentication.DomainSignIn;
using Wondarr.Api.Authentication.ProxySignIn;
using Wondarr.Core.Authentication;
using Wondarr.Core.Configuration;
using Wondarr.Core.Domain;

namespace Wondarr.Api.Authentication;

/// <summary>Settings → Users (ADR-0017).</summary>
[ApiController]
[RequiresAccess(AccessLevel.Admin)]
[Route("api/v1/user")]
[Produces("application/json")]
public sealed partial class UserController : ControllerBase
{
    private readonly IAccountService _accounts;
    private readonly DomainSignInService _domain;
    private readonly ProxySignInService _proxy;
    private readonly PasswordLinks _links;
    private readonly IOptionsMonitor<ServerOptions> _serverOptions;
    private readonly ILogger<UserController> _logger;

    /// <summary>Initialises a new instance of the <see cref="UserController"/> class.</summary>
    /// <param name="accounts">Keeps the users.</param>
    /// <param name="domain">Links users to domain accounts.</param>
    /// <param name="proxy">Keeps the list of proxy users.</param>
    /// <param name="links">Makes the links to choose a password with.</param>
    /// <param name="serverOptions">Says whether everyone has to sign in.</param>
    /// <param name="logger">Gets the detail behind a refusal.</param>
    public UserController(
        IAccountService accounts,
        DomainSignInService domain,
        ProxySignInService proxy,
        PasswordLinks links,
        IOptionsMonitor<ServerOptions> serverOptions,
        ILogger<UserController> logger)
    {
        _accounts = accounts;
        _domain = domain;
        _proxy = proxy;
        _links = links;
        _serverOptions = serverOptions;
        _logger = logger;
    }

    /// <summary>Lists the users.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<UserResource>>> GetUsers(CancellationToken cancellationToken)
    {
        var all = await _accounts.ListAsync(cancellationToken).ConfigureAwait(false);

        return Ok(all.Select(account => UserResource.From(account, all)).ToList());
    }

    /// <summary>Adds a user. Without a password the answer has a link with which they choose one.</summary>
    /// <param name="resource">The user.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    [HttpPost]
    [Consumes("application/json")]
    [ProducesResponseType<UserCreatedResource>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<UserCreatedResource>> AddUser([FromBody] CreateUserResource resource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);

        CheckUsername(resource.Username);
        CheckAccess(resource.Access, required: true);

        if (resource.Password is { Length: < AuthUserController.MinPasswordLength })
        {
            ModelState.AddModelError("password", $"password must be at least {AuthUserController.MinPasswordLength} characters");
        }

        if (!ModelState.IsValid)
        {
            return ValidationProblem(ModelState);
        }

        // With callers who skip the login, a level would hold nobody back.
        if (!ProxySignInService.IsAvailable(_serverOptions.CurrentValue))
        {
            return this.Refused(new AccountException(null, "Require the login everywhere first."));
        }

        try
        {
            var account = await _accounts
                .CreateAsync(resource.Username!, resource.Access!.Value, resource.Password, cancellationToken)
                .ConfigureAwait(false);

            return Ok(new UserCreatedResource(
                await ResourceAsync(account, cancellationToken).ConfigureAwait(false),
                account.HasPassword ? null : LinkFor(account)));
        }
        catch (AccountException exception)
        {
            return this.Refused(exception);
        }
    }

    /// <summary>Changes a user; what is left out stays as it is. A new level counts from their next request.</summary>
    /// <param name="id">The user.</param>
    /// <param name="resource">What to change.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    [HttpPut("{id:long}")]
    [Consumes("application/json")]
    [ProducesResponseType<UserResource>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public Task<ActionResult<UserResource>> UpdateUser(long id, [FromBody] UpdateUserResource resource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);

        if (resource.Username is not null)
        {
            CheckUsername(resource.Username);
        }

        CheckAccess(resource.Access, required: false);

        if (resource is { InheritAccess: true, Access: not null })
        {
            ModelState.AddModelError("inheritAccess", "Send either access or inheritAccess.");
        }

        return ModelState.IsValid
            ? ChangeAsync(() => _accounts.UpdateAsync(
                id,
                new AccountChange(resource.Username, resource.Access, resource.InheritAccess == true, resource.Enabled),
                cancellationToken))
            : Task.FromResult<ActionResult<UserResource>>(ValidationProblem(ModelState));
    }

    /// <summary>
    /// Removes a user and their requests; the songs stay. A domain or proxy user comes off the allowed list as well,
    /// where they are on it by themselves.
    /// </summary>
    /// <param name="id">The user.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    [HttpDelete("{id:long}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteUser(long id, CancellationToken cancellationToken)
    {
        if (await _accounts.FindAsync(id, cancellationToken).ConfigureAwait(false) is not { } account)
        {
            return NotFound();
        }

        try
        {
            var deleted = account switch
            {
                { DomainSid: not null } => await _domain.DeleteUserAsync(account, cancellationToken).ConfigureAwait(false),
                { ProxyName: not null } => await _proxy.DeleteUserAsync(account, cancellationToken).ConfigureAwait(false),
                _ => await _accounts.DeleteAsync(id, null, cancellationToken).ConfigureAwait(false),
            };

            return deleted ? NoContent() : NotFound();
        }
        catch (AccountException exception)
        {
            return this.Refused(exception);
        }
    }

    /// <summary>
    /// Makes a link with which a user chooses a password, once, within seven days. The password they have works until
    /// then. A user without a username gets one from their domain or proxy name.
    /// </summary>
    /// <param name="id">The user.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    [HttpPost("{id:long}/password-link")]
    [ProducesResponseType<PasswordLinkResource>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PasswordLinkResource>> MakePasswordLink(long id, CancellationToken cancellationToken) =>
        await _accounts.EnsureUsernameAsync(id, cancellationToken).ConfigureAwait(false) is { } account
            ? Ok(LinkFor(account))
            : NotFound();

    /// <summary>Links a user to a domain account, so either sign-in is the same person.</summary>
    /// <param name="id">The user.</param>
    /// <param name="resource">The domain account, and what happens to the Wondarr password.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    [HttpPost("{id:long}/domain")]
    [Consumes("application/json")]
    [ProducesResponseType<UserResource>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<UserResource>> MergeUser(long id, [FromBody] MergeUserResource resource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);

        try
        {
            return await ChangeAsync(() => _domain.MergeAsync(id, resource.Sid, resource.KeepPassword, cancellationToken)).ConfigureAwait(false);
        }
        catch (DomainException exception)
        {
            LogMergeFailed(_logger, exception);

            return this.Refused(new AccountException("sid", DomainSignInController.Describe(exception, ownAccount: true).Message));
        }
    }

    /// <summary>Takes the domain account off a user again. Their Wondarr password and level stay.</summary>
    /// <param name="id">The user.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    [HttpDelete("{id:long}/domain")]
    [ProducesResponseType<UserResource>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<UserResource>> SeparateUser(long id, CancellationToken cancellationToken) =>
        await _accounts.FindAsync(id, cancellationToken).ConfigureAwait(false) is { } account
            ? await ChangeAsync(() => _domain.SeparateAsync(account, cancellationToken)).ConfigureAwait(false)
            : NotFound();

    [LoggerMessage(Level = LogLevel.Warning, Message = "A user could not be linked to a domain account")]
    private static partial void LogMergeFailed(ILogger logger, Exception exception);

    private void CheckUsername(string? username)
    {
        if (string.IsNullOrWhiteSpace(username) || username.Length > AccountService.MaxUsernameLength)
        {
            ModelState.AddModelError("username", $"username must be between 1 and {AccountService.MaxUsernameLength} characters");
        }
    }

    private void CheckAccess(AccessLevel? access, bool required)
    {
        if (access is null ? required : !Enum.IsDefined(access.Value))
        {
            ModelState.AddModelError("access", "access must be read, manage or admin");
        }
    }

    private PasswordLinkResource LinkFor(Account account)
    {
        // The body holds a way in.
        Response.Headers.CacheControl = "no-store";

        return _links.Create(account);
    }

    private async Task<UserResource> ResourceAsync(Account account, CancellationToken cancellationToken) =>
        UserResource.From(account, await _accounts.ListAsync(cancellationToken).ConfigureAwait(false));

    private async Task<ActionResult<UserResource>> ChangeAsync(Func<Task<Account?>> change)
    {
        try
        {
            return await change().ConfigureAwait(false) is { } account
                ? Ok(await ResourceAsync(account, CancellationToken.None).ConfigureAwait(false))
                : NotFound();
        }
        catch (AccountException exception)
        {
            return this.Refused(exception);
        }
    }
}

/// <summary>Turns a refused change to a user into an answer.</summary>
internal static class AccountRefusals
{
    /// <summary>400 with the field at fault, or 409 when a rule stands in the way.</summary>
    public static ActionResult Refused(this ControllerBase controller, AccountException exception)
    {
        if (exception.Field is not { } field)
        {
            return controller.Problem(statusCode: StatusCodes.Status409Conflict, title: exception.Message);
        }

        controller.ModelState.AddModelError(field, exception.Message);

        return controller.ValidationProblem(controller.ModelState);
    }
}

/// <summary>A user.</summary>
/// <param name="Id">The user.</param>
/// <param name="Name">What to call them: the domain account, else the username, else the name the proxy sends.</param>
/// <param name="Username">What they sign in with beside a Wondarr password.</param>
/// <param name="DomainName">Their domain account, as <c>DOMAIN\name</c>.</param>
/// <param name="ProxyName">The name the proxy sends for them.</param>
/// <param name="Access">What they may do.</param>
/// <param name="OwnAccess">The level set on the user, or <see langword="null"/> when the domain or proxy list decides.</param>
/// <param name="Enabled">Whether they may sign in.</param>
/// <param name="HasPassword">Whether they can sign in with a Wondarr password.</param>
/// <param name="LastSignInAt">When they last signed in.</param>
/// <param name="IsLastAdmin">Whether they are the only Admin with a Wondarr password, who has to stay one.</param>
public sealed record UserResource(
    long Id,
    string Name,
    string? Username,
    string? DomainName,
    string? ProxyName,
    AccessLevel Access,
    AccessLevel? OwnAccess,
    bool Enabled,
    bool HasPassword,
    DateTime? LastSignInAt,
    bool IsLastAdmin)
{
    /// <summary>Makes the resource.</summary>
    internal static UserResource From(Account account, IReadOnlyList<Account> all) => new(
        account.Id,
        FormsSession.NameOf(account),
        account.Username,
        account.DomainName,
        account.ProxyName,
        account.EffectiveAccess,
        account.Access,
        account.Enabled,
        account.HasPassword,
        account.LastSignInAt,
        AccountService.IsMainAdmin(account) && !all.Any(other => other.Id != account.Id && AccountService.IsMainAdmin(other)));
}

/// <summary>A new user.</summary>
/// <param name="Username">The name they sign in with, 1 to 64 characters.</param>
/// <param name="Access">What they may do.</param>
/// <param name="Password">Their password, at least 8 characters, or nothing to get a link.</param>
public sealed record CreateUserResource(string? Username, AccessLevel? Access, string? Password = null)
{
    /// <summary>Without the password.</summary>
    public override string ToString() => $"{nameof(CreateUserResource)} {Username}";
}

/// <summary>The new user, and the link when they still have to choose a password.</summary>
/// <param name="User">The user.</param>
/// <param name="PasswordLink">The link, or <see langword="null"/>.</param>
public sealed record UserCreatedResource(UserResource User, PasswordLinkResource? PasswordLink);

/// <summary>A change to a user; what is left out stays as it is.</summary>
/// <param name="Username">The name they sign in with.</param>
/// <param name="Access">The level to set on the user.</param>
/// <param name="InheritAccess">Whether to let the domain or proxy list decide instead.</param>
/// <param name="Enabled">Whether they may sign in.</param>
public sealed record UpdateUserResource(string? Username = null, AccessLevel? Access = null, bool? InheritAccess = null, bool? Enabled = null);

/// <summary>The domain account to link a user to.</summary>
/// <param name="Sid">Its identifier.</param>
/// <param name="KeepPassword">Whether the Wondarr password keeps working.</param>
public sealed record MergeUserResource(string? Sid, bool KeepPassword = true);
