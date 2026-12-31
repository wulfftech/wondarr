using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wondarr.Core.Authentication;
using Wondarr.Core.Configuration;
using Wondarr.Core.Domain;
using Wondarr.Core.Logging;
using Wondarr.Core.Persistence;

namespace Wondarr.Api.Authentication.ProxySignIn;

/// <summary>
/// Decides whether a request carries a name the proxy vouches for, and keeps the settings behind it. The name
/// counts only beside the proxy key, so nothing else that can reach the port, another container or another site
/// on the same proxy, can use the header.
/// </summary>
public sealed partial class ProxySignInService : IDisposable
{
    /// <summary>The settings key.</summary>
    public const string SettingKey = "auth.proxy";

    /// <summary>The header the proxy adds its key in.</summary>
    public const string KeyHeader = "X-Wondarr-Proxy-Key";

    private const int KeyBytes = 32;
    private const int MaxNameLength = 256;
    private const int MaxUsers = 200;

    // Headers that mean something else, or that a browser or the proxy sets for its own use.
    private static readonly string[] ReservedHeaders =
    [
        KeyHeader,
        WebSessionAuthenticationHandler.HeaderName,
        "X-Api-Key",
        "Authorization",
        "Cookie",
        "Host",
        "Origin",
        "Referer",
        "User-Agent",
        "Accept",
        "Connection",
        "Content-Length",
        "Content-Type",
        "Transfer-Encoding",
    ];

    private readonly IServiceScopeFactory _scopes;
    private readonly IOptionsMonitor<ServerOptions> _serverOptions;
    private readonly IDataProtector _protector;
    private readonly ISecretRegistry _secrets;
    private readonly ILogger<ProxySignInService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Wondarr is one process on one database, and a restore restarts it, so the row is read once.
    private volatile ProxySignInState? _state;

    // The key and header the browser's check last passed with; switching on needs a pass for the same pair.
    private volatile string? _checked;

    /// <summary>Initialises a new instance of the <see cref="ProxySignInService"/> class.</summary>
    public ProxySignInService(
        IServiceScopeFactory scopes,
        IOptionsMonitor<ServerOptions> serverOptions,
        IDataProtectionProvider protection,
        ISecretRegistry secrets,
        ILogger<ProxySignInService> logger)
    {
        ArgumentNullException.ThrowIfNull(protection);

        _scopes = scopes;
        _serverOptions = serverOptions;
        _protector = protection.CreateProtector("Wondarr.ProxySignIn");
        _secrets = secrets;
        _logger = logger;
    }

    /// <summary>The settings if a request has already read them, for a caller that cannot wait.</summary>
    public ProxySignInState? Loaded => _state;

    /// <summary>
    /// Whether sign-in beside the stored login means anything: every caller has to sign in. With the
    /// local-network bypass, or no login at all, an allowed list would keep nobody out.
    /// </summary>
    /// <param name="options">The server options in force.</param>
    public static bool IsAvailable(ServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        return options.Auth == AuthenticationMethod.Forms && options.AuthRequired == AuthenticationRequired.Enabled;
    }

    /// <summary>Reads the settings.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    public async ValueTask<ProxySignInState> GetAsync(CancellationToken cancellationToken)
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

    /// <summary>Reads the settings for the settings page, making the key when there is none to show.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    public async Task<ProxySignInState> GetWithKeyAsync(CancellationToken cancellationToken)
    {
        var state = await GetAsync(cancellationToken).ConfigureAwait(false);

        return state.Key is null ? await ReplaceKeyAsync(onlyIfMissing: true, cancellationToken).ConfigureAwait(false) : state;
    }

    /// <summary>Makes a new key. The old one, and every session it started, ends.</summary>
    /// <param name="cancellationToken">Cancels the write.</param>
    public Task<ProxySignInState> NewKeyAsync(CancellationToken cancellationToken) =>
        ReplaceKeyAsync(onlyIfMissing: false, cancellationToken);

    /// <summary>Saves the switch, the header and the allowed users.</summary>
    /// <param name="enabled">Whether the proxy's word is taken.</param>
    /// <param name="userHeader">The header the name comes in.</param>
    /// <param name="allowedUsers">Who may come in.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <exception cref="ProxySignInException">A value is not usable.</exception>
    public async Task<ProxySignInState> UpdateAsync(
        bool enabled,
        string? userHeader,
        IReadOnlyList<AllowedProxyUser>? allowedUsers,
        CancellationToken cancellationToken)
    {
        var header = CheckHeader(userHeader);
        var users = CheckUsers(allowedUsers);

        if (enabled && users.Count == 0)
        {
            throw new ProxySignInException("allowedUsers", "Add at least one user.");
        }

        if (enabled && !IsAvailable(_serverOptions.CurrentValue))
        {
            throw new ProxySignInException("enabled", "Require the login everywhere first.");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var current = _state ?? await LoadAsync(cancellationToken).ConfigureAwait(false);
            var before = current.Settings;
            var headerChanged = !string.Equals(before.UserHeader, header, StringComparison.OrdinalIgnoreCase);

            if (enabled && (!before.Enabled || headerChanged) && !HasPassed(current.Key, header))
            {
                throw new ProxySignInException("enabled", "Test the proxy first.");
            }

            // Without a new stamp, putting a person back on the list would bring an old cookie back to life.
            // The people who stay are signed in again by the proxy without noticing.
            var keepsSessions = enabled &&
                before.Stamp.Length > 0 &&
                !headerChanged &&
                before.AllowedUsers.All(user => users.Exists(kept => IsSame(kept, user.Name)));

            var after = before with
            {
                Enabled = enabled,
                UserHeader = header,
                AllowedUsers = users,
                Stamp = keepsSessions ? before.Stamp : NewStamp(),
            };

            var state = await StoreAsync(after, current.Key, cancellationToken).ConfigureAwait(false);
            await NoteLevelsAsync(after, cancellationToken).ConfigureAwait(false);

            return state;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Deletes a user the proxy names, and takes them off the list as well: they would be back at their next click
    /// otherwise.
    /// </summary>
    /// <param name="account">The user.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <exception cref="AccountException">The last Admin would be gone.</exception>
    public async Task<bool> DeleteUserAsync(Account account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var current = _state ?? await LoadAsync(cancellationToken).ConfigureAwait(false);
            var after = current.Settings with
            {
                AllowedUsers = [.. current.Settings.AllowedUsers.Where(entry => !IsSame(entry, account.ProxyName))],
            };

            await using var scope = _scopes.CreateAsyncScope();
            var settings = scope.ServiceProvider.GetRequiredService<ISettingsRepository>();
            var deleted = await scope.ServiceProvider
                .GetRequiredService<IAccountService>()
                .DeleteAsync(account.Id, () => settings.SetAsync(SettingKey, after, cancellationToken), cancellationToken)
                .ConfigureAwait(false);

            if (deleted)
            {
                Remember(after, current.Key);
            }

            return deleted;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The level the list gives <paramref name="name"/>, or <see langword="null"/> when they are not on it.</summary>
    /// <param name="settings">The settings.</param>
    /// <param name="name">The name the proxy sends.</param>
    public static AccessLevel? ListedAccess(ProxySignInSettings settings, string name)
    {
        ArgumentNullException.ThrowIfNull(settings);

        return settings.AllowedUsers.FirstOrDefault(entry => IsSame(entry, name))?.Access;
    }

    /// <summary>
    /// What the proxy did with a request the settings page sent through it carrying a made-up name.
    /// </summary>
    /// <param name="request">The request as it arrived.</param>
    /// <param name="userHeader">The header the name is expected in.</param>
    /// <param name="madeUpName">The name the page put there itself.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="ProxySignInException">The header cannot be used.</exception>
    public async Task<ProxyCheckResult> CheckAsync(
        HttpRequest request,
        string? userHeader,
        string? madeUpName,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var header = CheckHeader(userHeader);

        if (string.IsNullOrWhiteSpace(madeUpName) || madeUpName.Length < 16)
        {
            throw new ProxySignInException("probe", "Send a made-up name of at least 16 characters.");
        }

        var state = await GetAsync(cancellationToken).ConfigureAwait(false);

        if (!HasKey(request, state))
        {
            return new ProxyCheckResult(false, ProxyHeaderVerdict.Unknown, null);
        }

        var values = request.Headers[header];

        if (values.Any(value => value is not null && value.Contains(madeUpName, StringComparison.OrdinalIgnoreCase)))
        {
            return new ProxyCheckResult(true, ProxyHeaderVerdict.NotOverwritten, null);
        }

        if (ReadName(request, header) is not { } name)
        {
            return new ProxyCheckResult(true, ProxyHeaderVerdict.Missing, null);
        }

        _checked = Pair(state.Key!, header);

        return new ProxyCheckResult(true, ProxyHeaderVerdict.Received, name);
    }

    /// <summary>
    /// The allowed person the proxy names on this request, or <see langword="null"/>. Everything has to hold:
    /// the feature is on and available, the key is right, and there is exactly one name and it is on the list.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="state">The settings.</param>
    public string? AllowedUser(HttpRequest request, ProxySignInState state)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(state);

        if (!IsOn(state) || !HasKey(request, state) || ReadName(request, state.Settings.UserHeader) is not { } name)
        {
            return null;
        }

        if (ListedAccess(state.Settings, name) is not null)
        {
            return name;
        }

        LogRefused(_logger, name);

        return null;
    }

    /// <summary>
    /// Whether a session the proxy started for <paramref name="name"/> may go on: its stamp is current, the
    /// person is still allowed, and the proxy does not name somebody else on this very request.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="state">The settings.</param>
    /// <param name="name">Whose session it is.</param>
    /// <param name="stamp">The stamp it started with.</param>
    public bool IsSessionValid(HttpRequest request, ProxySignInState state, string? name, string? stamp)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(state);

        if (name is null ||
            !IsOn(state) ||
            !string.Equals(stamp, state.Settings.Stamp, StringComparison.Ordinal) ||
            ListedAccess(state.Settings, name) is null)
        {
            return false;
        }

        // A path the proxy lets through without a sign-in carries no name; that ends nothing.
        return !HasKey(request, state) ||
            ReadName(request, state.Settings.UserHeader) is not { } named ||
            string.Equals(named, name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether the request came through the proxy: it carries the key.</summary>
    /// <param name="request">The request.</param>
    /// <param name="state">The settings.</param>
    public static bool HasKey(HttpRequest request, ProxySignInState state)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(state);

        var sent = request.Headers[KeyHeader];

        return state.Key is not null &&
            sent.Count == 1 &&
            sent[0] is { } value &&
            CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(state.Key), Encoding.UTF8.GetBytes(value));
    }

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();

    /// <summary>The one name in the header. A repeated header, or a list, is nobody: the proxy sends one name.</summary>
    private static string? ReadName(HttpRequest request, string header)
    {
        var values = request.Headers[header];

        if (values.Count != 1 || values[0]?.Trim() is not { Length: > 0 and <= MaxNameLength } name)
        {
            return null;
        }

        return name.Contains(',', StringComparison.Ordinal) || name.Any(char.IsControl) ? null : name;
    }

    private static bool IsSame(AllowedProxyUser entry, string? name) => string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase);

    private static string CheckHeader(string? value)
    {
        var header = value?.Trim() ?? string.Empty;

        if (header.Length is 0 or > 64 || !header.All(character => char.IsAsciiLetterOrDigit(character) || character == '-'))
        {
            throw new ProxySignInException("userHeader", "Use letters, digits and hyphens.");
        }

        if (ReservedHeaders.Contains(header, StringComparer.OrdinalIgnoreCase) ||
            header.StartsWith("Sec-", StringComparison.OrdinalIgnoreCase) ||
            header.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase))
        {
            throw new ProxySignInException("userHeader", $"{header} cannot carry the user's name.");
        }

        return header;
    }

    private static List<AllowedProxyUser> CheckUsers(IReadOnlyList<AllowedProxyUser>? values)
    {
        var users = (values ?? [])
            .Select(entry => entry with { Name = entry.Name.Trim() })
            .Where(entry => entry.Name.Length > 0)
            .DistinctBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (users.Count > MaxUsers)
        {
            throw new ProxySignInException("allowedUsers", $"Add at most {MaxUsers} users.");
        }

        if (users.Find(entry => !Enum.IsDefined(entry.Access)) is { } unknown)
        {
            throw new ProxySignInException("allowedUsers", $"{unknown.Name} needs a level: read, manage or admin.");
        }

        var wrong = users.Find(entry =>
            entry.Name.Length > MaxNameLength || entry.Name.Contains(',', StringComparison.Ordinal) || entry.Name.Any(char.IsControl));

        return wrong is null
            ? users
            : throw new ProxySignInException("allowedUsers", $"{wrong.Name} is not one user name.");
    }

    private static string NewStamp() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    private static string Pair(string key, string header) => $"{key}\n{header.ToUpperInvariant()}";

    private bool HasPassed(string? key, string header) =>
        key is not null && string.Equals(_checked, Pair(key, header), StringComparison.Ordinal);

    private bool IsOn(ProxySignInState state) => state.Settings.Enabled && IsAvailable(_serverOptions.CurrentValue);

    private async Task<ProxySignInState> ReplaceKeyAsync(bool onlyIfMissing, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var current = _state ?? await LoadAsync(cancellationToken).ConfigureAwait(false);

            if (onlyIfMissing && current.Key is not null)
            {
                return current;
            }

            var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(KeyBytes));

            return await StoreAsync(
                current.Settings with { ProtectedKey = _protector.Protect(key), Stamp = NewStamp() },
                key,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Keeps the level the users page shows in step with the list. What counts is read from the list itself.</summary>
    private async Task NoteLevelsAsync(ProxySignInSettings settings, CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var accounts = scope.ServiceProvider.GetRequiredService<IAccountService>();

        foreach (var account in (await accounts.ListAsync(cancellationToken).ConfigureAwait(false)).Where(row => row.ProxyName is not null))
        {
            await accounts
                .SetListedAccessAsync(account.Id, ListedAccess(settings, account.ProxyName!), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<ProxySignInState> LoadAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var settings = await scope.ServiceProvider
            .GetRequiredService<ISettingsRepository>()
            .GetAsync<ProxySignInSettings>(SettingKey, cancellationToken)
            .ConfigureAwait(false) ?? new ProxySignInSettings();

        return Remember(settings, Unprotect(settings.ProtectedKey));
    }

    private async Task<ProxySignInState> StoreAsync(ProxySignInSettings settings, string? key, CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        await scope.ServiceProvider
            .GetRequiredService<ISettingsRepository>()
            .SetAsync(SettingKey, settings, cancellationToken)
            .ConfigureAwait(false);

        return Remember(settings, key);
    }

    private ProxySignInState Remember(ProxySignInSettings settings, string? key)
    {
        _secrets.Register(key);

        var state = new ProxySignInState(settings, key);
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
            // A backup restored on another install: its key ring did not come along. No key means no sign-in.
            LogKeyUnreadable(_logger, exception);

            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The proxy named {User}, who is not an allowed user")]
    private static partial void LogRefused(ILogger logger, string user);

    [LoggerMessage(Level = LogLevel.Error, Message = "The proxy key cannot be decrypted, so proxy sign-in is off until a new key is made")]
    private static partial void LogKeyUnreadable(ILogger logger, Exception exception);
}

/// <summary>What became of the user header.</summary>
public enum ProxyHeaderVerdict
{
    /// <summary>Not judged, because the key did not come along.</summary>
    Unknown,

    /// <summary>The proxy sent a name of its own.</summary>
    Received,

    /// <summary>The proxy sent no name.</summary>
    Missing,

    /// <summary>The name the browser made up came through.</summary>
    NotOverwritten,
}

/// <summary>The result of a proxy check.</summary>
/// <param name="KeyReceived">Whether the key arrived.</param>
/// <param name="UserHeader">What became of the user header.</param>
/// <param name="User">The name the proxy sent.</param>
public sealed record ProxyCheckResult(bool KeyReceived, ProxyHeaderVerdict UserHeader, string? User);
