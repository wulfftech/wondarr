using System.Collections;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Wondarr.Core.Authentication;
using Wondarr.Core.Configuration;

namespace Wondarr.Api.Authentication;

/// <summary>The security setting the UI edits (Settings &gt; General &gt; Security).</summary>
/// <param name="RequireLocalHost">Whether, with <c>auth: none</c>, only a local host name is answered.</param>
/// <param name="RequireLocalHostLocked">Whether the environment sets it (<c>APP__SERVER__REQUIRE_LOCAL_HOST</c>), so it cannot be changed here.</param>
/// <param name="LoginRule">Who has to sign in.</param>
/// <param name="LoginRuleLocked">Whether the environment sets that (<c>APP__SERVER__AUTH</c> or <c>APP__SERVER__AUTH_REQUIRED</c>).</param>
public sealed record SecuritySettingsResource(
    bool RequireLocalHost,
    bool RequireLocalHostLocked,
    LoginRule LoginRule,
    bool LoginRuleLocked);

/// <summary>Who has to sign in with Wondarr.</summary>
public enum LoginRule
{
    /// <summary>Everyone.</summary>
    Everyone,

    /// <summary>Everyone but the local network (<c>auth_required: disabledForLocalAddresses</c>).</summary>
    LocalNetworkSkips,

    /// <summary>Nobody (<c>auth: none</c> or <c>external</c>).</summary>
    Off,
}

/// <summary>The change to the security setting.</summary>
/// <param name="RequireLocalHost">The new value, or <see langword="null"/> to leave it alone.</param>
public sealed record SecuritySettingsUpdateResource(bool? RequireLocalHost = null);

/// <summary>How an update of the security setting ended.</summary>
/// <param name="Success">Whether the setting was written.</param>
/// <param name="Errors">Why it was refused.</param>
public sealed record SecuritySettingsResult(bool Success, IReadOnlyList<string> Errors);

/// <summary>Reads and writes <c>server.require_local_host</c> and the login rule, and nothing else in the <c>server</c> section.</summary>
public interface ISecuritySettingsService
{
    /// <summary>Reports the setting and whether the environment owns it.</summary>
    SecuritySettingsResource Current();

    /// <summary>Writes the setting to <c>config.yml</c>; the options reload, so no restart is needed.</summary>
    /// <param name="requireLocalHost">The new value, or <see langword="null"/> to leave it alone.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    Task<SecuritySettingsResult> UpdateAsync(bool? requireLocalHost, CancellationToken cancellationToken);

    /// <summary>Makes everyone sign in: <c>auth: forms</c> and <c>auth_required: enabled</c>.</summary>
    /// <param name="cancellationToken">Cancels the write.</param>
    Task<SecuritySettingsResult> RequireLoginAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The default <see cref="ISecuritySettingsService"/>. A value the environment owns is refused rather than
/// silently overridden, the way the other settings pages do it.
/// </summary>
public sealed class SecuritySettingsService : ISecuritySettingsService
{
    private const string Section = "server";
    private const string Key = "require_local_host";
    private const string EnvironmentVariable = "APP__SERVER__REQUIRE_LOCAL_HOST";

    private readonly IOptionsMonitor<ServerOptions> _options;
    private readonly IConfigFileWriter _writer;
    private readonly bool _locked;
    private readonly bool _loginLocked;

    /// <summary>Initialises a new instance of the <see cref="SecuritySettingsService"/> class.</summary>
    /// <param name="options">The live options, which already include the environment.</param>
    /// <param name="writer">Writes <c>config.yml</c> and reloads the configuration.</param>
    /// <param name="environment">The process environment, used to find the settings the environment owns.</param>
    public SecuritySettingsService(IOptionsMonitor<ServerOptions> options, IConfigFileWriter writer, IDictionary environment)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(environment);

        _options = options;
        _writer = writer;

        var owned = EnvironmentOverrides.SectionKeys(environment, "SERVER");
        _locked = owned.Contains("requirelocalhost");
        _loginLocked = owned.Contains("auth") || owned.Contains("authrequired");
    }

    /// <inheritdoc />
    public SecuritySettingsResource Current()
    {
        var options = _options.CurrentValue;
        var rule = options.Auth != AuthenticationMethod.Forms ? LoginRule.Off
            : options.AuthRequired == AuthenticationRequired.Enabled ? LoginRule.Everyone
            : LoginRule.LocalNetworkSkips;

        return new SecuritySettingsResource(options.RequireLocalHost, _locked, rule, _loginLocked);
    }

    /// <inheritdoc />
    public async Task<SecuritySettingsResult> RequireLoginAsync(CancellationToken cancellationToken)
    {
        if (_loginLocked)
        {
            return new SecuritySettingsResult(
                false,
                ["The login is set by the environment variable APP__SERVER__AUTH or APP__SERVER__AUTH_REQUIRED and cannot be changed here"]);
        }

        await _writer
            .UpdateSectionAsync(
                Section,
                new Dictionary<string, object?> { ["auth"] = "forms", ["auth_required"] = "enabled" },
                cancellationToken)
            .ConfigureAwait(false);

        return new SecuritySettingsResult(true, []);
    }

    /// <inheritdoc />
    public async Task<SecuritySettingsResult> UpdateAsync(bool? requireLocalHost, CancellationToken cancellationToken)
    {
        if (requireLocalHost is null)
        {
            return new SecuritySettingsResult(true, []);
        }

        if (_locked)
        {
            return new SecuritySettingsResult(
                false,
                [$"requireLocalHost is set by the environment variable {EnvironmentVariable} and cannot be changed here"]);
        }

        await _writer
            .UpdateSectionAsync(
                Section,
                new Dictionary<string, object?> { [Key] = requireLocalHost.Value },
                cancellationToken)
            .ConfigureAwait(false);

        return new SecuritySettingsResult(true, []);
    }
}

/// <summary>
/// The switch on Settings &gt; General &gt; Security: whether, with <c>auth: none</c>, Wondarr answers only a
/// local host name (<c>server.require_local_host</c>). Behind the normal API authorisation; the rules live
/// in <see cref="ISecuritySettingsService"/>.
/// </summary>
[ApiController]
[Route("api/v1/config/security")]
public sealed class SecuritySettingsController : ControllerBase
{
    private readonly ISecuritySettingsService _settings;
    private readonly ICredentialStore _credentials;

    /// <summary>Initialises a new instance of the <see cref="SecuritySettingsController"/> class.</summary>
    /// <param name="settings">Reads and writes the settings.</param>
    /// <param name="credentials">Knows whether there is a login to sign in with.</param>
    public SecuritySettingsController(ISecuritySettingsService settings, ICredentialStore credentials)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(credentials);

        _settings = settings;
        _credentials = credentials;
    }

    /// <summary>Reports whether only local host names are answered and whether the environment owns the setting.</summary>
    [HttpGet]
    [Produces("application/json")]
    public ActionResult<SecuritySettingsResource> GetSettings() => Ok(_settings.Current());

    /// <summary>
    /// Switches the check on or off. The file is written and reloaded, so the next request sees it without a
    /// restart.
    /// </summary>
    /// <param name="resource">The change.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>200 with the settings as they are now stored, or 400 when the environment owns the setting.</returns>
    [HttpPut]
    [ManagesAccess]
    [Consumes("application/json")]
    [Produces("application/json")]
    public async Task<ActionResult<SecuritySettingsResource>> UpdateSettings(
        [FromBody] SecuritySettingsUpdateResource resource,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);

        return Answer(await _settings.UpdateAsync(resource.RequireLocalHost, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Makes everyone sign in, the local network included. Refused while no login exists, because nobody
    /// could then get in.
    /// </summary>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>200 with the settings as they are now stored, or 400 with what is in the way.</returns>
    [HttpPost("require-login")]
    [ManagesAccess]
    [Produces("application/json")]
    public async Task<ActionResult<SecuritySettingsResource>> RequireLogin(CancellationToken cancellationToken) =>
        Answer(await _credentials.IsConfiguredAsync(cancellationToken).ConfigureAwait(false)
            ? await _settings.RequireLoginAsync(cancellationToken).ConfigureAwait(false)
            : new SecuritySettingsResult(false, ["Set a username and password first."]));

    private ActionResult<SecuritySettingsResource> Answer(SecuritySettingsResult result)
    {
        if (!result.Success)
        {
            foreach (var error in result.Errors)
            {
                ModelState.AddModelError("settings", error);
            }

            return ValidationProblem(ModelState);
        }

        return Ok(_settings.Current());
    }
}
