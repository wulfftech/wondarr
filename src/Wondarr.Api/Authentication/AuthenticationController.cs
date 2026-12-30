// Ported from Lidarr (https://github.com/Lidarr/Lidarr), src/Lidarr.Http/Authentication/AuthenticationController.cs, GPL-3.0.
// Adapted for Wondarr: credentials come from ICredentialStore, the URL base from
// IOptionsMonitor<ServerOptions>, and GET /login renders the form the reverse proxy redirects to.

using System.Globalization;
using System.Net;
using Wondarr.Api.Authentication.DomainSignIn;
using Wondarr.Api.Authentication.ProxySignIn;
using Wondarr.Api.Extensions;
using Wondarr.Core.Authentication;
using Wondarr.Core.Configuration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Wondarr.Api.Authentication;

/// <summary>Signs the local user in and out of the web UI.</summary>
[AllowAnonymous]
[ApiController]
public sealed partial class AuthenticationController : Controller
{
    // The largest legitimate form is a username (at most 64 characters), a password and the
    // remember-me box, well under a kilobyte; 8 KB leaves room for a long passphrase and percent-encoding.
    private const int MaxFormBytes = 8 * 1024;

    private const string Negotiate = "Negotiate";

    private static readonly string[] MobileAgents = ["Android", "iPhone", "iPad", "Mobile"];

    private readonly ICredentialStore _credentials;
    private readonly IOptionsMonitor<ServerOptions> _serverOptions;
    private readonly LoginHashLimiter _hashLimiter;
    private readonly ProxySignInService _proxy;
    private readonly DomainSignInService _domain;
    private readonly ILogger<AuthenticationController> _logger;

    /// <summary>Initialises a new instance of the <see cref="AuthenticationController"/> class.</summary>
    public AuthenticationController(
        ICredentialStore credentials,
        IOptionsMonitor<ServerOptions> serverOptions,
        LoginHashLimiter hashLimiter,
        ProxySignInService proxy,
        DomainSignInService domain,
        ILogger<AuthenticationController> logger)
    {
        _credentials = credentials;
        _serverOptions = serverOptions;
        _hashLimiter = hashLimiter;
        _proxy = proxy;
        _domain = domain;
        _logger = logger;
    }

    /// <summary>
    /// The login form, or the create-your-login form when no login exists yet. A person the proxy vouches for
    /// goes straight in, and so does a browser that has signed in with Windows before, unless they signed out here:
    /// then the page offers it as a button.
    /// </summary>
    [HttpGet("login")]
    public async Task<IActionResult> LoginForm(
        [FromQuery] bool loginFailed,
        [FromQuery] string? returnUrl,
        [FromQuery] string? problem,
        [FromQuery] int? minutes,
        CancellationToken cancellationToken)
    {
        var configured = await _credentials.IsConfiguredAsync(cancellationToken).ConfigureAwait(false);
        var state = await _proxy.GetAsync(cancellationToken).ConfigureAwait(false);
        var proxyUser = _proxy.AllowedUser(Request, state);

        var windows = await HasWindowsSignInAsync(cancellationToken).ConfigureAwait(false);
        var tryWindows = windows && BrowserMark.WindowsWorked.IsSet(Request);

        if ((proxyUser is not null || tryWindows) &&
            !loginFailed &&
            !BrowserMark.SignedOut.IsSet(Request) &&
            !(await HttpContext.AuthenticateAsync(nameof(AuthenticationMethod.Forms)).ConfigureAwait(false)).Succeeded)
        {
            return proxyUser is not null
                ? await SignInFromProxyAsync(proxyUser, state, returnUrl).ConfigureAwait(false)
                : Redirect(WindowsUrl(returnUrl));
        }

        return Content(
            LoginPage.Render(
                _serverOptions.CurrentValue.UrlBase,
                loginFailed,
                VariantFor(configured),
                Url.IsLocalUrl(returnUrl) ? returnUrl : null,
                notice: configured && Request.Query.ContainsKey("exists") ? "A login already exists. Sign in with it." : null,
                error: loginFailed && Enum.TryParse<LoginProblem>(problem, out var known) ? LoginPage.Describe(known, minutes) : null,
                host: Request.Host.Host,
                proxyUser: proxyUser,
                windowsSignIn: windows),
            "text/html; charset=utf-8");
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

        // After signing out it takes a click here, and a link on another site is not one.
        if (!await HasWindowsSignInAsync(cancellationToken).ConfigureAwait(false) ||
            (BrowserMark.SignedOut.IsSet(Request) && !IsSameOrigin()))
        {
            return Redirect(urlBase + "/login");
        }

        if (ReadTicket() is not { } ticket)
        {
            // Set again when it works, so a browser that stops having tickets stops being sent here.
            BrowserMark.WindowsWorked.Clear(HttpContext);
            Response.Headers.WWWAuthenticate = Negotiate;

            return Page(
                StatusCodes.Status401Unauthorized,
                LoginPage.Render(
                    urlBase,
                    true,
                    LoginPage.Variant.SignIn,
                    Url.IsLocalUrl(returnUrl) ? returnUrl : null,
                    LoginPage.Describe(LoginProblem.Windows, null)));
        }

        var result = await _domain.LoginWithTicketAsync(ticket, Request.Host.Host, cancellationToken).ConfigureAwait(false);

        if (result.Outcome != DomainLoginOutcome.Success)
        {
            BrowserMark.WindowsWorked.Clear(HttpContext);

            return FailedRedirect(returnUrl, result.Outcome == DomainLoginOutcome.Refused ? LoginProblem.Windows : ProblemOf(result.Outcome));
        }

        BrowserMark.SignedOut.Clear(HttpContext);
        BrowserMark.WindowsWorked.Set(HttpContext);
        await DomainSession.SignInAsync(HttpContext, result.User!, result.Settings!, remember: false).ConfigureAwait(false);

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

        return _proxy.AllowedUser(Request, state) is { } user
            ? await SignInFromProxyAsync(user, state, returnUrl).ConfigureAwait(false)
            : Redirect(_serverOptions.CurrentValue.UrlBase + "/login");
    }

    /// <summary>Verifies the form and starts a Forms session.</summary>
    [HttpPost("login")]
    [LoginFormSizeLimit(MaxFormBytes)]
    public async Task<IActionResult> Login(
        [FromForm] LoginResource resource,
        [FromQuery] string? returnUrl,
        CancellationToken cancellationToken)
    {
        var urlBase = _serverOptions.CurrentValue.UrlBase;

        if (resource?.Username is null || resource.Password is null)
        {
            return Redirect($"{urlBase}/login?returnUrl={Uri.EscapeDataString(returnUrl ?? string.Empty)}&loginFailed=true");
        }

        if (await IsForDomainAsync(resource.Username, cancellationToken).ConfigureAwait(false))
        {
            return await LoginToDomainAsync(resource, returnUrl, cancellationToken).ConfigureAwait(false);
        }

        // The form is read by now; only the hash is capped, so a slow body holds no permit.
        using var lease = _hashLimiter.TryAcquire();

        if (lease is null)
        {
            return new LoginBusyResult();
        }

        if (!await _credentials.VerifyAsync(resource.Username, resource.Password, cancellationToken).ConfigureAwait(false))
        {
            return Redirect($"{urlBase}/login?returnUrl={Uri.EscapeDataString(returnUrl ?? string.Empty)}&loginFailed=true");
        }

        return await SignInAndRedirectAsync(resource.Username, resource.RememberMe, returnUrl, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates the first login from the login page. Only for <c>auth: forms</c>, only from a local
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
        if (await _credentials.IsConfiguredAsync(cancellationToken).ConfigureAwait(false))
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

        if (!await _credentials.TrySetInitialAsync(username!, password!, cancellationToken).ConfigureAwait(false))
        {
            return LoginExistsRedirect(options.UrlBase, safeReturnUrl);
        }

        LogSetupCompleted(_logger, remoteAddress);

        return await SignInAndRedirectAsync(username!, resource!.RememberMe, returnUrl, cancellationToken).ConfigureAwait(false);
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

    private static ContentResult Page(int statusCode, string html) =>
        new() { StatusCode = statusCode, Content = html, ContentType = "text/html; charset=utf-8" };

    [LoggerMessage(Level = LogLevel.Information, Message = "{User} signed in through the proxy")]
    private static partial void LogProxySignIn(ILogger logger, string user);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused to create the first login from {RemoteAddress}: it is not a local caller")]
    private static partial void LogSetupRefused(ILogger logger, IPAddress? remoteAddress);

    [LoggerMessage(Level = LogLevel.Information, Message = "The first login was created from {RemoteAddress}")]
    private static partial void LogSetupCompleted(ILogger logger, IPAddress? remoteAddress);

    /// <summary>
    /// Whether a typed name goes to the domain. The stored login's own name never does, so its password is never
    /// tried there; a domain account of the same name has to be typed as <c>DOMAIN\name</c>.
    /// </summary>
    private async Task<bool> IsForDomainAsync(string username, CancellationToken cancellationToken) =>
        _domain.IsOn(await _domain.GetAsync(cancellationToken).ConfigureAwait(false)) &&
        !string.Equals(
            (await _credentials.GetUsernameAsync(cancellationToken).ConfigureAwait(false))?.Trim(),
            username.Trim(),
            StringComparison.OrdinalIgnoreCase);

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
            .SignInAsync(HttpContext, result.User!, result.Settings!, resource.RememberMe == "on")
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

    private RedirectResult FailedRedirect(string? returnUrl, LoginProblem? problem, TimeSpan? wait = null)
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

    private async Task<IActionResult> SignInAndRedirectAsync(
        string username,
        string? rememberMe,
        string? returnUrl,
        CancellationToken cancellationToken)
    {
        var properties = new AuthenticationProperties
        {
            IsPersistent = rememberMe == "on",
        };

        BrowserMark.SignedOut.Clear(HttpContext);
        await HttpContext.SignInAsync(
            nameof(AuthenticationMethod.Forms),
            await FormsSession.CreatePrincipalAsync(username, _credentials, cancellationToken).ConfigureAwait(false),
            properties).ConfigureAwait(false);

        return RedirectInto(returnUrl);
    }

    private async Task<IActionResult> SignInFromProxyAsync(string user, ProxySignInState state, string? returnUrl)
    {
        BrowserMark.SignedOut.Clear(HttpContext);
        await ProxySession.SignInAsync(HttpContext, user, state).ConfigureAwait(false);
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
