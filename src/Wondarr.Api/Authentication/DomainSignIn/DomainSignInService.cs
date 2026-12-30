using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wondarr.ActiveDirectory;
using Wondarr.Api.Authentication.ProxySignIn;
using Wondarr.Core.Configuration;
using Wondarr.Core.Logging;
using Wondarr.Core.Persistence;

namespace Wondarr.Api.Authentication.DomainSignIn;

/// <summary>How a domain sign-in ended.</summary>
public enum DomainLoginOutcome
{
    /// <summary>The person is in.</summary>
    Success,

    /// <summary>Wrong name or password.</summary>
    Refused,

    /// <summary>The right password of somebody who is not on the list.</summary>
    NotAllowed,

    /// <summary>The password has to be changed first.</summary>
    PasswordExpired,

    /// <summary>Too many wrong passwords for this account.</summary>
    TooMany,

    /// <summary>The domain did not answer.</summary>
    Unavailable,
}

/// <summary>The result of a domain sign-in.</summary>
/// <param name="Outcome">How it ended.</param>
/// <param name="User">The person, on success.</param>
/// <param name="Settings">The settings it was judged by, on success.</param>
/// <param name="RetryAfter">How long to wait, after too many wrong passwords.</param>
public sealed record DomainLoginResult(
    DomainLoginOutcome Outcome,
    DomainUser? User = null,
    DomainSignInSettings? Settings = null,
    TimeSpan? RetryAfter = null);

/// <summary>The settings with the password readable; <see cref="Account"/> is <see langword="null"/> while not connected, or when it cannot be decrypted.</summary>
/// <param name="Settings">The stored settings.</param>
/// <param name="Account">Wondarr's own account.</param>
public sealed record DomainSignInState(DomainSignInSettings Settings, DomainAccount? Account)
{
    /// <summary>Which domain.</summary>
    public DomainTarget Target => new(Settings.Domain ?? string.Empty, Settings.Controller);
}

/// <summary>One line of the settings page's test.</summary>
/// <param name="Name">What was tested: <c>controller</c>, <c>account</c>, <c>allowed</c> or <c>hosts</c>.</param>
/// <param name="Ok">Whether it is as it should be.</param>
/// <param name="Problem">The failure's name, or the names that are missing.</param>
public sealed record DomainCheckItem(string Name, bool Ok, string? Problem);

/// <summary>
/// Connects Wondarr to a domain, decides who of it may come in, and checks from time to time that they still
/// may. The domain itself is behind <see cref="IDomainClient"/>.
/// </summary>
public sealed partial class DomainSignInService : IDisposable
{
    /// <summary>The settings key.</summary>
    public const string SettingKey = "auth.domain";

    /// <summary>The name Wondarr's account gets.</summary>
    public const string ComputerName = "WONDARR";

    /// <summary>How long the domain's word about a person counts.</summary>
    public static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(15);

    /// <summary>How long a session goes on while the domain cannot be asked.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromHours(24);

    private const int MaxHosts = 10;
    private const int MaxAllowed = 100;
    private const int MaxOffered = 100;
    private const int MaxSearchLength = 256;

    // A page sends many requests at once; none waits longer than this for a check another one started.
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan RetryUnavailable = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RetryPasswordChange = TimeSpan.FromHours(6);

    private readonly IServiceScopeFactory _scopes;
    private readonly IOptionsMonitor<ServerOptions> _serverOptions;
    private readonly IDomainClient _client;
    private readonly PasswordAttempts _attempts;
    private readonly IDataProtector _protector;
    private readonly ISecretRegistry _secrets;
    private readonly TimeProvider _time;
    private readonly ILogger<DomainSignInService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, Known> _known = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task>> _checks = new(StringComparer.Ordinal);

    // Wondarr is one process on one database, and a restore restarts it, so the row is read once.
    private volatile DomainSignInState? _state;
    private DateTimeOffset _nextPasswordChange;

    /// <summary>Initialises a new instance of the <see cref="DomainSignInService"/> class.</summary>
    public DomainSignInService(
        IServiceScopeFactory scopes,
        IOptionsMonitor<ServerOptions> serverOptions,
        IDomainClient client,
        PasswordAttempts attempts,
        IDataProtectionProvider protection,
        ISecretRegistry secrets,
        TimeProvider time,
        ILogger<DomainSignInService> logger)
    {
        ArgumentNullException.ThrowIfNull(protection);

        _scopes = scopes;
        _serverOptions = serverOptions;
        _client = client;
        _attempts = attempts;
        _protector = protection.CreateProtector("Wondarr.DomainSignIn");
        _secrets = secrets;
        _time = time;
        _logger = logger;
    }

    /// <summary>Reads the settings.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    public async ValueTask<DomainSignInState> GetAsync(CancellationToken cancellationToken)
    {
        if (_state is { } state)
        {
            return state;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            return _state ?? await LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Whether domain accounts can sign in: connected, somebody is allowed, and everyone has to sign in.</summary>
    /// <param name="state">The settings.</param>
    public bool IsOn(DomainSignInState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        return state.Account is not null && state.Settings.Allowed.Count > 0 && ProxySignInService.IsAvailable(_serverOptions.CurrentValue);
    }

    /// <summary>
    /// Whether Windows sign-in works for a page opened at <paramref name="host"/>. Not while the account still has
    /// the password from the command: whoever has seen that could make a ticket for anybody.
    /// </summary>
    /// <param name="state">The settings.</param>
    /// <param name="host">The host name the browser used.</param>
    public bool HasWindowsSignIn(DomainSignInState state, string host) =>
        IsOn(state) &&
        state.Settings.WindowsSignIn &&
        !state.Settings.PasswordFromCommand &&
        state.Settings.Hosts.Contains(host, StringComparer.OrdinalIgnoreCase);

    /// <summary>Creates Wondarr's account with an admin's login, which is used for this and then forgotten.</summary>
    /// <param name="domain">The domain.</param>
    /// <param name="controller">One controller, or nothing.</param>
    /// <param name="adminName">The admin's name.</param>
    /// <param name="adminPassword">The admin's password.</param>
    /// <param name="hosts">The web addresses.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="DomainSignInException">A value cannot be used.</exception>
    /// <exception cref="DomainException">The domain refused.</exception>
    public async Task<DomainSignInState> JoinAsync(
        string? domain,
        string? controller,
        string? adminName,
        string? adminPassword,
        IReadOnlyList<string>? hosts,
        CancellationToken cancellationToken)
    {
        RequireLoginEverywhere();
        var target = CheckTarget(domain, controller);
        var addresses = CheckHosts(hosts);
        var admin = CheckAdmin(adminName, adminPassword, target.Domain);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await RequireNotConnectedAsync(cancellationToken).ConfigureAwait(false);

            using var hidden = _secrets.Hold(adminPassword);

            // From here on it is finished even if the page is closed, or the account would be left without its password.
            var account = await _client.JoinAsync(target, admin, ComputerName, addresses, CancellationToken.None).ConfigureAwait(false);

            return await ConnectAsync(target, account, addresses, passwordFromCommand: false, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Makes the command an admin can run instead, and remembers what it will create.</summary>
    /// <param name="domain">The domain.</param>
    /// <param name="controller">One controller, or nothing.</param>
    /// <param name="hosts">The web addresses.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="DomainSignInException">A value cannot be used.</exception>
    public async Task<string> MakeCommandAsync(
        string? domain,
        string? controller,
        IReadOnlyList<string>? hosts,
        CancellationToken cancellationToken)
    {
        RequireLoginEverywhere();
        var target = CheckTarget(domain, controller);
        var addresses = CheckHosts(hosts);
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)) + "aZ1-";

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var current = await RequireNotConnectedAsync(cancellationToken).ConfigureAwait(false);
            _secrets.Register(password);
            await StoreAsync(
                current.Settings with
                {
                    Pending = new PendingDomainCommand(target.Domain, target.Controller, ComputerName + "$", _protector.Protect(password), addresses),
                },
                account: null,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        // Every part is checked: names are letters, digits, dots and hyphens, and the password is made here.
        var names = string.Join(',', addresses.Select(host => $"'HTTP/{host}'"));

        return $"New-ADComputer {ComputerName} -Server {target.Controller ?? target.Domain} -KerberosEncryptionType AES256 " +
            $"-ServicePrincipalNames {names} -Description '{DomainClient.Marker}' " +
            $"-AccountPassword (ConvertTo-SecureString '{password}' -AsPlainText -Force)";
    }

    /// <summary>Connects with the account the command made, and changes its password.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="DomainSignInException">There is no command to connect with.</exception>
    /// <exception cref="DomainException">The domain refused.</exception>
    public async Task<DomainSignInState> ConnectWithCommandAsync(CancellationToken cancellationToken)
    {
        RequireLoginEverywhere();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var current = await RequireNotConnectedAsync(cancellationToken).ConfigureAwait(false);

            if (current.Settings.Pending is not { } pending || Unprotect(pending.ProtectedPassword) is not { } password)
            {
                throw new DomainSignInException("command", "Make the command first.");
            }

            var target = new DomainTarget(pending.Domain, pending.Controller);
            var made = new DomainAccount(pending.AccountName, password);

            // Looks before it changes the password: after that the command's one no longer opens a second try.
            await _client.IdentifyAsync(target, made, cancellationToken).ConfigureAwait(false);
            var registered = await _client.GetHostsAsync(target, made, cancellationToken).ConfigureAwait(false);
            await _client.CheckHostsAsync(target, made, pending.Hosts, cancellationToken).ConfigureAwait(false);

            // From here on it is finished even if the page is closed, or the new password would be lost.
            var taken = await _client.TakeOverAsync(target, made, CancellationToken.None).ConfigureAwait(false);

            return await ConnectAsync(
                target,
                taken.Account,
                [.. pending.Hosts.Where(host => registered.Contains(host, StringComparer.OrdinalIgnoreCase))],
                passwordFromCommand: !taken.PasswordChanged,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Saves who may come in and whether browsers may sign in by themselves.</summary>
    /// <param name="allowed">Names of people and groups; one that is saved already may come as its identifier.</param>
    /// <param name="windowsSignIn">The switch.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="DomainSignInException">A name is not exactly one user or security group.</exception>
    /// <exception cref="DomainException">The domain did not answer.</exception>
    public async Task<DomainSignInState> UpdateAsync(IReadOnlyList<string>? allowed, bool windowsSignIn, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var current = await WithIdentityAsync(await RequireConnectedAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            var before = current.Settings.Allowed;
            var after = new List<DomainPrincipal>();

            foreach (var name in (allowed ?? []).Select(value => value?.Trim() ?? string.Empty).Where(value => value.Length > 0))
            {
                var principal = before.FirstOrDefault(entry => entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || entry.Sid == name)
                    ?? await ResolveAsync(current, name, cancellationToken).ConfigureAwait(false);

                if (after.TrueForAll(entry => entry.Sid != principal.Sid))
                {
                    after.Add(principal);
                }
            }

            if (after.Count is 0 or > MaxAllowed)
            {
                throw new DomainSignInException("allowed", after.Count == 0 ? "Add at least one group or user." : $"Add at most {MaxAllowed} groups and users.");
            }

            // A person or group that leaves the list ends every session: whoever may stay signs in again.
            var keepsSessions = before.All(entry => after.Exists(kept => kept.Sid == entry.Sid)) && (windowsSignIn || !current.Settings.WindowsSignIn);

            return await StoreAsync(
                current.Settings with
                {
                    Allowed = after,
                    WindowsSignIn = windowsSignIn,
                    Stamp = keepsSessions ? current.Settings.Stamp : NewStamp(),
                },
                current.Account,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Replaces the web addresses, which needs an admin: an account may not give itself one.</summary>
    /// <param name="adminName">The admin's name.</param>
    /// <param name="adminPassword">The admin's password.</param>
    /// <param name="hosts">The web addresses.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public async Task<DomainSignInState> SetHostsAsync(
        string? adminName,
        string? adminPassword,
        IReadOnlyList<string>? hosts,
        CancellationToken cancellationToken)
    {
        var addresses = CheckHosts(hosts);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var current = await RequireConnectedAsync(cancellationToken).ConfigureAwait(false);
            using var hidden = _secrets.Hold(adminPassword);
            await _client
                .SetHostsAsync(current.Target, CheckAdmin(adminName, adminPassword, current.Target.Domain), current.Settings.AccountName, addresses, CancellationToken.None)
                .ConfigureAwait(false);

            return await StoreAsync(current.Settings with { Hosts = addresses }, current.Account, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Forgets the domain, and with an admin's login deletes the account there too. Every session it started ends.
    /// </summary>
    /// <param name="adminName">The admin's name, or nothing to leave the account behind.</param>
    /// <param name="adminPassword">The admin's password.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public async Task LeaveAsync(string? adminName, string? adminPassword, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var current = _state ?? await LoadAsync(cancellationToken).ConfigureAwait(false);

            if (current.Settings.Domain is null)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(adminName) || !string.IsNullOrEmpty(adminPassword))
            {
                using var hidden = _secrets.Hold(adminPassword);
                await _client
                    .LeaveAsync(current.Target, CheckAdmin(adminName, adminPassword, current.Target.Domain), current.Settings.AccountName, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            await StoreAsync(new DomainSignInSettings { Stamp = NewStamp() }, account: null, cancellationToken).ConfigureAwait(false);
            _known.Clear();
            LogLeft(_logger, current.Settings.Domain);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The groups and users an admin can pick from: groups first, and names that begin with the text first.</summary>
    /// <param name="typed">Part of a name, or nothing for all of them.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public async Task<IReadOnlyList<DomainMatch>> BrowseAsync(string? typed, CancellationToken cancellationToken)
    {
        var state = await RequireConnectedAsync(cancellationToken).ConfigureAwait(false);
        var text = string.IsNullOrWhiteSpace(typed)
            ? string.Empty
            : DomainLoginName.InDomain(typed, state.Settings.ShortDomainName, state.Target.Domain);

        if (text is null or { Length: > MaxSearchLength })
        {
            return [];
        }

        var domainSid = state.Settings.DomainSid.Length > 0
            ? state.Settings.DomainSid
            : (await _client.IdentifyAsync(state.Target, state.Account!, cancellationToken).ConfigureAwait(false)).DomainSid;
        var found = await _client.BrowseAsync(state.Target, state.Account!, text, cancellationToken).ConfigureAwait(false);

        // The same rule as when the list is saved: what belongs to the domain controllers alone is not offered.
        return
        [
            .. found
                .Where(match => Sid.IsIn(match.Sid, domainSid))
                .GroupBy(match => match.Kind)
                .OrderBy(kind => kind.Key == DomainPrincipalKind.Group ? 0 : 1)
                .SelectMany(kind => kind
                    .OrderBy(match => match.Name.StartsWith(text, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(match => match.Name, StringComparer.OrdinalIgnoreCase)
                    .Take(MaxOffered)),
        ];
    }

    /// <summary>Tests the connection the way a sign-in uses it.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    public async Task<IReadOnlyList<DomainCheckItem>> TestAsync(CancellationToken cancellationToken)
    {
        var state = await RequireConnectedAsync(cancellationToken).ConfigureAwait(false);
        var account = state.Account!;

        try
        {
            await _client.IdentifyAsync(state.Target, account, cancellationToken).ConfigureAwait(false);
        }
        catch (DomainException exception)
        {
            LogTestFailed(_logger, exception);
            var away = exception.Failure is DomainFailure.Unreachable or DomainFailure.DomainNotFound or DomainFailure.ClockSkew;

            return away
                ? [new DomainCheckItem("controller", false, exception.Failure.ToString())]
                : [new DomainCheckItem("controller", true, null), new DomainCheckItem("account", false, exception.Failure.ToString())];
        }

        state = await ReplaceCommandPasswordAsync(state, always: true).ConfigureAwait(false);
        account = state.Account ?? account;
        List<DomainCheckItem> items =
        [
            new("controller", true, null),
            state.Settings.PasswordFromCommand ? new("account", false, "CommandPassword") : new("account", true, null),
        ];
        items.Add(await ItemAsync("allowed", async () =>
        {
            var gone = new List<string>();

            foreach (var entry in state.Settings.Allowed)
            {
                var found = await _client.FindAsync(state.Target, account, entry.Sid, cancellationToken).ConfigureAwait(false);

                if (found.Count == 0)
                {
                    gone.Add(entry.Name);
                }
            }

            return state.Settings.Allowed.Count == 0 ? "None" : string.Join(", ", gone);
        }).ConfigureAwait(false));
        items.Add(await ItemAsync("hosts", async () =>
        {
            var registered = await _client.GetHostsAsync(state.Target, account, cancellationToken).ConfigureAwait(false);

            return string.Join(", ", state.Settings.Hosts.Where(host => !registered.Contains(host, StringComparer.OrdinalIgnoreCase)));
        }).ConfigureAwait(false));

        return items;

        async Task<DomainCheckItem> ItemAsync(string name, Func<Task<string>> problem)
        {
            try
            {
                var found = await problem().ConfigureAwait(false);

                return new DomainCheckItem(name, found.Length == 0, found.Length == 0 ? null : found);
            }
            catch (DomainException exception)
            {
                LogTestFailed(_logger, exception);

                return new DomainCheckItem(name, false, exception.Failure.ToString());
            }
        }
    }

    /// <summary>Checks a typed name and password against the domain.</summary>
    /// <param name="typedName">The username as typed.</param>
    /// <param name="password">The password as typed.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    public async Task<DomainLoginResult> LoginAsync(string typedName, string password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(typedName);

        var state = await GetAsync(cancellationToken).ConfigureAwait(false);

        if (!IsOn(state) ||
            string.IsNullOrEmpty(password) ||
            DomainLoginName.InDomain(typedName, state.Settings.ShortDomainName, state.Target.Domain) is not { } name)
        {
            return new DomainLoginResult(DomainLoginOutcome.Refused);
        }

        string? counted = null;

        try
        {
            var account = state.Account!;
            var people = (await _client.FindAsync(state.Target, account, name, cancellationToken).ConfigureAwait(false))
                .Where(principal => principal.Kind == DomainPrincipalKind.User)
                .ToList();

            // Counted by who it is, however the name was typed. A name nobody has is counted too, and answered the
            // same, so the page does not say which names exist.
            var person = people.Count == 1 ? people[0] : null;
            var key = person?.Sid ?? "name:" + name;
            var policy = await _client
                .GetLockoutPolicyAsync(state.Target, account, person?.Sid ?? state.Settings.DomainSid, cancellationToken)
                .ConfigureAwait(false);

            if (_attempts.Take(key, policy) is { } wait)
            {
                LogTooMany(_logger, name);

                return new DomainLoginResult(DomainLoginOutcome.TooMany, RetryAfter: wait);
            }

            counted = key;

            if (person is null)
            {
                return Refuse(name, "unknown");
            }

            var sid = await _client
                .CheckPasswordAsync(state.Target, account, new DomainAccount(person.Name, password), cancellationToken)
                .ConfigureAwait(false);

            if (sid != person.Sid)
            {
                return Refuse(name, "another account answered");
            }

            _attempts.Forgive(key);

            return await AdmitAsync(state, sid, cancellationToken).ConfigureAwait(false);
        }
        catch (DomainException exception)
        {
            switch (exception.Failure)
            {
                case DomainFailure.WrongPassword or DomainFailure.AccountUnavailable:
                    return Refuse(name, exception.Failure.ToString());
                case DomainFailure.PasswordExpired:
                    // Either the password was right or it was not looked at; it was not wrong.
                    _attempts.GiveBack(counted ?? string.Empty);

                    return new DomainLoginResult(DomainLoginOutcome.PasswordExpired);
                default:
                    _attempts.GiveBack(counted ?? string.Empty);
                    LogUnavailable(_logger, exception);

                    return new DomainLoginResult(DomainLoginOutcome.Unavailable);
            }
        }
    }

    /// <summary>Checks the ticket a browser sent for the page at <paramref name="host"/>.</summary>
    /// <param name="ticket">The ticket.</param>
    /// <param name="host">The host name the browser used.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    public async Task<DomainLoginResult> LoginWithTicketAsync(ReadOnlyMemory<byte> ticket, string host, CancellationToken cancellationToken)
    {
        var state = await GetAsync(cancellationToken).ConfigureAwait(false);

        if (!HasWindowsSignIn(state, host))
        {
            return new DomainLoginResult(DomainLoginOutcome.Refused);
        }

        try
        {
            var sid = await _client.CheckTicketAsync(state.Target, state.Account!, ticket, host, cancellationToken).ConfigureAwait(false);

            return await AdmitAsync(state, sid, cancellationToken).ConfigureAwait(false);
        }
        catch (DomainException exception) when (exception.Failure == DomainFailure.TicketRefused)
        {
            LogTicketRefused(_logger, exception.Message);

            return new DomainLoginResult(DomainLoginOutcome.Refused);
        }
        catch (DomainException exception)
        {
            LogUnavailable(_logger, exception);

            return new DomainLoginResult(DomainLoginOutcome.Unavailable);
        }
    }

    /// <summary>
    /// Whether a session may go on. The domain is asked again every <see cref="CheckEvery"/>; while it does not
    /// answer, what it said last counts for <see cref="Grace"/>.
    /// </summary>
    /// <param name="sid">Whose session it is.</param>
    /// <param name="passwordSet">When the password was set that started it.</param>
    /// <param name="stamp">The stamp it started with.</param>
    /// <param name="started">When it started, which is when the domain vouched for it at the latest.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    public async Task<bool> IsSessionValidAsync(
        string sid,
        long passwordSet,
        string stamp,
        DateTimeOffset started,
        CancellationToken cancellationToken)
    {
        var state = await GetAsync(cancellationToken).ConfigureAwait(false);

        if (!IsOn(state) || !string.Equals(stamp, state.Settings.Stamp, StringComparison.Ordinal))
        {
            return false;
        }

        var known = _known.GetValueOrDefault(sid);

        if (_time.GetUtcNow() - (known?.At ?? started) >= CheckEvery)
        {
            var check = StartCheck(state, sid);

            try
            {
                await check.WaitAsync(MaxWait, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // The check goes on by itself; the grace below decides about this request.
            }

            known = _known.GetValueOrDefault(sid);
        }

        if (_time.GetUtcNow() - (known?.At ?? started) >= Grace)
        {
            return false;
        }

        // Nothing heard since the sign-in, which was the domain's word itself.
        return known is null ||
            (known.User is { IsActive: true } user && user.PasswordSet == passwordSet && IsAllowed(state.Settings, user));
    }

    /// <summary>Whether <paramref name="user"/> is on the list, in person or through a group.</summary>
    /// <param name="settings">The settings.</param>
    /// <param name="user">What the directory says about the person.</param>
    public static bool IsAllowed(DomainSignInSettings settings, DomainUser user)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(user);

        return Sid.IsIn(user.Sid, settings.DomainSid) &&
            settings.Allowed.Any(entry => entry.Sid == user.Sid || user.GroupSids.Contains(entry.Sid));
    }

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();

    private static string NewStamp() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    private static DomainTarget CheckTarget(string? domain, string? controller)
    {
        var name = domain?.Trim().TrimEnd('.').ToLowerInvariant();
        var server = string.IsNullOrWhiteSpace(controller) ? null : controller.Trim().TrimEnd('.').ToLowerInvariant();

        if (!DomainNames.IsDnsName(name))
        {
            throw new DomainSignInException("domain", "Enter the full domain name, such as example.lan.");
        }

        if (server is not null && !DomainNames.IsDnsName(server))
        {
            throw new DomainSignInException("controller", "Enter the full name, such as dc1.example.lan. An address does not work.");
        }

        return new DomainTarget(name!, server);
    }

    private static List<string> CheckHosts(IReadOnlyList<string>? hosts)
    {
        var names = (hosts ?? [])
            .Select(host => host?.Trim() ?? string.Empty)
            .Where(host => host.Length > 0)
            .Select(host => Uri.TryCreate(host, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.Host : host)
            .Select(host => host.TrimEnd('.').ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (names.Count is 0 or > MaxHosts)
        {
            throw new DomainSignInException("hosts", names.Count == 0 ? "Add at least one web address." : $"Add at most {MaxHosts} web addresses.");
        }

        return names.Find(host => !DomainNames.IsDnsName(host)) is { } wrong
            ? throw new DomainSignInException("hosts", $"{wrong} is not a full name, such as wondarr.example.lan.")
            : names;
    }

    private static DomainAccount CheckAdmin(string? name, string? password, string domain)
    {
        var typed = name?.Trim() ?? string.Empty;

        // The short name of the domain is not known before the join, so whatever is in front of the backslash goes.
        typed = typed[(typed.IndexOf('\\', StringComparison.Ordinal) + 1)..];

        if (typed.EndsWith("@" + domain, StringComparison.OrdinalIgnoreCase))
        {
            typed = typed[..^(domain.Length + 1)];
        }

        if (typed.Length is 0 or > 256 || typed.Contains('@', StringComparison.Ordinal))
        {
            throw new DomainSignInException("adminUsername", "Enter the admin's name without a domain.");
        }

        return string.IsNullOrEmpty(password)
            ? throw new DomainSignInException("adminPassword", "Enter the admin's password.")
            : new DomainAccount(typed, password);
    }

    private void RequireLoginEverywhere()
    {
        if (!ProxySignInService.IsAvailable(_serverOptions.CurrentValue))
        {
            throw new DomainSignInException("domain", "Require the login everywhere first.");
        }
    }

    private async Task<DomainSignInState> RequireNotConnectedAsync(CancellationToken cancellationToken)
    {
        var current = _state ?? await LoadAsync(cancellationToken).ConfigureAwait(false);

        // One that cannot be decrypted any more counts as gone, or a restored backup could never connect again.
        return current.Account is null
            ? current
            : throw new DomainSignInException("domain", $"Leave {current.Settings.Domain} first.");
    }

    private async Task<DomainSignInState> RequireConnectedAsync(CancellationToken cancellationToken)
    {
        var current = _state ?? await LoadAsync(cancellationToken).ConfigureAwait(false);

        return current.Account is not null
            ? current
            : throw new DomainSignInException("domain", "Connect to a domain first.");
    }

    /// <summary>Fills in which domain it is, where the look right after joining did not work.</summary>
    private async Task<DomainSignInState> WithIdentityAsync(DomainSignInState state, CancellationToken cancellationToken)
    {
        if (state.Settings.DomainSid.Length > 0)
        {
            return state;
        }

        var identity = await _client.IdentifyAsync(state.Target, state.Account!, cancellationToken).ConfigureAwait(false);

        return await StoreAsync(
            state.Settings with { DomainSid = identity.DomainSid, ShortDomainName = identity.ShortDomainName },
            state.Account,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<DomainPrincipal> ResolveAsync(DomainSignInState state, string typed, CancellationToken cancellationToken)
    {
        var name = DomainLoginName.InDomain(typed, state.Settings.ShortDomainName, state.Target.Domain);
        var found = name is null
            ? []
            : await _client.FindAsync(state.Target, state.Account!, name, cancellationToken).ConfigureAwait(false);

        // Groups like Administrators belong to the domain controllers, not to the domain, and mean something else.
        var usable = found.Where(principal => Sid.IsIn(principal.Sid, state.Settings.DomainSid)).ToList();

        return usable.Count switch
        {
            1 => usable[0],
            0 => throw new DomainSignInException("allowed", $"{typed} is not a user or security group of {state.Target.Domain}."),
            _ => throw new DomainSignInException("allowed", $"{typed} fits more than one: {string.Join(", ", usable.Select(principal => principal.Name))}."),
        };
    }

    private async Task<DomainSignInState> ConnectAsync(
        DomainTarget target,
        DomainAccount account,
        IReadOnlyList<string> hosts,
        bool passwordFromCommand,
        CancellationToken cancellationToken)
    {
        DomainIdentity? identity = null;

        try
        {
            identity = await _client.IdentifyAsync(target, account, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // The account exists by now. Without its password it would be of no use to anybody, so it is kept even
            // when this last look fails; the page then shows it as connected, and the test says what is wrong.
            await StoreAsync(
                new DomainSignInSettings
                {
                    Domain = target.Domain,
                    Controller = target.Controller,
                    AccountName = account.Name,
                    ProtectedPassword = _protector.Protect(account.Password),
                    PasswordFromCommand = passwordFromCommand,
                    DomainSid = identity?.DomainSid ?? string.Empty,
                    ShortDomainName = identity?.ShortDomainName ?? string.Empty,
                    Hosts = hosts,
                    Stamp = NewStamp(),
                },
                account,
                CancellationToken.None).ConfigureAwait(false);
        }

        _nextPasswordChange = _time.GetUtcNow() + RetryPasswordChange;
        LogConnected(_logger, target.Domain, account.Name);

        return _state!;
    }

    private DomainLoginResult Refuse(string name, string reason)
    {
        LogRefused(_logger, name, reason);

        return new DomainLoginResult(DomainLoginOutcome.Refused);
    }

    /// <summary>The same question a later check asks, so a ticket, a password and a check can never disagree.</summary>
    private async Task<DomainLoginResult> AdmitAsync(DomainSignInState state, string sid, CancellationToken cancellationToken)
    {
        var user = await _client.GetUserAsync(state.Target, state.Account!, sid, cancellationToken).ConfigureAwait(false);

        if (user is not { IsActive: true })
        {
            return new DomainLoginResult(DomainLoginOutcome.Refused);
        }

        if (!IsAllowed(state.Settings, user))
        {
            LogNotAllowed(_logger, user.Name);

            return new DomainLoginResult(DomainLoginOutcome.NotAllowed);
        }

        _known[sid] = new Known(_time.GetUtcNow(), user);
        LogSignedIn(_logger, state.Settings.ShortDomainName, user.Name);

        return new DomainLoginResult(DomainLoginOutcome.Success, user, state.Settings);
    }

    /// <summary>Asks the domain about a person, once for all the requests that want to know.</summary>
    private Task StartCheck(DomainSignInState state, string sid) =>
        _checks.GetOrAdd(sid, _ => new Lazy<Task>(() => Task.Run(() => CheckAsync(state, sid)))).Value;

    private async Task CheckAsync(DomainSignInState state, string sid)
    {
        var pause = TimeSpan.Zero;

        try
        {
            var user = await _client.GetUserAsync(state.Target, state.Account!, sid, CancellationToken.None).ConfigureAwait(false);
            _known[sid] = new Known(_time.GetUtcNow(), user);
        }
        catch (DomainException exception)
        {
            // Not asked again for a while, or every request would wait for a domain that is away.
            pause = RetryUnavailable;
            LogUnavailable(_logger, exception);
        }

        if (pause == TimeSpan.Zero)
        {
            _checks.TryRemove(sid, out _);
        }
        else
        {
            _ = Task.Delay(pause, _time).ContinueWith(_ => _checks.TryRemove(sid, out Lazy<Task>? _), TaskScheduler.Default);
        }
    }

    /// <summary>Tries again to give the account a password nobody has seen, where the domain did not allow it at first.</summary>
    /// <param name="state">The settings.</param>
    /// <param name="always">Whether somebody asked for it, so it does not wait for its turn.</param>
    /// <returns>The settings afterwards.</returns>
    public async Task<DomainSignInState> ReplaceCommandPasswordAsync(DomainSignInState state, bool always = false)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (!state.Settings.PasswordFromCommand || (!always && _time.GetUtcNow() < _nextPasswordChange))
        {
            return state;
        }

        await _gate.WaitAsync().ConfigureAwait(false);

        try
        {
            if (_state is not { Account: { } account, Settings.PasswordFromCommand: true } current)
            {
                return _state ?? state;
            }

            _nextPasswordChange = _time.GetUtcNow() + RetryPasswordChange;
            var taken = await _client.TakeOverAsync(current.Target, account, CancellationToken.None).ConfigureAwait(false);

            if (taken.PasswordChanged)
            {
                return await StoreAsync(
                    current.Settings with { ProtectedPassword = _protector.Protect(taken.Account.Password), PasswordFromCommand = false },
                    taken.Account,
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (DomainException exception)
        {
            LogUnavailable(_logger, exception);
        }
        finally
        {
            _gate.Release();
        }

        return _state ?? state;
    }

    private async Task<DomainSignInState> LoadAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var settings = await scope.ServiceProvider
            .GetRequiredService<ISettingsRepository>()
            .GetAsync<DomainSignInSettings>(SettingKey, cancellationToken)
            .ConfigureAwait(false) ?? new DomainSignInSettings();
        var password = settings.Domain is null ? null : Unprotect(settings.ProtectedPassword);

        return Remember(settings, password is null ? null : new DomainAccount(settings.AccountName, password));
    }

    private async Task<DomainSignInState> StoreAsync(DomainSignInSettings settings, DomainAccount? account, CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        await scope.ServiceProvider
            .GetRequiredService<ISettingsRepository>()
            .SetAsync(SettingKey, settings, cancellationToken)
            .ConfigureAwait(false);

        return Remember(settings, account);
    }

    private DomainSignInState Remember(DomainSignInSettings settings, DomainAccount? account)
    {
        _secrets.Register(account?.Password);

        var state = new DomainSignInState(settings, account);
        _state = state;

        return state;
    }

    private string? Unprotect(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        try
        {
            return _protector.Unprotect(value);
        }
        catch (CryptographicException exception)
        {
            // A backup restored on another install: its key ring did not come along.
            LogPasswordUnreadable(_logger, exception);

            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Connected to the domain {Domain} as {Account}")]
    private static partial void LogConnected(ILogger logger, string domain, string account);

    [LoggerMessage(Level = LogLevel.Information, Message = "Left the domain {Domain}")]
    private static partial void LogLeft(ILogger logger, string domain);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Domain}\\{User} signed in")]
    private static partial void LogSignedIn(ILogger logger, string domain, string user);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused the domain sign-in of {User}: {Reason}")]
    private static partial void LogRefused(ILogger logger, string user, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{User} has a domain account but is not on the allowed list")]
    private static partial void LogNotAllowed(ILogger logger, string user);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused the domain sign-in of {User}: too many wrong passwords")]
    private static partial void LogTooMany(ILogger logger, string user);

    [LoggerMessage(Level = LogLevel.Information, Message = "Refused a browser's ticket: {Reason}")]
    private static partial void LogTicketRefused(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The domain could not be asked")]
    private static partial void LogUnavailable(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The domain test failed")]
    private static partial void LogTestFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "The password of Wondarr's domain account cannot be decrypted, so domain sign-in is off until Wondarr connects again")]
    private static partial void LogPasswordUnreadable(ILogger logger, Exception exception);

    /// <summary>What the domain said last about a person, and when; no user means the account is gone.</summary>
    private sealed record Known(DateTimeOffset At, DomainUser? User);
}
