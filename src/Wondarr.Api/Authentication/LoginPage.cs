using System.Text.Encodings.Web;
using Wondarr.Api.Authentication.DomainSignIn;

namespace Wondarr.Api.Authentication;

/// <summary>Why a sign-in failed, where "wrong username or password" would send the person the wrong way.</summary>
public enum LoginProblem
{
    /// <summary>The right password of somebody who is not on the allowed list.</summary>
    NotAllowed,

    /// <summary>The domain wants the password changed.</summary>
    PasswordExpired,

    /// <summary>Too many wrong passwords for this account.</summary>
    TooMany,

    /// <summary>The domain did not answer.</summary>
    Unavailable,

    /// <summary>The page was opened over plain http.</summary>
    Https,

    /// <summary>The browser had no usable ticket.</summary>
    Windows,
}

/// <summary>
/// The server-rendered login form behind <c>GET /login</c>. Deliberately self-contained: inline
/// CSS, no build step, so it works before the SPA is served (P0-08). The form works without its one script.
/// </summary>
internal static class LoginPage
{
    /// <summary>What a link says that was used, has ended or was never one.</summary>
    public const string DeadLink = "This link does not work any more. Ask an Admin for a new one.";

    private const string FormActionToken = "__FORM_ACTION__";
    private const string IconToken = "__ICON__";
    private const string ErrorToken = "__ERROR__";
    private const string HeadingToken = "__HEADING__";
    private const string BodyToken = "__BODY__";
    private const string UsernameToken = "__USERNAME__";
    private const string ChoiceToken = "__CHOICE__";
    private const string LinkToken = "__TOKEN__";

    private const string Template = """
        <!DOCTYPE html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Wondarr</title>
        <link rel="icon" href="__ICON__" sizes="48x48">
        <style>
        :root { color-scheme: dark; }
        body { margin: 0; min-height: 100vh; display: flex; align-items: center; justify-content: center;
               background: #1b1b1f; color: #f2f2f4; font-family: system-ui, -apple-system, sans-serif; }
        main { width: min(22rem, 90vw); padding: 2rem; border: 1px solid #3a3a42; border-radius: 0.5rem; background: #232329; }
        h1 { margin: 0 0 1rem; font-size: 1.25rem; }
        label { display: block; margin: 0.75rem 0 0.25rem; font-size: 0.875rem; }
        input[type=text], input[type=password] { box-sizing: border-box; width: 100%; padding: 0.5rem;
               border: 1px solid #4a4a55; border-radius: 0.25rem; background: #1b1b1f; color: inherit; }
        fieldset { display: flex; gap: 1.25rem; margin: 0; padding: 0; border: 0; }
        legend { padding: 0; font-size: 0.875rem; }
        fieldset label { display: flex; align-items: center; gap: 0.5rem; margin: 0.25rem 0 0; }
        input[readonly] { color: #b9b9c3; }
        .remember { display: flex; align-items: center; gap: 0.5rem; }
        button { width: 100%; margin-top: 1.25rem; padding: 0.6rem; border: 0; border-radius: 0.25rem;
                 background: #6d5efc; color: #fff; font-size: 1rem; cursor: pointer; }
        .error { margin: 0 0 1rem; color: #ff8a8a; }
        .alt { background: #34343c; }
        form + form { margin-top: 0; }
        .hint { margin: 1rem 0 0; color: #b9b9c3; font-size: 0.875rem; }
        </style>
        </head>
        <body>
        <main>
        <h1>__HEADING__</h1>
        __ERROR__
        __BODY__
        </main>
        </body>
        </html>
        """;

    private const string SignInForm = """
        <form method="post" action="__FORM_ACTION__">
        __CHOICE__
        <label for="username">Username</label>
        <input id="username" name="username" type="text" autocomplete="username" autofocus>
        <label for="password">Password</label>
        <input id="password" name="password" type="password" autocomplete="current-password">
        <label class="remember"><input type="checkbox" name="rememberMe"> Remember me</label>
        <button type="submit">Log in</button>
        </form>
        """;

    private const string ChoiceField = """
        <fieldset>
        <legend>Account</legend>
        <label><input type="radio" name="account" value="domain"__DOMAIN__> Domain</label>
        <label><input type="radio" name="account" value="local"__LOCAL__> Local</label>
        </fieldset>
        """;

    // The name is there for the person and for their password manager; the token says whose password it is.
    private const string PasswordForm = """
        <form method="post" action="__FORM_ACTION__">
        <input type="hidden" name="token" value="__TOKEN__">
        <label for="username">Username</label>
        <input id="username" type="text" autocomplete="username" value="__USERNAME__" readonly>
        <label for="password">Password</label>
        <input id="password" name="password" type="password" autocomplete="new-password" autofocus>
        <label for="passwordAgain">Password again</label>
        <input id="passwordAgain" name="passwordAgain" type="password" autocomplete="new-password">
        <button type="submit">Save password</button>
        </form>
        """;

    private const string CreateForm = """
        <form method="post" action="__FORM_ACTION__">
        <label for="username">Username</label>
        <input id="username" name="username" type="text" autocomplete="username" value="__USERNAME__" autofocus>
        <label for="password">Password</label>
        <input id="password" name="password" type="password" autocomplete="new-password">
        <label for="passwordAgain">Password again</label>
        <input id="passwordAgain" name="passwordAgain" type="password" autocomplete="new-password">
        <label class="remember"><input type="checkbox" name="rememberMe"> Remember me</label>
        <button type="submit">Create login</button>
        </form>
        <p class="hint">No login exists yet. Choose the username and password you will sign in with.</p>
        """;

    private const string ProxyForm = """
        <form method="post" action="__FORM_ACTION__">
        <button class="alt" type="submit">Continue as __USERNAME__</button>
        </form>
        """;

    // Asked from a shared worker, which has no window a browser could put up a password box in, so the answer is yes
    // only where the browser signs in by itself. A picture in a sandboxed frame does the same, but gets no ticket
    // where third-party cookies are blocked. Typing or clicking stops it.
    private const string WindowsCheck = """
        <script data-check="__CHECK__" data-next="__NEXT__">
        (() => {
          if (!window.SharedWorker) return;
          const { check, next } = document.currentScript.dataset;
          let busy = false;
          for (const type of ['keydown', 'pointerdown', 'submit']) addEventListener(type, () => { busy = true; });
          const source = `onconnect = (event) => {
            fetch(${JSON.stringify(new URL(check, location.href).href)}, { credentials: 'include', cache: 'no-store' })
              .then((answer) => event.ports[0].postMessage(answer.ok), () => {});
          };`;
          const worker = new SharedWorker(URL.createObjectURL(new Blob([source], { type: 'text/javascript' })));
          worker.port.onmessage = (event) => { if (event.data === true && !busy) location.replace(next); };
        })();
        </script>
        """;

    private const string RemoteHint =
        """<p class="hint">No login exists yet. Create it from a device on the same network as Wondarr, or under Settings → General.</p>""";

    // Settings → General is not offered here: a caller whose Host is not trusted gets no login-free UI either.
    private const string UntrustedHostHint =
        """<p class="hint">No login exists yet. You opened Wondarr as <strong>__HOST__</strong>, a name it does not trust for setting up the first login. Open it by its IP address or a <code>.lan</code>/<code>.local</code> name, or add <code>__HOST__</code> to <code>server.allowed_hosts</code> in <code>config.yml</code>, then reload.</p>""";

    // With auth: none (api-02). The wording matches LocalHostAuthorizationResultHandler's problem detail.
    private const string LocalHostRequiredHint =
        """<p class="hint">You opened Wondarr as <strong>__HOST__</strong>, which is not a local name. With authentication off it only answers local names. Open it by its IP address or a local name (<code>.lan</code>/<code>.local</code>), add <code>__HOST__</code> to <code>server.allowed_hosts</code> in <code>config.yml</code>, or turn off <em>Only answer local host names</em> under Settings → General → Security (reached by a local name).</p>""";

    private const string HostToken = "__HOST__";

    /// <summary>What <c>GET /login</c> shows, depending on whether a login exists and who is asking.</summary>
    public enum Variant
    {
        /// <summary>The normal sign-in form.</summary>
        SignIn,

        /// <summary>No login exists and the caller is local: the create form.</summary>
        Create,

        /// <summary>No login exists and the caller is not local: an explanation and no form.</summary>
        CreateFromLocalNetwork,

        /// <summary>No login exists, the caller is on the local network, but the <c>Host</c> it used is not trusted: an explanation and no form.</summary>
        CreateWithUntrustedHost,

        /// <summary>Authentication is off and the <c>Host</c> the caller used is not a local name: an explanation and no UI.</summary>
        LocalHostRequired,

        /// <summary>Somebody with a link chooses their password.</summary>
        ChoosePassword,

        /// <summary>Only the error.</summary>
        Message,
    }

    /// <summary>The radio buttons that say where a password belongs.</summary>
    public enum AccountChoice
    {
        /// <summary>There is no domain to choose, or the page is not on https, where a domain password is not taken.</summary>
        None,

        /// <summary>Both, with the domain chosen.</summary>
        Domain,

        /// <summary>Both, with Wondarr's own chosen.</summary>
        Local,
    }

    /// <summary>Whether the form offers the choice: a domain is connected and the page is on https.</summary>
    /// <param name="context">The request.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    public static async Task<bool> HasDomainAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var domain = context.RequestServices.GetRequiredService<DomainSignInService>();

        return FormsSession.IsSecureRequest(context.Request) &&
            domain.IsOn(await domain.GetAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <summary>The words for a sign-in that failed for more than a wrong password.</summary>
    /// <param name="problem">What went wrong.</param>
    /// <param name="minutes">How long to wait, after too many wrong passwords.</param>
    public static string Describe(LoginProblem problem, int? minutes) => problem switch
    {
        LoginProblem.NotAllowed => "This account may not use Wondarr.",
        LoginProblem.PasswordExpired => "Your domain password has to be changed first.",
        LoginProblem.TooMany => $"Too many wrong passwords for this account. Try again in {Math.Clamp(minutes ?? 1, 1, 1440)} min.",
        LoginProblem.Unavailable => "The domain does not answer. Use Wondarr's own login, or try again later.",
        LoginProblem.Https => "Open Wondarr by its https address to use a domain account.",
        LoginProblem.Windows => "Windows sign-in did not work. Type your username and password.",
        _ => "Incorrect username or password.",
    };

    /// <summary>Renders the page for the given URL base and state.</summary>
    /// <param name="urlBase">The URL base the app is served under.</param>
    /// <param name="loginFailed">Whether to show the "incorrect username or password" error.</param>
    /// <param name="variant">Which of the pages to render.</param>
    /// <param name="returnUrl">An already validated local URL to land on after signing in.</param>
    /// <param name="error">An error to show in place of the login-failed one.</param>
    /// <param name="username">The username to keep filled in on the create form, or to show beside a link. A password is never echoed.</param>
    /// <param name="notice">A plain notice to show above the sign-in form.</param>
    /// <param name="proxyUser">The person the proxy names, who signed out and can come back with one click.</param>
    /// <param name="windowsUrl">Where a browser that sends its domain ticket by itself goes, or <see langword="null"/> not to try.</param>
    /// <param name="choice">Which of the account radio buttons to show and choose.</param>
    /// <param name="token">The token of the link to choose a password with.</param>
    /// <param name="host">The <c>Host</c> the caller used, without a port. Only the untrusted-host and local-host-required pages show it.</param>
    public static string Render(
        string urlBase,
        bool loginFailed,
        Variant variant,
        string? returnUrl = null,
        string? error = null,
        string? username = null,
        string? notice = null,
        string? host = null,
        string? proxyUser = null,
        string? windowsUrl = null,
        AccountChoice choice = AccountChoice.None,
        string? token = null)
    {
        // Carry returnUrl through the form so a retry still lands on the page first asked for;
        // POST /login and POST /login/setup re-validate it as a local URL before redirecting.
        var query = string.IsNullOrEmpty(returnUrl) ? string.Empty : $"?returnUrl={Uri.EscapeDataString(returnUrl)}";
        var encoder = HtmlEncoder.Default;

        // Named explicitly: a browser's own guess, /favicon.ico at the host root, misses under a URL base.
        var icon = encoder.Encode($"{urlBase}/favicon.ico");

        var heading = "Wondarr";
        string body;

        switch (variant)
        {
            case Variant.Create:
                heading = "Create your login";
                body = CreateForm
                    .Replace(UsernameToken, encoder.Encode(username ?? string.Empty), StringComparison.Ordinal)
                    .Replace(FormActionToken, encoder.Encode($"{urlBase}/login/setup{query}"), StringComparison.Ordinal);
                break;
            case Variant.CreateFromLocalNetwork:
                heading = "Create your login";
                body = RemoteHint;
                break;
            case Variant.CreateWithUntrustedHost:
                heading = "Create your login";

                // Nothing to name when the request carried no Host: the network hint is the best that can be said.
                body = string.IsNullOrWhiteSpace(host)
                    ? RemoteHint
                    : UntrustedHostHint.Replace(HostToken, encoder.Encode(host.Trim()), StringComparison.Ordinal);
                break;
            case Variant.LocalHostRequired:
                body = LocalHostRequiredHint.Replace(HostToken, encoder.Encode(host?.Trim() ?? string.Empty), StringComparison.Ordinal);
                break;
            case Variant.ChoosePassword:
                heading = "Choose a password";
                body = PasswordForm
                    .Replace(LinkToken, encoder.Encode(token ?? string.Empty), StringComparison.Ordinal)
                    .Replace(FormActionToken, encoder.Encode($"{urlBase}/login/password"), StringComparison.Ordinal)
                    .Replace(UsernameToken, encoder.Encode(username ?? string.Empty), StringComparison.Ordinal);
                break;
            case Variant.Message:
                body = string.Empty;
                break;
            default:
                body = SignInForm
                    .Replace(ChoiceToken, RenderChoice(choice), StringComparison.Ordinal)
                    .Replace(FormActionToken, encoder.Encode($"{urlBase}/login{query}"), StringComparison.Ordinal);

                if (proxyUser is not null)
                {
                    body += ProxyForm
                        .Replace(FormActionToken, encoder.Encode($"{urlBase}/login/proxy{query}"), StringComparison.Ordinal)
                        .Replace(UsernameToken, encoder.Encode(proxyUser), StringComparison.Ordinal);
                }

                if (windowsUrl is not null)
                {
                    body += WindowsCheck
                        .Replace("__CHECK__", encoder.Encode($"{urlBase}/login/windows/check"), StringComparison.Ordinal)
                        .Replace("__NEXT__", encoder.Encode(windowsUrl), StringComparison.Ordinal);
                }

                if (!string.IsNullOrEmpty(notice))
                {
                    body = $"""<p class="hint">{encoder.Encode(notice)}</p>""" + body;
                }

                break;
        }

        string errorHtml;

        if (!string.IsNullOrEmpty(error))
        {
            errorHtml = $"""<p class="error">{encoder.Encode(error)}</p>""";
        }
        else if (loginFailed)
        {
            errorHtml = """<p class="error">Incorrect username or password.</p>""";
        }
        else
        {
            errorHtml = string.Empty;
        }

        // The body goes in last so nothing a user typed is ever scanned for a token.
        return Template
            .Replace(IconToken, icon, StringComparison.Ordinal)
            .Replace(HeadingToken, heading, StringComparison.Ordinal)
            .Replace(ErrorToken, errorHtml, StringComparison.Ordinal)
            .Replace(BodyToken, body, StringComparison.Ordinal);
    }

    private static string RenderChoice(AccountChoice choice) => choice == AccountChoice.None
        ? string.Empty
        : ChoiceField
            .Replace("__DOMAIN__", choice == AccountChoice.Domain ? " checked" : string.Empty, StringComparison.Ordinal)
            .Replace("__LOCAL__", choice == AccountChoice.Local ? " checked" : string.Empty, StringComparison.Ordinal);
}
