// Ported from Lidarr (https://github.com/Lidarr/Lidarr), src/Lidarr.Http/Authentication/AuthenticationController.cs, GPL-3.0.
// Adapted for Wondarr: credentials come from ICredentialStore, the URL base from
// IOptionsMonitor<ServerOptions>, and GET /login renders the form the reverse proxy redirects to.

using System.Net;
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

    private readonly ICredentialStore _credentials;
    private readonly IOptionsMonitor<ServerOptions> _serverOptions;
    private readonly LoginHashLimiter _hashLimiter;
    private readonly ProxySignInService _proxy;
    private readonly ILogger<AuthenticationController> _logger;

    /// <summary>Initialises a new instance of the <see cref="AuthenticationController"/> class.</summary>
    public AuthenticationController(
        ICredentialStore credentials,
        IOptionsMonitor<ServerOptions> serverOptions,
        LoginHashLimiter hashLimiter,
        ProxySignInService proxy,
        ILogger<AuthenticationController> logger)
    {
        _credentials = credentials;
        _serverOptions = serverOptions;
        _hashLimiter = hashLimiter;
        _proxy = proxy;
        _logger = logger;
    }

    /// <summary>
    /// The login form, or the create-your-login form when no login exists yet. A person the proxy vouches for
    /// goes straight in, unless they signed out here: then the page offers it as a button.
    /// </summary>
    [HttpGet("login")]
    public async Task<IActionResult> LoginForm(
        [FromQuery] bool loginFailed,
        [FromQuery] string? returnUrl,
        CancellationToken cancellationToken)
    {
        var configured = await _credentials.IsConfiguredAsync(cancellationToken).ConfigureAwait(false);
        var state = await _proxy.GetAsync(cancellationToken).ConfigureAwait(false);
        var proxyUser = _proxy.AllowedUser(Request, state);

        if (proxyUser is not null &&
            !loginFailed &&
            !SignedOutMark.IsSet(Request) &&
            !(await HttpContext.AuthenticateAsync(nameof(AuthenticationMethod.Forms)).ConfigureAwait(false)).Succeeded)
        {
            return await SignInFromProxyAsync(proxyUser, state, returnUrl).ConfigureAwait(false);
        }

        return Content(
            LoginPage.Render(
                _serverOptions.CurrentValue.UrlBase,
                loginFailed,
                VariantFor(configured),
                Url.IsLocalUrl(returnUrl) ? returnUrl : null,
                notice: configured && Request.Query.ContainsKey("exists") ? "A login already exists. Sign in with it." : null,
                host: Request.Host.Host,
                proxyUser: proxyUser),
            "text/html; charset=utf-8");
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
        SignedOutMark.Set(HttpContext);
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
    /// Whether the <c>Origin</c> header, when there is one, names this host. A missing header (curl,
    /// an older browser on a same-site post) is allowed.
    /// </summary>
    private bool IsSameOrigin()
    {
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

        SignedOutMark.Clear(HttpContext);
        await HttpContext.SignInAsync(
            nameof(AuthenticationMethod.Forms),
            await FormsSession.CreatePrincipalAsync(username, _credentials, cancellationToken).ConfigureAwait(false),
            properties).ConfigureAwait(false);

        return RedirectInto(returnUrl);
    }

    private async Task<IActionResult> SignInFromProxyAsync(string user, ProxySignInState state, string? returnUrl)
    {
        SignedOutMark.Clear(HttpContext);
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
