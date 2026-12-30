using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Wondarr.ActiveDirectory;

namespace Wondarr.Api.Authentication.DomainSignIn;

/// <summary>Settings → General → Domain.</summary>
[ApiController]
[ManagesAccess]
[Route("api/v1/config/domain-sign-in")]
[Produces("application/json")]
public sealed partial class DomainSignInController : ControllerBase
{
    private readonly DomainSignInService _domain;
    private readonly ILogger<DomainSignInController> _logger;

    /// <summary>Initialises a new instance of the <see cref="DomainSignInController"/> class.</summary>
    /// <param name="domain">Connects to the domain and keeps the settings.</param>
    /// <param name="logger">Gets the detail behind a refusal.</param>
    public DomainSignInController(DomainSignInService domain, ILogger<DomainSignInController> logger)
    {
        _domain = domain;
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
            () => _domain.UpdateAsync(resource.Allowed, resource.WindowsSignIn, cancellationToken),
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

    /// <summary>Leaves the domain. With an admin's login the account is deleted there; without one it stays behind.</summary>
    /// <param name="resource">The admin, or nothing.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    [HttpPost("leave")]
    [Consumes("application/json")]
    public Task<ActionResult<DomainSignInResource>> LeaveDomain([FromBody] LeaveDomainResource resource, CancellationToken cancellationToken) =>
        ChangeAsync(
            async () =>
            {
                await _domain.LeaveAsync(resource.AdminUsername, resource.AdminPassword, cancellationToken).ConfigureAwait(false);

                return await _domain.GetAsync(cancellationToken).ConfigureAwait(false);
            },
            needsHttps: !string.IsNullOrEmpty(resource.AdminPassword));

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
        DomainFailure.NotAllowed => ("adminUsername", "This account may not do that in the domain."),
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
    IReadOnlyList<DomainPrincipal> Allowed,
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
/// <param name="Allowed">Names or identifiers of users and security groups.</param>
/// <param name="WindowsSignIn">The Windows sign-in switch.</param>
public sealed record UpdateDomainSignInResource(IReadOnlyList<string>? Allowed, bool WindowsSignIn);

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
public sealed record LeaveDomainResource(string? AdminUsername = null, string? AdminPassword = null)
{
    /// <summary>Without the password.</summary>
    public override string ToString() => nameof(LeaveDomainResource);
}
