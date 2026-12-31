// Ported from Lidarr (https://github.com/Lidarr/Lidarr), src/Lidarr.Http/Authentication/AuthenticationController.cs, GPL-3.0.
// Adapted for Wondarr: users come from IAccountService, the URL base from
// IOptionsMonitor<ServerOptions>, and GET /login renders the form the reverse proxy redirects to.

using System.Globalization;
using System.Net;
using Wondarr.Api.Authentication.DomainSignIn;
using Wondarr.Api.Authentication.ProxySignIn;
using Wondarr.Api.Extensions;
using Wondarr.Core.Authentication;
using Wondarr.Core.Configuration;
using Wondarr.Core.Domain;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Wondarr.Api.Authentication;

/// <summary>Signs people in and out of the web UI.</summary>
[AllowAnonymous]
[ApiController]
public sealed partial class AuthenticationController : Controller
{
    // The largest legitimate form is a username (at most 64 characters), a password typed twice and the token of a
    // link, well under two kilobytes; 8 KB leaves room for a long passphrase and percent-encoding.
    private const int MaxFormBytes = 8 * 1024;

    private const string Negotiate = "Negotiate";
    private const string DomainAccount = "domain";
    private const string LocalAccount = "local";

    private static readonly string[] MobileAgents = ["Android", "iPhone", "iPad", "Mobile"];

    // The smallest picture there is: one transparent GIF pixel.
    private static readonly byte[] Pixel = Convert.FromBase64String("R0lGODlhAQABAAAAACH5BAEKAAEALAAAAAABAAEAAAICTAEAOw==");

    private readonly IAccountService _accounts;
    private readonly IOptionsMonitor<ServerOptions> _serverOptions;
    private readonly LoginHashLimiter _hashLimiter;
    private readonly ProxySignInService _proxy;
    private readonly DomainSignInService _domain;
    private readonly PasswordLinks _links;
    private readonly ILogger<AuthenticationController> _logger;

    /// <summary>Initialises a new instance of the <see cref="AuthenticationController"/> class.</summary>
    public AuthenticationController(
        IAccountService accounts,
        IOptionsMonitor<ServerOptions> serverOptions,
        LoginHashLimiter hashLimiter,
        ProxySignInService proxy,
        DomainSignInService domain,
        PasswordLinks links,
        ILogger<AuthenticationController> logger)
    {
        _accounts = accounts;
        _serverOptions = serverOptions;
        _hashLimiter = hashLimiter;
        _proxy = proxy;
        _domain = domain;
        _links = links;
        _logger = logger;
    }

    /// <summary>
    /// The login form, or the create-your-login form when no login exists yet. A person the proxy vouches for
    /// goes straight in, and the page takes a browser that signs in with Windows by itself there. Not after signing
    /// out here: then a person from the proxy gets a button, and a password is typed for a domain account.
    /// </summary>
    [HttpGet("login")]
    public async Task<IActionResult> LoginForm(
        [FromQuery] bool loginFailed,
        [FromQuery] string? returnUrl,
        [FromQuery] string? problem,
        [FromQuery] int? minutes,
        [FromQuery] string? account,
        CancellationToken cancellationToken)
    {
        var configured = await _accounts.IsConfiguredAsync(cancellationToken).ConfigureAwait(false);
        var state = await _proxy.GetAsync(cancellationToken).ConfigureAwait(false);
        var proxyUser = _proxy.AllowedUser(Request, state);

        var windows = false;
        var error = loginFailed && Enum.TryParse<LoginProblem>(problem, out var known) ? LoginPage.Describe(known, minutes) : null;

        if (!loginFailed &&
            !BrowserMark.SignedOut.IsSet(Request) &&
            !(await HttpContext.AuthenticateAsync(nameof(AuthenticationMethod.Forms)).ConfigureAwait(false)).Succeeded)
        {
            if (proxyUser is null)
            {
                windows = await HasWindowsSignInAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (await SignInFromProxyAsync(proxyUser, state, returnUrl, cancellationToken).ConfigureAwait(false) is { } signedIn)
            {
                return signedIn;
            }
            else
            {
                // On the list, but disabled here: a button would only end up here again.
                error = LoginPage.Describe(LoginProblem.NotAllowed, null);
                proxyUser = null;
            }
        }

        return Content(
            LoginPage.Render(
                _serverOptions.CurrentValue.UrlBase,
                loginFailed,
                VariantFor(configured),
                Url.IsLocalUrl(returnUrl) ? returnUrl : null,
                notice: configured && Request.Query.ContainsKey("exists") ? "A login already exists. Sign in with it." : null,
                error: error,
                host: Request.Host.Host,
                proxyUser: proxyUser,
                windowsUrl: windows ? WindowsUrl(returnUrl) : null,
                choice: !await HasDomainAsync(cancellationToken).ConfigureAwait(false) ? LoginPage.AccountChoice.None
                    : account == LocalAccount ? LoginPage.AccountChoice.Local
                    : LoginPage.AccountChoice.Domain),
            "text/html; charset=utf-8");
    }

    /// <summary>
    /// Whether this browser sends its domain ticket by itself. The login page loads this as a picture in a sandboxed
    /// frame, where a browser that would not never puts up a password box of its own.
    /// </summary>
    [HttpGet("login/windows/check")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> CheckWindows(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";

        if (!await HasWindowsSignInAsync(cancellationToken).ConfigureAwait(false))
        {
            return NotFound();
        }

        if (ReadTicket() is not { } ticket)
        {
            Response.Headers.WWWAuthenticate = Negotiate;

            return StatusCode(StatusCodes.Status401Unauthorized);
        }

        // NTLM is what a PC outside the domain sends in its place, and Wondarr does not take it.
        return ticket.AsSpan().IndexOf("NTLMSSP\0"u8) >= 0 ? NotFound() : File(Pixel, "image/gif");
    }

    /// <summary>
    /// Signs in with the ticket a browser on a domain PC has. The first answer asks for it; a browser that has
    /// none shows the page that comes with that answer, which is the login form.
    /// </summary>
    [HttpGet("login/windows")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> LoginWithWindows([FromQuery] string? returnUrl, CancellationToken cancellationToken)
    {
        var urlBase = _serverOptions.CurrentValue.UrlBase;

        // After signing out it takes a typed password, whatever link leads here.
        if (!await HasWindowsSignInAsync(cancellationToken).ConfigureAwait(false) || BrowserMark.SignedOut.IsSet(Request))
        {
            return Redirect(urlBase + "/login");
        }

        if (ReadTicket() is not { } ticket)
        {
            Response.Headers.WWWAuthenticate = Negotiate;

            return Page(
                StatusCodes.Status401Unauthorized,
                LoginPage.Render(
                    urlBase,
                    true,
                    LoginPage.Variant.SignIn,
                    Url.IsLocalUrl(returnUrl) ? returnUrl : null,
                    LoginPage.Describe(LoginProblem.Windows, null),
                    choice: LoginPage.AccountChoice.Domain));
        }

        var result = await _domain.LoginWithTicketAsync(ticket, Request.Host.Host, cancellationToken).ConfigureAwait(false);

        if (result.Outcome != DomainLoginOutcome.Success)
        {
            return FailedRedirect(returnUrl, result.Outcome == DomainLoginOutcome.Refused ? LoginProblem.Windows : ProblemOf(result.Outcome));
        }

        await DomainSession.SignInAsync(HttpContext, result, remember: false).ConfigureAwait(false);

        return RedirectInto(IsSignInPath(returnUrl) ? null : returnUrl);
    }

    /// <summary>Signs in the person the proxy vouches for, after they signed out and came back.</summary>
    [HttpPost("login/proxy")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> LoginFromProxy([FromQuery] string? returnUrl, CancellationToken cancellationToken)
    {
        if (!IsSameOrigin())
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var state = await _proxy.GetAsync(cancellationToken).ConfigureAwait(false);

        if (_proxy.AllowedUser(Request, state) is not { } user)
        {
            return Redirect(_serverOptions.CurrentValue.UrlBase + "/login");
        }

        return await SignInFromProxyAsync(user, state, returnUrl, cancellationToken).ConfigureAwait(false)
            ?? FailedRedirect(returnUrl, LoginProblem.NotAllowed);
    }

    /// <summary>
    /// Verifies the form and starts a session. The form says where the password belongs, and it is never tried at the
    /// other place.
    /// </summary>
    [HttpPost("login")]
    [LoginFormSizeLimit(MaxFormBytes)]
    public async Task<IActionResult> Login(
        [FromForm] LoginResource resource,
        [FromQuery] string? returnUrl,
        CancellationToken cancellationToken)
    {
        if (resource?.Username is null || resource.Password is null)
        {
            return FailedRedirect(returnUrl, null);
        }

        if (resource.Account == DomainAccount)
        {
            return await LoginToDomainAsync(resource, returnUrl, cancellationToken).ConfigureAwait(false);
        }

        if (!string.IsNullOrEmpty(resource.Account) && resource.Account != LocalAccount)
        {
            return FailedRedirect(returnUrl, null);
        }

        // Another site must not be able to sign its visitors in as somebody else. Only what the browser itself says
        // counts here: behind a proxy that changes the host, the Origin header differs on Wondarr's own page too.
        if (Request.Headers["Sec-Fetch-Site"].ToString() is not ("" or "same-origin" or "none"))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        // The form is read by now; only the hash is capped, so a slow body holds no permit.
        using var lease = _hashLimiter.TryAcquire();

        if (lease is null)
        {
            return new LoginBusyResult();
        }

        if (await _accounts.VerifyAsync(resource.Username, resource.Password, cancellationToken).ConfigureAwait(false) is not { } account)
        {
            // The page asks again for the same kind of account, or the next try would go to the domain.
            return FailedRedirect(returnUrl, null, account: await HasDomainAsync(cancellationToken).ConfigureAwait(false) ? LocalAccount : null);
        }

        return await SignInAndRedirectAsync(account, resource.RememberMe, returnUrl).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates the first login, which is an Admin, from the login page. Only for <c>auth: forms</c>, only from a local
    /// address, and only while no login exists. Like <c>POST /login</c> it carries no antiforgery
    /// token.
    /// </summary>
    [HttpPost("login/setup")]
    [LoginFormSizeLimit(MaxFormBytes)]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> Setup(
        [FromForm] SetupResource resource,
        [FromQuery] string? returnUrl,
        CancellationToken cancellationToken)
    {
        var options = _serverOptions.CurrentValue;

        if (options.Auth != AuthenticationMethod.Forms)
        {
            return NotFound();
        }

        // A form on another site must not be able to create the login for a visitor on the local network.
        if (!IsSameOrigin())
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var safeReturnUrl = Url.IsLocalUrl(returnUrl) ? returnUrl : null;
        var remoteAddress = HttpContext.GetRemoteIp();

        // First, so a remote POST on a configured instance gets the ordinary "a login exists" answer.
        if (await _accounts.IsConfiguredAsync(cancellationToken).ConfigureAwait(false))
        {
            return LoginExistsRedirect(options.UrlBase, safeReturnUrl);
        }

        var verdict = LocalCallerRules.Evaluate(HttpContext, options);

        if (verdict != LocalCallerVerdict.Local)
        {
            LogSetupRefused(_logger, remoteAddress);

            return Page(
                StatusCodes.Status403Forbidden,
                LoginPage.Render(options.UrlBase, false, CreateVariantFor(verdict), safeReturnUrl, host: Request.Host.Host));
        }

        var username = resource?.Username;
        var password = resource?.Password;

        var error = Validate(username, password, resource?.PasswordAgain);

        if (error is not null)
        {
            return Page(
                StatusCodes.Status400BadRequest,
                LoginPage.Render(options.UrlBase, false, LoginPage.Variant.Create, safeReturnUrl, error, username));
        }

        using var lease = _hashLimiter.TryAcquire();

        if (lease is null)
        {
            return new LoginBusyResult();
        }

        Account? account;

        try
        {
            account = await _accounts.TryCreateFirstAsync(username!, password!, cancellationToken).ConfigureAwait(false);
        }
        catch (AccountException exception)
        {
            return Page(
                StatusCodes.Status400BadRequest,
                LoginPage.Render(options.UrlBase, false, LoginPage.Variant.Create, safeReturnUrl, exception.Message, username));
        }

        if (account is null)
        {
            return LoginExistsRedirect(options.UrlBase, safeReturnUrl);
        }

        LogSetupCompleted(_logger, remoteAddress);

        return await SignInAndRedirectAsync(account, resource!.RememberMe, returnUrl).ConfigureAwait(false);
    }

    /// <summary>The page behind a link an Admin made: choose a password, once.</summary>
    [HttpGet("login/password")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> PasswordForm([FromQuery] string? token, CancellationToken cancellationToken) =>
        await FindByLinkAsync(token, cancellationToken).ConfigureAwait(false) is { } account
            ? PasswordPage(StatusCodes.Status200OK, account.Username!, token!, null)
            : DeadLink();

    /// <summary>
    /// Sets the password somebody chose through a link and signs them in. The link, and every session they had, ends
    /// with it. It takes no https, because without a domain Wondarr itself does not either.
    /// </summary>
    [HttpPost("login/password")]
    [LoginFormSizeLimit(MaxFormBytes)]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> ChoosePassword([FromForm] ChoosePasswordResource resource, CancellationToken cancellationToken)
    {
        if (!IsSameOrigin())
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        if (await FindByLinkAsync(resource?.Token, cancellationToken).ConfigureAwait(false) is not { } account)
        {
            return DeadLink();
        }

        if (Validate(account.Username, resource!.Password, resource.PasswordAgain) is { } error)
        {
            return PasswordPage(StatusCodes.Status400BadRequest, account.Username!, resource.Token!, error);
        }

        using var lease = _hashLimiter.TryAcquire();

        if (lease is null)
        {
            return new LoginBusyResult();
        }

        // The stamp is compared again inside the write, so of two uses at once one finds the link dead.
        var changed = await _accounts
            .SetPasswordWithLinkAsync(account.Id, account.SessionStamp, resource.Password!, cancellationToken)
            .ConfigureAwait(false);

        if (changed is null)
        {
            return DeadLink();
        }

        LogPasswordChosen(_logger, account.Id);

        return await SignInAndRedirectAsync(changed, rememberMe: null, returnUrl: null).ConfigureAwait(false);
    }

    /// <summary>Ends the Forms session. The proxy does not start the next one by itself.</summary>
    [HttpGet("logout")]
    public async Task<IActionResult> Logout()
    {
        BrowserMark.SignedOut.Set(HttpContext);
        await HttpContext.SignOutAsync(nameof(AuthenticationMethod.Forms)).ConfigureAwait(false);

        return Redirect(_serverOptions.CurrentValue.UrlBase + "/");
    }

    private static string? Validate(string? username, string? password, string? passwordAgain)
    {
        // The same rules as PUT /api/v1/auth/user, plus the two passwords must match.
        if (string.IsNullOrWhiteSpace(username) || username.Length > AuthUserController.MaxUsernameLength)
        {
            return $"The username must be between 1 and {AuthUserController.MaxUsernameLength} characters.";
        }

        if (password is null || password.Length < AuthUserController.MinPasswordLength)
        {
            return $"The password must be at least {AuthUserController.MinPasswordLength} characters.";
        }

        return string.Equals(password, passwordAgain, StringComparison.Ordinal)
            ? null
            : "The two passwords do not match.";
    }

    private async Task<Account?> FindByLinkAsync(string? token, CancellationToken cancellationToken) =>
        _links.Read(token) is { } link &&
        await _accounts.FindAsync(link.Id, cancellationToken).ConfigureAwait(false) is { Enabled: true, Username: not null } account &&
        string.Equals(account.SessionStamp, link.Stamp, StringComparison.Ordinal)
            ? account
            : null;

    private ContentResult PasswordPage(int statusCode, string username, string token, string? error)
    {
        KeepToSelf();

        return Page(
            statusCode,
            LoginPage.Render(_serverOptions.CurrentValue.UrlBase, false, LoginPage.Variant.ChoosePassword, error: error, username: username, token: token));
    }

    private ContentResult DeadLink()
    {
        KeepToSelf();

        return Page(
            StatusCodes.Status410Gone,
            LoginPage.Render(_serverOptions.CurrentValue.UrlBase, false, LoginPage.Variant.Message, error: LoginPage.DeadLink));
    }

    /// <summary>The address of the page is a way in, so it is neither stored nor told to another site.</summary>
    private void KeepToSelf()
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "same-origin";
    }

    private static ContentResult Page(int statusCode, string html) =>
        new() { StatusCode = statusCode, Content = html, ContentType = "text/html; charset=utf-8" };

    [LoggerMessage(Level = LogLevel.Information, Message = "{User} signed in through the proxy")]
    private static partial void LogProxySignIn(ILogger logger, string user);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused to create the first login from {RemoteAddress}: it is not a local caller")]
    private static partial void LogSetupRefused(ILogger logger, IPAddress? remoteAddress);

    [LoggerMessage(Level = LogLevel.Information, Message = "The first login was created from {RemoteAddress}")]
    private static partial void LogSetupCompleted(ILogger logger, IPAddress? remoteAddress);

    [LoggerMessage(Level = LogLevel.Information, Message = "User {Id} chose a password through a link")]
    private static partial void LogPasswordChosen(ILogger logger, long id);

    /// <summary>Whether the form lets people say which kind of account they have.</summary>
    private Task<bool> HasDomainAsync(CancellationToken cancellationToken) => LoginPage.HasDomainAsync(HttpContext, cancellationToken);

    private async Task<IActionResult> LoginToDomainAsync(LoginResource resource, string? returnUrl, CancellationToken cancellationToken)
    {
        // Another site must not be able to make its visitors guess at somebody's domain password.
        if (!IsSameOrigin())
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!FormsSession.IsSecureRequest(Request))
        {
            return FailedRedirect(returnUrl, LoginProblem.Https);
        }

        var result = await _domain.LoginAsync(resource.Username!, resource.Password!, cancellationToken).ConfigureAwait(false);

        if (result.Outcome != DomainLoginOutcome.Success)
        {
            return FailedRedirect(returnUrl, ProblemOf(result.Outcome), result.RetryAfter);
        }

        BrowserMark.SignedOut.Clear(HttpContext);
        await DomainSession
            .SignInAsync(HttpContext, result, resource.RememberMe == "on")
            .ConfigureAwait(false);

        return RedirectInto(IsSignInPath(returnUrl) ? null : returnUrl);
    }

    private static LoginProblem? ProblemOf(DomainLoginOutcome outcome) => outcome switch
    {
        DomainLoginOutcome.NotAllowed => LoginProblem.NotAllowed,
        DomainLoginOutcome.PasswordExpired => LoginProblem.PasswordExpired,
        DomainLoginOutcome.TooMany => LoginProblem.TooMany,
        DomainLoginOutcome.Unavailable => LoginProblem.Unavailable,
        _ => null,
    };

    private RedirectResult FailedRedirect(string? returnUrl, LoginProblem? problem, TimeSpan? wait = null, string? account = null)
    {
        var query = $"returnUrl={Uri.EscapeDataString(returnUrl ?? string.Empty)}&loginFailed=true";

        if (problem is not null)
        {
            query += $"&problem={problem}";
        }

        if (wait is { } time)
        {
            query += string.Create(CultureInfo.InvariantCulture, $"&minutes={Math.Ceiling(time.TotalMinutes)}");
        }

        if (account is not null)
        {
            query += $"&account={account}";
        }

        return Redirect($"{_serverOptions.CurrentValue.UrlBase}/login?{query}");
    }

    private string WindowsUrl(string? returnUrl) =>
        $"{_serverOptions.CurrentValue.UrlBase}/login/windows" +
        (Url.IsLocalUrl(returnUrl) ? $"?returnUrl={Uri.EscapeDataString(returnUrl!)}" : string.Empty);

    /// <summary>Whether this browser, at this address, could sign in with Windows. A phone or tablet could not.</summary>
    private async Task<bool> HasWindowsSignInAsync(CancellationToken cancellationToken)
    {
        if (!FormsSession.IsSecureRequest(Request) ||
            !_domain.HasWindowsSignIn(await _domain.GetAsync(cancellationToken).ConfigureAwait(false), Request.Host.Host))
        {
            return false;
        }

        var agent = Request.Headers.UserAgent.ToString();

        return !MobileAgents.Any(part => agent.Contains(part, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>What came after <c>Negotiate</c>, or <see langword="null"/> when nothing usable did.</summary>
    private byte[]? ReadTicket()
    {
        var authorization = Request.Headers.Authorization.ToString();

        if (!authorization.StartsWith(Negotiate + " ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var text = authorization[(Negotiate.Length + 1)..].Trim();
        var ticket = new byte[(text.Length / 4 * 3) + 3];

        return Convert.TryFromBase64String(text, ticket, out var length) && length > 0 ? ticket[..length] : null;
    }

    /// <summary>
    /// Whether the request came from Wondarr's own page. A browser says so itself over https; otherwise the
    /// <c>Origin</c> header, when there is one, has to name this host. A missing header (curl, an older browser
    /// on a same-site post) is allowed.
    /// </summary>
    private bool IsSameOrigin()
    {
        var site = Request.Headers["Sec-Fetch-Site"].ToString();

        if (site.Length > 0)
        {
            return site is "same-origin" or "none";
        }

        if (!Request.Headers.TryGetValue(HeaderNames.Origin, out var origin) || origin.Count == 0)
        {
            return true;
        }

        // Uri drops a scheme's default port, so "http://nas:80" and "http://nas" compare equal.
        return Uri.TryCreate(origin.ToString(), UriKind.Absolute, out var originUri) &&
            Uri.TryCreate($"{Request.Scheme}://{Request.Host}", UriKind.Absolute, out var hostUri) &&
            string.Equals(originUri.Authority, hostUri.Authority, StringComparison.OrdinalIgnoreCase);
    }

    private RedirectResult LoginExistsRedirect(string urlBase, string? safeReturnUrl)
    {
        var query = string.IsNullOrEmpty(safeReturnUrl) ? string.Empty : $"returnUrl={Uri.EscapeDataString(safeReturnUrl)}&";

        return Redirect($"{urlBase}/login?{query}exists=true");
    }

    private LoginPage.Variant VariantFor(bool configured)
    {
        // Only the forms login has a page to create a login on.
        if (configured || _serverOptions.CurrentValue.Auth != AuthenticationMethod.Forms)
        {
            return LoginPage.Variant.SignIn;
        }

        return CreateVariantFor(LocalCallerRules.Evaluate(HttpContext, _serverOptions.CurrentValue));
    }

    // The local rule is the one UiAuthorizationHandler applies for disabledForLocalAddresses; the verdict
    // picks the page whose advice fits the rule that failed.
    private static LoginPage.Variant CreateVariantFor(LocalCallerVerdict verdict) => verdict switch
    {
        LocalCallerVerdict.Local => LoginPage.Variant.Create,
        LocalCallerVerdict.HostNotTrusted => LoginPage.Variant.CreateWithUntrustedHost,
        _ => LoginPage.Variant.CreateFromLocalNetwork,
    };

    private async Task<IActionResult> SignInAndRedirectAsync(Account account, string? rememberMe, string? returnUrl)
    {
        BrowserMark.SignedOut.Clear(HttpContext);
        await FormsSession.SignInAsync(HttpContext, account, rememberMe == "on").ConfigureAwait(false);

        return RedirectInto(returnUrl);
    }

    /// <summary>Signs in the person the proxy named, or gives <see langword="null"/> when they are disabled here.</summary>
    private async Task<IActionResult?> SignInFromProxyAsync(
        string user,
        ProxySignInState state,
        string? returnUrl,
        CancellationToken cancellationToken)
    {
        var listed = ProxySignInService.ListedAccess(state.Settings, user) ?? AccessLevel.Read;

        if (await _accounts.SignInProxyAsync(user, listed, cancellationToken).ConfigureAwait(false) is not { } account)
        {
            return null;
        }

        BrowserMark.SignedOut.Clear(HttpContext);
        await ProxySession.SignInAsync(HttpContext, account, state).ConfigureAwait(false);
        LogProxySignIn(_logger, user);

        return RedirectInto(IsSignInPath(returnUrl) ? null : returnUrl);
    }

    /// <summary>Whether a return address leads back to the login page or the way out, which would go round in circles.</summary>
    private bool IsSignInPath(string? returnUrl)
    {
        var path = (returnUrl ?? string.Empty).Split('?', '#')[0];
        var urlBase = _serverOptions.CurrentValue.UrlBase;

        if (urlBase.Length > 0 && path.StartsWith(urlBase + "/", StringComparison.OrdinalIgnoreCase))
        {
            path = path[urlBase.Length..];
        }

        path = path.TrimEnd('/');

        return path.Equals("/login", StringComparison.OrdinalIgnoreCase) || path.Equals("/logout", StringComparison.OrdinalIgnoreCase);
    }

    private RedirectResult RedirectInto(string? returnUrl)
    {
        var urlBase = _serverOptions.CurrentValue.UrlBase;

        if (string.IsNullOrWhiteSpace(returnUrl) || !Url.IsLocalUrl(returnUrl))
        {
            return Redirect(urlBase + "/");
        }

        return Redirect(string.IsNullOrWhiteSpace(urlBase) || returnUrl.StartsWith(urlBase, StringComparison.Ordinal)
            ? returnUrl
            : urlBase + returnUrl);
    }
}
