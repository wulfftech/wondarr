using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Wondarr.ActiveDirectory;
using Wondarr.Core.Authentication;
using Wondarr.Core.Domain;

namespace Wondarr.Api.Authentication.DomainSignIn;

/// <summary>Settings → General → Domain.</summary>
[ApiController]
[RequiresAccess(AccessLevel.Admin)]
[Route("api/v1/config/domain-sign-in")]
[Produces("application/json")]
public sealed partial class DomainSignInController : ControllerBase
{
    private readonly DomainSignInService _domain;
    private readonly PasswordLinks _links;
    private readonly ILogger<DomainSignInController> _logger;

    /// <summary>Initialises a new instance of the <see cref="DomainSignInController"/> class.</summary>
    /// <param name="domain">Connects to the domain and keeps the settings.</param>
    /// <param name="links">Makes the links for people who need a Wondarr password now.</param>
    /// <param name="logger">Gets the detail behind a refusal.</param>
    public DomainSignInController(DomainSignInService domain, PasswordLinks links, ILogger<DomainSignInController> logger)
    {
        _domain = domain;
        _links = links;
        _logger = logger;
    }

    /// <summary>Reads the settings.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    [HttpGet]
    public async Task<ActionResult<DomainSignInResource>> GetDomainSignIn(CancellationToken cancellationToken) =>
        Ok(Resource(await _domain.GetAsync(cancellationToken).ConfigureAwait(false)));

    /// <summary>Joins the domain with an admin's login, which is used for this and not kept.</summary>
    /// <param name="resource">The domain, the admin and the web addresses.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    [HttpPost("join")]
    [Consumes("application/json")]
    public Task<ActionResult<DomainSignInResource>> JoinDomain([FromBody] JoinDomainResource resource, CancellationToken cancellationToken) =>
        ChangeAsync(() => _domain.JoinAsync(
            resource.Domain,
            resource.Controller,
            resource.AdminUsername,
            resource.AdminPassword,
            resource.Hosts,
            cancellationToken));

    /// <summary>Makes a command an admin can run instead of typing a login here.</summary>
    /// <param name="resource">The domain and the web addresses.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    [HttpPost("command")]
    [Consumes("application/json")]
    public async Task<ActionResult<DomainCommandResource>> MakeDomainCommand([FromBody] MakeDomainCommandResource resource, CancellationToken cancellationToken)
    {
        if (RefuseHttp() is { } refusal)
        {
            return refusal;
        }

        try
        {
            // The body holds a password that works until Wondarr connects.
            Response.Headers.CacheControl = "no-store";

            return Ok(new DomainCommandResource(await _domain
                .MakeCommandAsync(resource.Domain, resource.Controller, resource.Hosts, cancellationToken)
                .ConfigureAwait(false)));
        }
        catch (DomainSignInException exception)
        {
            return Refused(exception.Field, exception.Message);
        }
    }

    /// <summary>Connects with the account the command made.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    [HttpPost("connect")]
    public Task<ActionResult<DomainSignInResource>> ConnectDomain(CancellationToken cancellationToken) =>
        ChangeAsync(() => _domain.ConnectWithCommandAsync(cancellationToken), ownAccount: true);

    /// <summary>Saves who may come in and the Windows sign-in switch.</summary>
    /// <param name="resource">The new values.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    [HttpPut]
    [Consumes("application/json")]
    public Task<ActionResult<DomainSignInResource>> UpdateDomainSignIn([FromBody] UpdateDomainSignInResource resource, CancellationToken cancellationToken) =>
        ChangeAsync(
            () => _domain.UpdateAsync(
                [.. (resource.Allowed ?? []).Select(entry => (entry.Sid, entry.Access ?? AccessLevel.Read))],
                resource.WindowsSignIn,
                cancellationToken),
            ownAccount: true,
            needsHttps: false);

    /// <summary>Lists the groups and users of the domain that can be allowed in.</summary>
    /// <param name="term">Part of a name, or nothing for all of them.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    [HttpGet("directory")]
    public async Task<ActionResult<IReadOnlyList<DomainMatch>>> BrowseDomain([FromQuery] string? term, CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _domain.BrowseAsync(term, cancellationToken).ConfigureAwait(false));
        }
        catch (DomainSignInException exception)
        {
            return Refused(exception.Field, exception.Message);
        }
        catch (DomainException exception)
        {
            LogBrowseFailed(_logger, exception);
            var (field, message) = Describe(exception, ownAccount: true);

            return Refused(field, message);
        }
    }

    /// <summary>Replaces the web addresses, with an admin's login.</summary>
    /// <param name="resource">The admin and the addresses.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    [HttpPost("hosts")]
    [Consumes("application/json")]
    public Task<ActionResult<DomainSignInResource>> SetDomainHosts([FromBody] SetDomainHostsResource resource, CancellationToken cancellationToken) =>
        ChangeAsync(() => _domain.SetHostsAsync(resource.AdminUsername, resource.AdminPassword, resource.Hosts, cancellationToken));

    /// <summary>Tests the connection.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    [HttpPost("test")]
    public async Task<ActionResult<IReadOnlyList<DomainCheckItem>>> TestDomain(CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _domain.TestAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (DomainSignInException exception)
        {
            return Refused(exception.Field, exception.Message);
        }
    }

    /// <summary>
    /// Leaves the domain. With an admin's login the account is deleted there; without one it stays behind. Its users
    /// become Wondarr users, or are removed; whoever has no Wondarr password gets a link to choose one.
    /// </summary>
    /// <param name="resource">The admin, or nothing, and what happens to whom.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    [HttpPost("leave")]
    [Consumes("application/json")]
    [ProducesResponseType<DomainLeftResource>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<DomainLeftResource>> LeaveDomain([FromBody] LeaveDomainResource resource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);

        if (!string.IsNullOrEmpty(resource.AdminPassword) && RefuseHttp() is { } refusal)
        {
            return refusal;
        }

        var users = resource.Users ?? [];

        if (users.Any(user => !Enum.IsDefined(user.Action)) || users.DistinctBy(user => user.Id).Count() != users.Count)
        {
            return Refused("users", "Name each user once, with convert or remove.");
        }

        try
        {
            var converted = await _domain
                .LeaveAsync(
                    resource.AdminUsername,
                    resource.AdminPassword,
                    [.. users.Where(user => user.Action == DomainUserAction.Remove).Select(user => user.Id)],
                    cancellationToken)
                .ConfigureAwait(false);

            // The links are ways in.
            Response.Headers.CacheControl = "no-store";

            return Ok(new DomainLeftResource(
                Resource(await _domain.GetAsync(CancellationToken.None).ConfigureAwait(false)),
                [.. converted.Where(account => !account.HasPassword).Select(LinkFor)]));
        }
        catch (AccountException exception)
        {
            return this.Refused(exception);
        }
        catch (DomainSignInException exception)
        {
            return Refused(exception.Field, exception.Message);
        }
        catch (DomainException exception)
        {
            LogFailed(_logger, exception);
            var (field, message) = Describe(exception, ownAccount: false);

            return Refused(field, message);
        }
    }

    /// <summary>The field and the words for a failure of the domain. An admin's login and Wondarr's own account fail differently.</summary>
    internal static (string Field, string Message) Describe(DomainException exception, bool ownAccount) => exception.Failure switch
    {
        DomainFailure.DomainNotFound => ("domain", "DNS knows no domain controller for this domain."),
        DomainFailure.Unreachable => ("controller", "The domain controller does not answer."),
        DomainFailure.ClockSkew => ("domain", "The clocks of Wondarr and the domain controller are more than five minutes apart."),
        DomainFailure.WrongPassword when ownAccount => ("command", "The domain does not know the account. Run the command first."),
        DomainFailure.WrongPassword => ("adminPassword", "The username or the password is wrong."),
        DomainFailure.AccountUnavailable => ("adminUsername", "This account is disabled, expired or locked."),
        DomainFailure.PasswordExpired => ("adminPassword", "This password has to be changed first."),
        DomainFailure.NotAllowed when ownAccount => ("domain", "The domain does not accept Wondarr's account. Leave the domain and join it again."),
        DomainFailure.NotAllowed => ("adminUsername", "This account may not manage computer accounts in the domain."),
        DomainFailure.NameTaken => ("domain", $"The domain has too many accounts named {DomainSignInService.ComputerName}. Delete the ones that are not used."),
        DomainFailure.AddressTaken => ("hosts", exception.Message),
        DomainFailure.WeakEncryption => ("domain", "Wondarr's account does not use AES. Delete it in the domain and connect again."),
        _ => ("domain", "The domain refused. The log has the details."),
    };

    private static DomainSignInResource ToResource(DomainSignInState state, bool isSecure, string? host) => new(
        state.Account is not null,
        isSecure,
        host,
        state.Account is null ? null : state.Settings.Domain,
        state.Settings.Controller,
        state.Settings.AccountName,
        state.Settings.Hosts,
        state.Settings.Allowed,
        state.Settings.WindowsSignIn);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The domain settings could not be changed")]
    private static partial void LogFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The groups and users of the domain could not be read")]
    private static partial void LogBrowseFailed(ILogger logger, Exception exception);

    private UserLinkResource LinkFor(Account account)
    {
        var link = _links.Create(account);

        return new UserLinkResource(account.Id, account.DisplayName, link.Url, link.ExpiresAt);
    }

    private DomainSignInResource Resource(DomainSignInState state) => ToResource(
        state,
        FormsSession.IsSecureRequest(Request),
        DomainNames.IsDnsName(Request.Host.Host) ? Request.Host.Host.ToLowerInvariant() : null);

    private async Task<ActionResult<DomainSignInResource>> ChangeAsync(
        Func<Task<DomainSignInState>> change,
        bool ownAccount = false,
        bool needsHttps = true)
    {
        if (needsHttps && RefuseHttp() is { } refusal)
        {
            return refusal;
        }

        try
        {
            return Ok(Resource(await change().ConfigureAwait(false)));
        }
        catch (DomainSignInException exception)
        {
            return Refused(exception.Field, exception.Message);
        }
        catch (DomainException exception)
        {
            LogFailed(_logger, exception);
            var (field, message) = Describe(exception, ownAccount);

            return Refused(field, message);
        }
    }

    /// <summary>An admin's password does not go over plain http.</summary>
    private ActionResult? RefuseHttp() => FormsSession.IsSecureRequest(Request)
        ? null
        : Refused("domain", "Open Wondarr by its https address to connect a domain.");

    private ActionResult Refused(string field, string message)
    {
        ModelState.AddModelError(field, message);

        return ValidationProblem(ModelState);
    }
}

/// <summary>The domain settings.</summary>
/// <param name="Connected">Whether Wondarr is in a domain.</param>
/// <param name="Secure">Whether this page was opened over https, which connecting needs.</param>
/// <param name="CurrentHost">The name this page was opened by, when it is a full one.</param>
/// <param name="Domain">The domain.</param>
/// <param name="Controller">The one controller to use, if one was named.</param>
/// <param name="AccountName">Wondarr's account.</param>
/// <param name="Hosts">The web addresses of Windows sign-in.</param>
/// <param name="Allowed">Who may come in.</param>
/// <param name="WindowsSignIn">Whether browsers on domain PCs may sign in by themselves.</param>
public sealed record DomainSignInResource(
    bool Connected,
    bool Secure,
    string? CurrentHost,
    string? Domain,
    string? Controller,
    string AccountName,
    IReadOnlyList<string> Hosts,
    IReadOnlyList<AllowedPrincipal> Allowed,
    bool WindowsSignIn);

/// <summary>What joining needs.</summary>
/// <param name="Domain">The domain.</param>
/// <param name="Controller">One controller, or nothing to find them.</param>
/// <param name="AdminUsername">Who may add a computer.</param>
/// <param name="AdminPassword">Their password.</param>
/// <param name="Hosts">The web addresses.</param>
public sealed record JoinDomainResource(string? Domain, string? Controller, string? AdminUsername, string? AdminPassword, IReadOnlyList<string>? Hosts)
{
    /// <summary>Without the password.</summary>
    public override string ToString() => $"{nameof(JoinDomainResource)} {Domain}";
}

/// <summary>What the command needs.</summary>
/// <param name="Domain">The domain.</param>
/// <param name="Controller">One controller, or nothing to find them.</param>
/// <param name="Hosts">The web addresses.</param>
public sealed record MakeDomainCommandResource(string? Domain, string? Controller, IReadOnlyList<string>? Hosts);

/// <summary>The command.</summary>
/// <param name="Command">What a domain admin runs in PowerShell.</param>
public sealed record DomainCommandResource(string Command);

/// <summary>Who may come in.</summary>
/// <param name="Allowed">Users and security groups, with their levels.</param>
/// <param name="WindowsSignIn">The Windows sign-in switch.</param>
public sealed record UpdateDomainSignInResource(IReadOnlyList<AllowPrincipalResource>? Allowed, bool WindowsSignIn);

/// <summary>A user or security group to allow.</summary>
/// <param name="Sid">Its identifier; its name works too.</param>
/// <param name="Access">What they may do; nothing means <c>read</c>.</param>
public sealed record AllowPrincipalResource(string? Sid, AccessLevel? Access = null);

/// <summary>New web addresses.</summary>
/// <param name="AdminUsername">Who may change them.</param>
/// <param name="AdminPassword">Their password.</param>
/// <param name="Hosts">All of them.</param>
public sealed record SetDomainHostsResource(string? AdminUsername, string? AdminPassword, IReadOnlyList<string>? Hosts)
{
    /// <summary>Without the password.</summary>
    public override string ToString() => nameof(SetDomainHostsResource);
}

/// <summary>Who deletes the account, or nobody.</summary>
/// <param name="AdminUsername">Who may delete it.</param>
/// <param name="AdminPassword">Their password.</param>
/// <param name="Users">What happens to the domain's users; one that is not named is converted.</param>
public sealed record LeaveDomainResource(string? AdminUsername = null, string? AdminPassword = null, IReadOnlyList<LeavingUserResource>? Users = null)
{
    /// <summary>Without the password.</summary>
    public override string ToString() => nameof(LeaveDomainResource);
}

/// <summary>What happens to one user of the domain.</summary>
/// <param name="Id">The user.</param>
/// <param name="Action">What to do.</param>
public sealed record LeavingUserResource(long Id, DomainUserAction Action);

/// <summary>What happens to a domain user when the domain goes.</summary>
public enum DomainUserAction
{
    /// <summary>They become a Wondarr user, with the same level and requests.</summary>
    Convert,

    /// <summary>They are deleted, with their requests.</summary>
    Remove,
}

/// <summary>How leaving ended.</summary>
/// <param name="State">The settings afterwards.</param>
/// <param name="Links">The links of the converted users who have no Wondarr password. They are shown once.</param>
public sealed record DomainLeftResource(DomainSignInResource State, IReadOnlyList<UserLinkResource> Links);

/// <summary>A user's link to choose a password with.</summary>
/// <param name="Id">The user.</param>
/// <param name="Name">The name they sign in with from now on.</param>
/// <param name="Url">The path, with the URL base.</param>
/// <param name="ExpiresAt">When it ends.</param>
public sealed record UserLinkResource(long Id, string Name, string Url, DateTimeOffset ExpiresAt);
