using Wondarr.Core.Configuration;
using Wondarr.Core.Requests;
using Microsoft.Extensions.Options;

namespace Wondarr.Core.HealthCheck;

/// <summary>
/// Warns while the request page is on and the main app opens without a login for home network callers: the
/// people the page is for could then use the whole app (ADR-0015).
/// </summary>
public sealed class RequestPageAccessHealthCheck : IHealthCheck
{
    private readonly IRequestSettingsService _settings;
    private readonly IOptionsMonitor<ServerOptions> _server;

    /// <summary>Initialises a new instance of the <see cref="RequestPageAccessHealthCheck"/> class.</summary>
    /// <param name="settings">Says whether the page is on.</param>
    /// <param name="server">How the main app authenticates.</param>
    public RequestPageAccessHealthCheck(IRequestSettingsService settings, IOptionsMonitor<ServerOptions> server)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(server);

        _settings = settings;
        _server = server;
    }

    /// <inheritdoc />
    public string Name => nameof(RequestPageAccessHealthCheck);

    /// <inheritdoc />
    public async Task<HealthCheck> CheckAsync(CancellationToken cancellationToken)
    {
        var enabled = (await _settings.GetAsync(cancellationToken).ConfigureAwait(false)).Enabled;
        var server = _server.CurrentValue;

        // External is the proxy's to answer for, as it is everywhere else.
        var open = server.Auth == AuthenticationMethod.None
            || (server.Auth == AuthenticationMethod.Forms
                && server.AuthRequired == AuthenticationRequired.DisabledForLocalAddresses);

        return enabled && open
            ? new HealthCheck(
                Name,
                HealthCheckResult.Warning,
                "The request page is on and the main app opens without a login on the home network. Set server.auth to forms and server.auth_required to enabled in config.yml.",
                null)
            : new HealthCheck(Name, HealthCheckResult.Ok, "Request page access OK", null);
    }
}
