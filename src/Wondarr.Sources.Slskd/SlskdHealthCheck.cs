using Wondarr.Core.HealthCheck;
using Microsoft.Extensions.Options;

namespace Wondarr.Sources.Slskd;

/// <summary>
/// Reports the bundled slskd as healthy while it is running and, without credentials, whatever the
/// Soulseek login state is. With credentials, a logged-out slskd is a warning after
/// <see cref="SlskdHost.LoggedOutGrace"/> and an error after <see cref="ErrorAfter"/>.
/// </summary>
public sealed class SlskdHealthCheck : IHealthCheck
{
    /// <summary>Name this check reports its results under.</summary>
    public const string CheckName = "slskd";

    /// <summary>How long slskd may stay logged out, with credentials set, before health turns to an error.</summary>
    public static readonly TimeSpan ErrorAfter = TimeSpan.FromMinutes(15);

    private readonly SlskdStatus _status;
    private readonly IOptionsMonitor<SoulseekOptions> _options;
    private readonly TimeProvider _timeProvider;

    /// <summary>Initialises a new instance of the <see cref="SlskdHealthCheck"/> class.</summary>
    public SlskdHealthCheck(SlskdStatus status, IOptionsMonitor<SoulseekOptions> options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _status = status;
        _options = options;
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public string Name => CheckName;

    /// <inheritdoc />
    public Task<HealthCheck> CheckAsync(CancellationToken cancellationToken)
    {
        var snapshot = _status.Current;

        return Task.FromResult(Evaluate(snapshot, _options.CurrentValue));
    }

    private HealthCheck Evaluate(SlskdStatusSnapshot snapshot, SoulseekOptions options) =>
        snapshot.State switch
        {
            SlskdState.Disabled => Result(HealthCheckResult.Notice, "slskd is disabled"),
            SlskdState.External => External(snapshot, options),
            SlskdState.BinaryMissing => Result(
                HealthCheckResult.Warning,
                snapshot.LastError ?? $"slskd binary not found at {options.BinaryPath}; the Soulseek source is unavailable"),
            SlskdState.NotConfigured => Result(HealthCheckResult.Notice, "slskd has not been started yet"),
            SlskdState.Starting => Result(HealthCheckResult.Notice, "slskd is starting"),
            SlskdState.Restarting => Result(HealthCheckResult.Notice, "slskd is restarting"),
            SlskdState.Stopped => Result(HealthCheckResult.Notice, "slskd is stopped"),
            SlskdState.Crashed => Result(
                HealthCheckResult.Error,
                snapshot.LastError is null ? "slskd is not running" : $"slskd is not running: {snapshot.LastError}"),
            SlskdState.Running when snapshot.IsReachable => Running(snapshot, options),
            SlskdState.Running => Result(
                HealthCheckResult.Error,
                snapshot.LastError is null
                    ? "slskd is running but not reachable"
                    : $"slskd is running but not reachable: {snapshot.LastError}"),
            _ => Result(HealthCheckResult.Error, "slskd is in an unknown state"),
        };

    /// <summary>
    /// The user's own slskd: healthy while it answers and is logged in. The snapshot's
    /// <c>LastError</c> says why it is not — never the API key, never the full URL.
    /// </summary>
    private static HealthCheck External(SlskdStatusSnapshot snapshot, SoulseekOptions options) =>
        !snapshot.IsReachable
            ? Result(HealthCheckResult.Error, snapshot.LastError ?? "slskd is not reachable")
            : !snapshot.IsLoggedIn
                ? Result(HealthCheckResult.Error, "slskd is not logged in to Soulseek")
                : Result(
                    HealthCheckResult.Ok,
                    $"External slskd {Version(snapshot)} at {SlskdExternalMonitor.ExternalHost(options)}, "
                    + $"logged in as {snapshot.SoulseekUsername ?? "(unknown)"}");

    /// <summary>
    /// A login problem slskd's log reported is an error the user has to act on: slskd's API shows
    /// both of them as a plain "logged out", and it never retries a duplicate-login kick by itself.
    /// </summary>
    private HealthCheck Running(SlskdStatusSnapshot snapshot, SoulseekOptions options) =>
        snapshot.LoginProblem switch
        {
            SlskdLoginProblem.InvalidCredentials => Result(
                HealthCheckResult.Error,
                $"Soulseek rejected the login for {Username(snapshot, options)}: invalid username or password"),
            SlskdLoginProblem.DuplicateLogin => Result(
                HealthCheckResult.Error,
                $"Soulseek disconnected: another client logged in as {Username(snapshot, options)}. "
                + "Use a dedicated Soulseek account for Wondarr."),
            _ => LoggedOut(snapshot, options)
                ?? Result(HealthCheckResult.Ok, $"slskd {Version(snapshot)} running; {Soulseek(snapshot, options)}"),
        };

    /// <summary>
    /// A bundled slskd that stays logged out with credentials set: fine inside the grace, a warning
    /// until <see cref="ErrorAfter"/>, an error after. <see langword="null"/> when it does not apply.
    /// </summary>
    private HealthCheck? LoggedOut(SlskdStatusSnapshot snapshot, SoulseekOptions options)
    {
        if (!options.HasCredentials || snapshot.IsLoggedIn || snapshot.LoggedOutSince is not { } since)
        {
            return null;
        }

        var age = _timeProvider.GetUtcNow() - since;

        if (age < SlskdHost.LoggedOutGrace)
        {
            return null;
        }

        var duration = age.TotalMinutes >= 120
            ? $"{(int)age.TotalHours} h"
            : $"{(int)age.TotalMinutes} min";

        return Result(
            age < ErrorAfter ? HealthCheckResult.Warning : HealthCheckResult.Error,
            $"Soulseek logged out for {duration}");
    }

    /// <summary>The account the error messages name: what slskd reports, else what is configured.</summary>
    private static string Username(SlskdStatusSnapshot snapshot, SoulseekOptions options) =>
        !string.IsNullOrWhiteSpace(snapshot.SoulseekUsername)
            ? snapshot.SoulseekUsername
            : options.Username ?? "(unknown)";

    private static string Version(SlskdStatusSnapshot snapshot) =>
        string.IsNullOrWhiteSpace(snapshot.Version) ? "(version unknown)" : snapshot.Version;

    /// <summary>
    /// "Not configured" and "logged out" look the same to slskd, so the credentials in the settings
    /// decide which one the user is told about.
    /// </summary>
    private static string Soulseek(SlskdStatusSnapshot snapshot, SoulseekOptions options)
    {
        if (!options.HasCredentials)
        {
            return "Soulseek: not configured";
        }

        if (!snapshot.IsLoggedIn)
        {
            return "Soulseek: logged out";
        }

        var username = snapshot.SoulseekUsername ?? options.Username;

        return string.IsNullOrWhiteSpace(username) ? "Soulseek: logged in" : $"Soulseek: logged in as {username}";
    }

    private static HealthCheck Result(HealthCheckResult type, string message) =>
        new(CheckName, type, message, null);
}
