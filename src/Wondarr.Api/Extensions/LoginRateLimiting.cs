using System.Globalization;
using System.Net;
using System.Threading.RateLimiting;
using Wondarr.Api.Authentication;
using Wondarr.Api.Authentication.ProxySignIn;
using Wondarr.Core.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Wondarr.Api.Extensions;

/// <summary>
/// Throttles <c>POST /login</c>, <c>POST /login/setup</c> and <c>POST /login/password</c> (R-037). Two limits apply, both
/// answered with 429 and <c>Retry-After</c>:
/// <list type="bullet">
/// <item>per caller: a fixed window of <see cref="AttemptsPerMinute"/> attempts a minute, partitioned by the socket address (here, in the middleware);</item>
/// <item>across all callers: <see cref="ConcurrentHashes"/> password checks at a time, because each one runs PBKDF2 and a flood must not pin every core. That cap is a <see cref="LoginHashLimiter"/> the actions take a lease from once the form is read, so a connection trickling its body holds no permit.</item>
/// </list>
/// </summary>
public static class LoginRateLimiting
{
    /// <summary>Attempts one address may make in a minute.</summary>
    public const int AttemptsPerMinute = 10;

    /// <summary>Domain tickets one address may send in a minute.</summary>
    public const int TicketsPerMinute = 120;

    /// <summary>Password checks that may run at once, across all callers.</summary>
    public const int ConcurrentHashes = 2;

    /// <summary>The message the login page shows after a 429.</summary>
    public const string TooManyAttemptsMessage = "Too many sign-in attempts. Wait a minute and try again.";

    /// <summary>The message after a 429 from the concurrency cap rather than the per-address window.</summary>
    public const string BusyMessage = "Wondarr is busy checking other sign-ins. Try again in a few seconds.";

    private const string PasswordPath = "/login/password";
    private const string DomainSettingsPath = "/api/v1/config/domain-sign-in";

    // Only the per-address window knows when it resets; the concurrency cap does not, and clears in seconds.
    private const int BusyRetryAfterSeconds = 5;

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    /// <summary>Registers the limiters and the 429 response.</summary>
    public static IServiceCollection AddLoginRateLimiting(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<LoginHashLimiter>();

        return services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context => IsTicket(context.Request)
                ? RateLimitPartition.GetFixedWindowLimiter(
                    "ticket " + PartitionKey(CallerAddress(context)),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = TicketsPerMinute,
                        Window = Window,
                        QueueLimit = 0,
                    })
                : IsLoginPost(context.Request)
                ? RateLimitPartition.GetFixedWindowLimiter(
                    PartitionKey(CallerAddress(context)),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = AttemptsPerMinute,
                        Window = Window,
                        QueueLimit = 0,
                    })
                : RateLimitPartition.GetNoLimiter("other"));

            options.OnRejected = WriteRejectionAsync;
        });
    }

    /// <summary>
    /// The address to count. Behind a proxy every visitor shares the proxy's, so one person's wrong passwords
    /// would lock out the rest; when the proxy proves itself with its key, the address it added counts.
    /// </summary>
    private static IPAddress? CallerAddress(HttpContext context)
    {
        // The settings are in memory once anyone has opened the login page, which comes before a post to it.
        var state = context.RequestServices.GetRequiredService<ProxySignInService>().Loaded;

        if (state is { Settings.Enabled: true } && ProxySignInService.HasKey(context.Request, state))
        {
            // The last entry is the one the proxy itself added; a visitor can write the ones before it.
            var forwarded = context.Request.Headers["X-Forwarded-For"].ToString().Split(',')[^1].Trim();

            if (IPAddress.TryParse(forwarded, out var address))
            {
                return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            }
        }

        return context.GetRemoteIp();
    }

    // Routing ignores case and a trailing slash, so the limiter must too: every request that can reach
    // one of these actions is limited. The settings ones try an admin's password on the domain.
    private static bool IsLoginPost(HttpRequest request) => Normalise(request.Path) switch
    {
        "/login" or "/login/setup" or PasswordPath => HttpMethods.IsPost(request.Method),
        DomainSettingsPath + "/join" or DomainSettingsPath + "/connect" or DomainSettingsPath + "/hosts" or DomainSettingsPath + "/leave" =>
            HttpMethods.IsPost(request.Method),
        _ => false,
    };

    /// <summary>
    /// Whether a browser sends its domain ticket. That is nothing anybody can guess, but it costs work to check, so
    /// it has a wide window of its own: behind a proxy everybody shares one, and browsers sign in by themselves.
    /// </summary>
    private static bool IsTicket(HttpRequest request) =>
        request.Headers.Authorization.Count > 0 && Normalise(request.Path) == "/login/windows";

    private static string Normalise(PathString path) =>
        (path.Value ?? string.Empty).TrimEnd('/').ToLowerInvariant();

    /// <summary>One window per IPv4 address, and per /64 for IPv6 (a client usually holds a whole /64).</summary>
    internal static string PartitionKey(IPAddress? address)
    {
        if (address is null)
        {
            return "unknown";
        }

        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6 || address.IsIPv4MappedToIPv6)
        {
            return address.ToString();
        }

        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);

        return new IPAddress(bytes) + "/64";
    }

    private static ValueTask WriteRejectionAsync(OnRejectedContext rejection, CancellationToken cancellationToken)
    {
        var windowRejected = rejection.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry);

        return WriteTooManyAsync(
            rejection.HttpContext,
            windowRejected,
            windowRejected ? (int)Math.Ceiling(retry.TotalSeconds) : BusyRetryAfterSeconds,
            cancellationToken);
    }

    /// <summary>The 429 answer for a sign-in refused because every password check is taken.</summary>
    internal static ValueTask WriteBusyAsync(HttpContext context, CancellationToken cancellationToken) =>
        WriteTooManyAsync(context, false, BusyRetryAfterSeconds, cancellationToken);

    private static async ValueTask WriteTooManyAsync(
        HttpContext context,
        bool windowRejected,
        int retryAfter,
        CancellationToken cancellationToken)
    {
        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.Response.Headers.RetryAfter = retryAfter.ToString(CultureInfo.InvariantCulture);

        if (context.Request.Path.StartsWithSegments("/api"))
        {
            await Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: windowRejected ? TooManyAttemptsMessage : BusyMessage)
                .ExecuteAsync(context)
                .ConfigureAwait(false);
            return;
        }

        context.Response.ContentType = "text/html; charset=utf-8";

        // The form posts the page itself, so a bare 429 would leave the user on a blank browser error.
        var urlBase = context.RequestServices.GetRequiredService<IOptionsMonitor<ServerOptions>>().CurrentValue.UrlBase;
        var variant = Normalise(context.Request.Path) switch
        {
            "/login/setup" => LoginPage.Variant.Create,

            // Its form needs the token, which was in the form that was refused: going back has it.
            PasswordPath => LoginPage.Variant.Message,
            _ => LoginPage.Variant.SignIn,
        };

        // Only a Wondarr password waits for a password check, so that is what was chosen when they are all taken.
        var choice = !await LoginPage.HasDomainAsync(context, cancellationToken).ConfigureAwait(false) ? LoginPage.AccountChoice.None
            : windowRejected ? LoginPage.AccountChoice.Domain
            : LoginPage.AccountChoice.Local;
        var returnUrl = context.Request.Query["returnUrl"].ToString();

        await context.Response.WriteAsync(
            LoginPage.Render(
                urlBase,
                false,
                variant,
                IsLocalUrl(returnUrl) ? returnUrl : null,
                windowRejected ? TooManyAttemptsMessage : BusyMessage,
                choice: choice),
            cancellationToken).ConfigureAwait(false);
    }

    private static bool IsLocalUrl(string url) =>
        url.Length > 1 && url[0] == '/' && url[1] != '/' && url[1] != '\\';
}
