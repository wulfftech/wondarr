using Wondarr.Core.Logging;
using Wondarr.Core.Notifications;
using Wondarr.Core.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Wondarr.Core.MediaServers;

/// <summary>Where one Wondarr library lives on the Jellyfin server. A blank path means the same path.</summary>
/// <param name="LibraryId">The Wondarr library.</param>
/// <param name="Path">The library root as Jellyfin sees it.</param>
public sealed record LibraryPathMapping(long LibraryId, string Path);

/// <summary>The Jellyfin connection as stored.</summary>
public sealed record JellyfinSettings
{
    /// <summary>Gets the server URL, as normalised on save.</summary>
    public string Url { get; init; } = string.Empty;

    /// <summary>Gets the API key. A secret: never logged and never returned by the API.</summary>
    public string ApiKey { get; init; } = string.Empty;

    /// <summary>Gets the library roots as Jellyfin sees them, one per Wondarr library that differs.</summary>
    public IReadOnlyList<LibraryPathMapping> Paths { get; init; } = [];
}

/// <summary>The Navidrome connection as stored.</summary>
public sealed record NavidromeSettings
{
    /// <summary>Gets the server URL, as normalised on save.</summary>
    public string Url { get; init; } = string.Empty;

    /// <summary>Gets the user name.</summary>
    public string Username { get; init; } = string.Empty;

    /// <summary>Gets the password. A secret: never logged and never returned by the API.</summary>
    public string Password { get; init; } = string.Empty;
}

/// <summary>The autopulse connection as stored.</summary>
public sealed record AutopulseSettings
{
    /// <summary>The trigger name used when none is entered.</summary>
    public const string DefaultTrigger = "wondarr";

    /// <summary>Gets the autopulse URL, as normalised on save.</summary>
    public string Url { get; init; } = string.Empty;

    /// <summary>Gets the user name, or blank when autopulse has authentication off.</summary>
    public string Username { get; init; } = string.Empty;

    /// <summary>Gets the password. A secret: never logged and never returned by the API. May be empty.</summary>
    public string Password { get; init; } = string.Empty;

    /// <summary>Gets the name of the <c>manual</c> trigger in autopulse's configuration.</summary>
    public string Trigger { get; init; } = DefaultTrigger;

    /// <summary>Gets the library roots as autopulse should be told them, one per Wondarr library that differs.</summary>
    public IReadOnlyList<LibraryPathMapping> Paths { get; init; } = [];
}

/// <summary>Everything stored under the <c>media_servers</c> setting: at most one of each server.</summary>
public sealed record MediaServerSettings
{
    /// <summary>Gets the Jellyfin connection, or <see langword="null"/> when there is none.</summary>
    public JellyfinSettings? Jellyfin { get; init; }

    /// <summary>Gets the Navidrome connection, or <see langword="null"/> when there is none.</summary>
    public NavidromeSettings? Navidrome { get; init; }

    /// <summary>Gets the autopulse connection, or <see langword="null"/> when there is none.</summary>
    public AutopulseSettings? Autopulse { get; init; }
}

/// <summary>What a request carries for Jellyfin. The key may be <see cref="NotificationSecrets.Mask"/>.</summary>
/// <param name="Url">The server URL.</param>
/// <param name="ApiKey">The API key, or the mask for the stored one.</param>
/// <param name="Paths">The library roots as Jellyfin sees them.</param>
public sealed record JellyfinInput(string? Url, string? ApiKey, IReadOnlyList<LibraryPathMapping>? Paths);

/// <summary>What a request carries for Navidrome. The password may be <see cref="NotificationSecrets.Mask"/>.</summary>
/// <param name="Url">The server URL.</param>
/// <param name="Username">The user name.</param>
/// <param name="Password">The password, or the mask for the stored one.</param>
public sealed record NavidromeInput(string? Url, string? Username, string? Password);

/// <summary>What a request carries for autopulse. The password may be <see cref="NotificationSecrets.Mask"/>.</summary>
/// <param name="Url">The autopulse URL.</param>
/// <param name="Username">The user name, or blank when authentication is off.</param>
/// <param name="Password">The password, or the mask for the stored one. May be empty.</param>
/// <param name="Trigger">The <c>manual</c> trigger's name, or blank for the default.</param>
/// <param name="Paths">The library roots as autopulse should be told them.</param>
public sealed record AutopulseInput(
    string? Url,
    string? Username,
    string? Password,
    string? Trigger,
    IReadOnlyList<LibraryPathMapping>? Paths);

/// <summary>What the UI is told about Jellyfin. The key is the mask.</summary>
/// <param name="Configured">Whether a connection is stored.</param>
/// <param name="Url">The server URL.</param>
/// <param name="ApiKey">The mask when a key is stored, otherwise <see langword="null"/>.</param>
/// <param name="Paths">The library roots as Jellyfin sees them.</param>
public sealed record JellyfinState(
    bool Configured,
    string? Url,
    string? ApiKey,
    IReadOnlyList<LibraryPathMapping> Paths);

/// <summary>What the UI is told about Navidrome. The password is the mask.</summary>
/// <param name="Configured">Whether a connection is stored.</param>
/// <param name="Url">The server URL.</param>
/// <param name="Username">The user name.</param>
/// <param name="Password">The mask when a password is stored, otherwise <see langword="null"/>.</param>
public sealed record NavidromeState(bool Configured, string? Url, string? Username, string? Password);

/// <summary>What the UI is told about autopulse. The password is the mask.</summary>
/// <param name="Configured">Whether a connection is stored.</param>
/// <param name="Url">The autopulse URL.</param>
/// <param name="Username">The user name.</param>
/// <param name="Password">The mask when a password is stored, otherwise <see langword="null"/>.</param>
/// <param name="Trigger">The <c>manual</c> trigger's name.</param>
/// <param name="Paths">The library roots as autopulse should be told them.</param>
public sealed record AutopulseState(
    bool Configured,
    string? Url,
    string? Username,
    string? Password,
    string? Trigger,
    IReadOnlyList<LibraryPathMapping> Paths);

/// <summary>A Wondarr library whose root is inside none of the folders the Jellyfin server reads.</summary>
/// <param name="LibraryId">The Wondarr library.</param>
/// <param name="Name">Its name.</param>
/// <param name="Path">Its root as Jellyfin would be asked for it.</param>
public sealed record UnmatchedLibrary(long LibraryId, string Name, string Path);

/// <summary>The outcome of a connection test. A failure is reported here, never thrown.</summary>
/// <param name="Ok">Whether the server answered and the account may do what Wondarr needs.</param>
/// <param name="ServerName">The server's name, when it answered.</param>
/// <param name="Version">The server's version, when it answered.</param>
/// <param name="Error">Why not, in words that carry no secret.</param>
/// <param name="UnmatchedLibraries">Jellyfin only: the libraries no Jellyfin folder contains.</param>
public sealed record MediaServerTestResult(
    bool Ok,
    string? ServerName,
    string? Version,
    string? Error,
    IReadOnlyList<UnmatchedLibrary> UnmatchedLibraries);

/// <summary>The Jellyfin server and how to call it, for the scan task.</summary>
/// <param name="Server">The server URL.</param>
/// <param name="ApiKey">The API key.</param>
/// <param name="Paths">The library roots as Jellyfin sees them, by Wondarr library id.</param>
public sealed record JellyfinContext(Uri Server, string ApiKey, IReadOnlyDictionary<long, string> Paths);

/// <summary>The autopulse instance and how to call it, for the scan task.</summary>
/// <param name="Connection">The instance, login and trigger.</param>
/// <param name="Paths">The library roots as autopulse should be told them, by Wondarr library id.</param>
public sealed record AutopulseContext(AutopulseConnection Connection, IReadOnlyDictionary<long, string> Paths);

/// <summary>Remembers the Jellyfin, Navidrome and autopulse connections, and hands out what the scan task needs.</summary>
public interface IMediaServerConnectionService
{
    /// <summary>Reads the Jellyfin connection, with the key masked.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<JellyfinState> GetJellyfinAsync(CancellationToken cancellationToken);

    /// <summary>Saves the Jellyfin connection without asking the server: saving does not need it to be up.</summary>
    /// <param name="input">The fields to store.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <exception cref="NotificationValidationException">A field is not acceptable.</exception>
    /// <exception cref="SecretReentryException">The mask was sent for another address than the stored key's.</exception>
    Task<JellyfinState> SaveJellyfinAsync(JellyfinInput input, CancellationToken cancellationToken);

    /// <summary>Forgets the Jellyfin connection.</summary>
    /// <param name="cancellationToken">Cancels the write.</param>
    Task RemoveJellyfinAsync(CancellationToken cancellationToken);

    /// <summary>Tests the connection a request describes, whether or not it is saved.</summary>
    /// <param name="input">The fields to test.</param>
    /// <param name="cancellationToken">Cancels the test.</param>
    /// <exception cref="NotificationValidationException">A field is not acceptable.</exception>
    /// <exception cref="SecretReentryException">The mask was sent for another address than the stored key's.</exception>
    Task<MediaServerTestResult> TestJellyfinAsync(JellyfinInput input, CancellationToken cancellationToken);

    /// <summary>Reads the Navidrome connection, with the password masked.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<NavidromeState> GetNavidromeAsync(CancellationToken cancellationToken);

    /// <summary>Saves the Navidrome connection without asking the server.</summary>
    /// <param name="input">The fields to store.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <exception cref="NotificationValidationException">A field is not acceptable.</exception>
    /// <exception cref="SecretReentryException">The mask was sent for another address than the stored password's.</exception>
    Task<NavidromeState> SaveNavidromeAsync(NavidromeInput input, CancellationToken cancellationToken);

    /// <summary>Forgets the Navidrome connection.</summary>
    /// <param name="cancellationToken">Cancels the write.</param>
    Task RemoveNavidromeAsync(CancellationToken cancellationToken);

    /// <summary>Tests the connection a request describes, whether or not it is saved.</summary>
    /// <param name="input">The fields to test.</param>
    /// <param name="cancellationToken">Cancels the test.</param>
    /// <exception cref="NotificationValidationException">A field is not acceptable.</exception>
    /// <exception cref="SecretReentryException">The mask was sent for another address than the stored password's.</exception>
    Task<MediaServerTestResult> TestNavidromeAsync(NavidromeInput input, CancellationToken cancellationToken);

    /// <summary>Reads the autopulse connection, with the password masked.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<AutopulseState> GetAutopulseAsync(CancellationToken cancellationToken);

    /// <summary>Saves the autopulse connection without asking autopulse.</summary>
    /// <param name="input">The fields to store.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <exception cref="NotificationValidationException">A field is not acceptable.</exception>
    /// <exception cref="SecretReentryException">The mask was sent for another address than the stored password's.</exception>
    Task<AutopulseState> SaveAutopulseAsync(AutopulseInput input, CancellationToken cancellationToken);

    /// <summary>Forgets the autopulse connection.</summary>
    /// <param name="cancellationToken">Cancels the write.</param>
    Task RemoveAutopulseAsync(CancellationToken cancellationToken);

    /// <summary>Tests the connection a request describes, whether or not it is saved. Queues no scan.</summary>
    /// <param name="input">The fields to test.</param>
    /// <param name="cancellationToken">Cancels the test.</param>
    /// <exception cref="NotificationValidationException">A field is not acceptable.</exception>
    /// <exception cref="SecretReentryException">The mask was sent for another address than the stored password's.</exception>
    Task<MediaServerTestResult> TestAutopulseAsync(AutopulseInput input, CancellationToken cancellationToken);

    /// <summary>The Jellyfin server and key for the scan task, or <see langword="null"/> when none is saved.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<JellyfinContext?> GetJellyfinContextAsync(CancellationToken cancellationToken);

    /// <summary>The Navidrome server and login for the scan task, or <see langword="null"/> when none is saved.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<NavidromeCredentials?> GetNavidromeContextAsync(CancellationToken cancellationToken);

    /// <summary>The autopulse instance, login and trigger for the scan task, or <see langword="null"/> when none is saved.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<AutopulseContext?> GetAutopulseContextAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The Jellyfin, Navidrome and autopulse connections, stored as one JSON object under the <c>media_servers</c>
/// setting the way Plex's connection is stored under <c>plex</c>. A secret leaves this class only in
/// the contexts the scan task asks for; the API sees <see cref="NotificationSecrets.Mask"/>.
/// </summary>
public sealed partial class MediaServerConnectionService : IMediaServerConnectionService
{
    /// <summary>The settings key both connections are stored under.</summary>
    public const string SettingKey = "media_servers";

    private const int MaxLength = 2048;

    // Both servers live in one JSON row, so a save or a remove is a read-modify-write that must not
    // interleave with another one. Held only around load, build and store: never during a network call.
    private static readonly SemaphoreSlim WriteGate = new(1, 1);

    private readonly ISettingsRepository _settings;
    private readonly WondarrDbContext _database;
    private readonly IJellyfinClient _jellyfin;
    private readonly INavidromeClient _navidrome;
    private readonly IAutopulseClient _autopulse;
    private readonly ISecretRegistry _secrets;
    private readonly ILogger<MediaServerConnectionService> _logger;

    /// <summary>Initialises a new instance of the <see cref="MediaServerConnectionService"/> class.</summary>
    /// <param name="settings">The settings table the connections live in.</param>
    /// <param name="database">The libraries, for the path maps and the unmatched check.</param>
    /// <param name="jellyfin">The Jellyfin client.</param>
    /// <param name="navidrome">The Navidrome client.</param>
    /// <param name="autopulse">The autopulse client.</param>
    /// <param name="secrets">The registry every secret is handed to, so the log pipeline can redact it.</param>
    /// <param name="logger">The log.</param>
    public MediaServerConnectionService(
        ISettingsRepository settings,
        WondarrDbContext database,
        IJellyfinClient jellyfin,
        INavidromeClient navidrome,
        IAutopulseClient autopulse,
        ISecretRegistry secrets,
        ILogger<MediaServerConnectionService> logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(jellyfin);
        ArgumentNullException.ThrowIfNull(navidrome);
        ArgumentNullException.ThrowIfNull(autopulse);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(logger);

        _settings = settings;
        _database = database;
        _jellyfin = jellyfin;
        _navidrome = navidrome;
        _autopulse = autopulse;
        _secrets = secrets;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<JellyfinState> GetJellyfinAsync(CancellationToken cancellationToken)
    {
        var stored = (await LoadAsync(cancellationToken).ConfigureAwait(false)).Jellyfin;

        if (stored is null)
        {
            return new JellyfinState(false, null, null, []);
        }

        var known = await LibraryIdsAsync(cancellationToken).ConfigureAwait(false);

        return new JellyfinState(
            true,
            stored.Url,
            string.IsNullOrEmpty(stored.ApiKey) ? null : NotificationSecrets.Mask,
            [.. stored.Paths.Where(mapping => known.Contains(mapping.LibraryId))]);
    }

    /// <inheritdoc />
    public async Task<JellyfinState> SaveJellyfinAsync(JellyfinInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);

        JellyfinSettings settings;

        await WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var all = await LoadAsync(cancellationToken).ConfigureAwait(false);
            var known = await LibraryIdsAsync(cancellationToken).ConfigureAwait(false);
            settings = BuildJellyfin(input, all.Jellyfin, known);

            _secrets.Register(settings.ApiKey);
            await _settings.SetAsync(SettingKey, all with { Jellyfin = settings }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            WriteGate.Release();
        }

        LogSaved(_logger, MediaServerKind.Jellyfin);

        return new JellyfinState(true, settings.Url, NotificationSecrets.Mask, settings.Paths);
    }

    /// <inheritdoc />
    public async Task RemoveJellyfinAsync(CancellationToken cancellationToken)
    {
        await WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var all = await LoadAsync(cancellationToken).ConfigureAwait(false);

            await StoreAsync(all with { Jellyfin = null }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            WriteGate.Release();
        }

        LogRemoved(_logger, MediaServerKind.Jellyfin);
    }

    /// <inheritdoc />
    public async Task<MediaServerTestResult> TestJellyfinAsync(JellyfinInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);

        var all = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var libraries = await _database.Libraries
            .AsNoTracking()
            .Where(library => library.RootPath != null && library.RootPath.Trim() != string.Empty)
            .OrderBy(library => library.Id)
            .Select(library => new { library.Id, library.Name, library.RootPath })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var settings = BuildJellyfin(input, all.Jellyfin, [.. libraries.Select(library => library.Id)]);

        // Registered before the first request that carries it, whatever the server answers.
        _secrets.Register(settings.ApiKey);

        var server = new Uri(settings.Url, UriKind.Absolute);

        try
        {
            var info = await _jellyfin.GetServerInfoAsync(server, settings.ApiKey, cancellationToken).ConfigureAwait(false);


            try
            {
                var folders = await _jellyfin
                    .GetVirtualFoldersAsync(server, settings.ApiKey, cancellationToken)
                    .ConfigureAwait(false);

                var locations = folders.SelectMany(folder => folder.Locations).ToList();
                var paths = settings.Paths.ToDictionary(mapping => mapping.LibraryId, mapping => mapping.Path);

                var unmatched = libraries
                    .Select(library => new UnmatchedLibrary(
                        library.Id,
                        library.Name,
                        ServerPathMapper.ToServerPath(
                            library.RootPath,
                            paths.GetValueOrDefault(library.Id),
                            library.RootPath)))
                    .Where(library => !locations.Any(location => ServerPathMapper.IsInside(location, library.Path)))
                    .ToList();

                return new MediaServerTestResult(true, info.ServerName, info.Version, null, unmatched);
            }
            catch (MediaServerUnauthorizedException)
            {
                // /System/Info needs only a valid key; the library list needs an administrator's.
                return new MediaServerTestResult(
                    false,
                    info.ServerName,
                    info.Version,
                    "The API key must belong to an administrator",
                    []);
            }
        }
        catch (MediaServerUnauthorizedException)
        {
            return Failed("Jellyfin rejected the API key");
        }
        catch (MediaServerException exception)
        {
            return Failed(exception.Message);
        }
    }

    /// <inheritdoc />
    public async Task<NavidromeState> GetNavidromeAsync(CancellationToken cancellationToken)
    {
        var stored = (await LoadAsync(cancellationToken).ConfigureAwait(false)).Navidrome;

        return stored is null
            ? new NavidromeState(false, null, null, null)
            : new NavidromeState(
                true,
                stored.Url,
                stored.Username,
                string.IsNullOrEmpty(stored.Password) ? null : NotificationSecrets.Mask);
    }

    /// <inheritdoc />
    public async Task<NavidromeState> SaveNavidromeAsync(NavidromeInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);

        NavidromeSettings settings;

        await WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var all = await LoadAsync(cancellationToken).ConfigureAwait(false);
            settings = BuildNavidrome(input, all.Navidrome);

            _secrets.Register(settings.Password);
            await _settings.SetAsync(SettingKey, all with { Navidrome = settings }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            WriteGate.Release();
        }

        LogSaved(_logger, MediaServerKind.Navidrome);

        return new NavidromeState(true, settings.Url, settings.Username, NotificationSecrets.Mask);
    }

    /// <inheritdoc />
    public async Task RemoveNavidromeAsync(CancellationToken cancellationToken)
    {
        await WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var all = await LoadAsync(cancellationToken).ConfigureAwait(false);

            await StoreAsync(all with { Navidrome = null }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            WriteGate.Release();
        }

        LogRemoved(_logger, MediaServerKind.Navidrome);
    }

    /// <inheritdoc />
    public async Task<MediaServerTestResult> TestNavidromeAsync(NavidromeInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);

        var all = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var settings = BuildNavidrome(input, all.Navidrome);

        _secrets.Register(settings.Password);

        var credentials = new NavidromeCredentials(new Uri(settings.Url, UriKind.Absolute), settings.Username, settings.Password);

        try
        {
            var info = await _navidrome.PingAsync(credentials, cancellationToken).ConfigureAwait(false);
            var user = await _navidrome.GetUserAsync(credentials, cancellationToken).ConfigureAwait(false);

            return user.AdminRole
                ? new MediaServerTestResult(true, info.Type, info.ServerVersion, null, [])
                : new MediaServerTestResult(false, info.Type, info.ServerVersion, "The user must be an admin", []);
        }
        catch (MediaServerUnauthorizedException exception)
        {
            return Failed(exception.Message);
        }
        catch (MediaServerException exception)
        {
            return Failed(exception.Message);
        }
    }

    /// <inheritdoc />
    public async Task<AutopulseState> GetAutopulseAsync(CancellationToken cancellationToken)
    {
        var stored = (await LoadAsync(cancellationToken).ConfigureAwait(false)).Autopulse;

        if (stored is null)
        {
            return new AutopulseState(false, null, null, null, null, []);
        }

        var known = await LibraryIdsAsync(cancellationToken).ConfigureAwait(false);

        return new AutopulseState(
            true,
            stored.Url,
            stored.Username,
            string.IsNullOrEmpty(stored.Password) ? null : NotificationSecrets.Mask,
            stored.Trigger,
            [.. stored.Paths.Where(mapping => known.Contains(mapping.LibraryId))]);
    }

    /// <inheritdoc />
    public async Task<AutopulseState> SaveAutopulseAsync(AutopulseInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);

        AutopulseSettings settings;

        await WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var all = await LoadAsync(cancellationToken).ConfigureAwait(false);
            var known = await LibraryIdsAsync(cancellationToken).ConfigureAwait(false);
            settings = BuildAutopulse(input, all.Autopulse, known);

            _secrets.Register(settings.Password);
            await _settings.SetAsync(SettingKey, all with { Autopulse = settings }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            WriteGate.Release();
        }

        LogSaved(_logger, MediaServerKind.Autopulse);

        return new AutopulseState(
            true,
            settings.Url,
            settings.Username,
            string.IsNullOrEmpty(settings.Password) ? null : NotificationSecrets.Mask,
            settings.Trigger,
            settings.Paths);
    }

    /// <inheritdoc />
    public async Task RemoveAutopulseAsync(CancellationToken cancellationToken)
    {
        await WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var all = await LoadAsync(cancellationToken).ConfigureAwait(false);

            await StoreAsync(all with { Autopulse = null }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            WriteGate.Release();
        }

        LogRemoved(_logger, MediaServerKind.Autopulse);
    }

    /// <inheritdoc />
    public async Task<MediaServerTestResult> TestAutopulseAsync(AutopulseInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);

        var all = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var known = await LibraryIdsAsync(cancellationToken).ConfigureAwait(false);
        var settings = BuildAutopulse(input, all.Autopulse, known);

        _secrets.Register(settings.Password);

        var connection = new AutopulseConnection(
            new Uri(settings.Url, UriKind.Absolute),
            settings.Username,
            settings.Password,
            settings.Trigger);

        try
        {
            await _autopulse.CheckAsync(connection, cancellationToken).ConfigureAwait(false);

            return new MediaServerTestResult(true, null, null, null, []);
        }
        catch (MediaServerUnauthorizedException)
        {
            return Failed("autopulse refused the username or password");
        }
        catch (MediaServerException exception)
        {
            return Failed(exception.Message);
        }
    }

    /// <inheritdoc />
    public async Task<JellyfinContext?> GetJellyfinContextAsync(CancellationToken cancellationToken)
    {
        var stored = (await LoadAsync(cancellationToken).ConfigureAwait(false)).Jellyfin;

        if (stored is null
            || string.IsNullOrEmpty(stored.ApiKey)
            || !Uri.TryCreate(stored.Url, UriKind.Absolute, out var server))
        {
            return null;
        }

        var paths = new Dictionary<long, string>();

        foreach (var mapping in stored.Paths.Where(mapping => !string.IsNullOrWhiteSpace(mapping.Path)))
        {
            paths[mapping.LibraryId] = mapping.Path;
        }

        return new JellyfinContext(server, stored.ApiKey, paths);
    }

    /// <inheritdoc />
    public async Task<NavidromeCredentials?> GetNavidromeContextAsync(CancellationToken cancellationToken)
    {
        var stored = (await LoadAsync(cancellationToken).ConfigureAwait(false)).Navidrome;

        if (stored is null
            || string.IsNullOrEmpty(stored.Password)
            || string.IsNullOrWhiteSpace(stored.Username)
            || !Uri.TryCreate(stored.Url, UriKind.Absolute, out var server))
        {
            return null;
        }

        return new NavidromeCredentials(server, stored.Username, stored.Password);
    }

    /// <inheritdoc />
    public async Task<AutopulseContext?> GetAutopulseContextAsync(CancellationToken cancellationToken)
    {
        var stored = (await LoadAsync(cancellationToken).ConfigureAwait(false)).Autopulse;

        if (stored is null
            || string.IsNullOrWhiteSpace(stored.Trigger)
            || !Uri.TryCreate(stored.Url, UriKind.Absolute, out var server))
        {
            return null;
        }

        var paths = new Dictionary<long, string>();

        foreach (var mapping in stored.Paths.Where(mapping => !string.IsNullOrWhiteSpace(mapping.Path)))
        {
            paths[mapping.LibraryId] = mapping.Path;
        }

        return new AutopulseContext(
            new AutopulseConnection(server, stored.Username, stored.Password, stored.Trigger),
            paths);
    }

    /// <summary>
    /// The URL to remember: scheme, host and port plus the path a reverse proxy needs, without a
    /// trailing slash. Absolute http or https only, with no user info, query or fragment.
    /// </summary>
    /// <param name="raw">What the user typed.</param>
    /// <exception cref="NotificationValidationException">The text is not an acceptable address.</exception>
    internal static string NormalizeUrl(string? raw)
    {
        var text = raw?.Trim() ?? string.Empty;

        if (text.Length == 0)
        {
            throw new NotificationValidationException("url", "Enter the server address");
        }

        if (text.Length > MaxLength
            || !Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || uri.Host.Length == 0)
        {
            throw new NotificationValidationException("url", "Enter an absolute http or https address");
        }

        if (uri.UserInfo.Length > 0)
        {
            throw new NotificationValidationException("url", "The address must not contain a user name or password");
        }

        if (uri.Query.Length > 0 || uri.Fragment.Length > 0 || text.Contains('?') || text.Contains('#'))
        {
            throw new NotificationValidationException("url", "The address must not contain a query or fragment");
        }

        var authority = uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        var path = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped).Trim('/');

        return path.Length == 0 ? authority : $"{authority}/{path}";
    }

    private static JellyfinSettings BuildJellyfin(
        JellyfinInput input,
        JellyfinSettings? stored,
        IReadOnlyCollection<long> knownLibraries)
    {
        var url = NormalizeUrl(input.Url);
        var key = ResolveSecret(
            input.ApiKey,
            stored?.ApiKey,
            stored?.Url,
            url,
            field: "apiKey",
            label: "API key");

        if (key.Contains('"') || key.Any(char.IsControl))
        {
            throw new NotificationValidationException("apiKey", "The API key contains a character Jellyfin keys do not have");
        }

        var paths = new Dictionary<long, string>();

        foreach (var mapping in input.Paths ?? [])
        {
            var path = mapping.Path?.Trim() ?? string.Empty;

            if (path.Length == 0 || !knownLibraries.Contains(mapping.LibraryId))
            {
                continue;
            }

            if (path.Length > MaxLength || path.Any(char.IsControl))
            {
                throw new NotificationValidationException("paths", "A library path is not valid");
            }

            paths[mapping.LibraryId] = path;
        }

        return new JellyfinSettings
        {
            Url = url,
            ApiKey = key,
            Paths = [.. paths.OrderBy(pair => pair.Key).Select(pair => new LibraryPathMapping(pair.Key, pair.Value))],
        };
    }

    private static AutopulseSettings BuildAutopulse(
        AutopulseInput input,
        AutopulseSettings? stored,
        IReadOnlyCollection<long> knownLibraries)
    {
        var url = NormalizeUrl(input.Url);
        var username = input.Username?.Trim() ?? string.Empty;

        // HTTP Basic joins the two with a colon, so one in the name could not be told from the divider.
        if (username.Length > 256 || username.Any(char.IsControl) || username.Contains(':'))
        {
            throw new NotificationValidationException("username", "The user name is not valid");
        }

        // autopulse can run with authentication off: no user name then, and no password either.
        string password;

        if (username.Length == 0)
        {
            password = string.Empty;
        }
        else if (string.IsNullOrEmpty(input.Password))
        {
            password = string.Empty;
        }
        else
        {
            password = ResolveSecret(
                input.Password,
                stored?.Password,
                stored?.Url,
                url,
                field: "password",
                label: "password");

            if (password.Any(char.IsControl))
            {
                throw new NotificationValidationException("password", "The password is not valid");
            }
        }

        var trigger = input.Trigger?.Trim() ?? string.Empty;

        if (trigger.Length == 0)
        {
            trigger = AutopulseSettings.DefaultTrigger;
        }

        if (trigger.Length > 64 || !trigger.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
        {
            throw new NotificationValidationException("trigger", "Use letters, digits, - and _ only");
        }

        return new AutopulseSettings
        {
            Url = url,
            Username = username,
            Password = password,
            Trigger = trigger,
            Paths = BuildPaths(input.Paths, knownLibraries),
        };
    }

    private static List<LibraryPathMapping> BuildPaths(
        IReadOnlyList<LibraryPathMapping>? mappings,
        IReadOnlyCollection<long> knownLibraries)
    {
        var paths = new Dictionary<long, string>();

        foreach (var mapping in mappings ?? [])
        {
            var path = mapping.Path?.Trim() ?? string.Empty;

            if (path.Length == 0 || !knownLibraries.Contains(mapping.LibraryId))
            {
                continue;
            }

            if (path.Length > MaxLength || path.Any(char.IsControl))
            {
                throw new NotificationValidationException("paths", "A library path is not valid");
            }

            paths[mapping.LibraryId] = path;
        }

        return [.. paths.OrderBy(pair => pair.Key).Select(pair => new LibraryPathMapping(pair.Key, pair.Value))];
    }

    private static NavidromeSettings BuildNavidrome(NavidromeInput input, NavidromeSettings? stored)
    {
        var url = NormalizeUrl(input.Url);
        var username = input.Username?.Trim() ?? string.Empty;

        if (username.Length == 0)
        {
            throw new NotificationValidationException("username", "Enter the user name");
        }

        if (username.Length > 256 || username.Any(char.IsControl))
        {
            throw new NotificationValidationException("username", "The user name is not valid");
        }

        var password = ResolveSecret(
            input.Password,
            stored?.Password,
            stored?.Url,
            url,
            field: "password",
            label: "password");

        return new NavidromeSettings { Url = url, Username = username, Password = password };
    }

    /// <summary>
    /// The secret to use: the one sent, or the stored one when the mask was sent and the address still
    /// is the one the secret was stored for.
    /// </summary>
    private static string ResolveSecret(
        string? sent,
        string? stored,
        string? storedUrl,
        string url,
        string field,
        string label)
    {
        if (string.Equals(sent, NotificationSecrets.Mask, StringComparison.Ordinal))
        {
            if (string.IsNullOrEmpty(stored))
            {
                // The mask stands for what is stored; with nothing stored it stands for nothing.
                throw new NotificationValidationException(field, $"Enter the {label}");
            }

            if (!string.Equals(NotificationSecrets.UrlTarget(url), NotificationSecrets.UrlTarget(storedUrl), StringComparison.Ordinal))
            {
                throw new SecretReentryException(field, label);
            }

            return stored;
        }

        if (string.IsNullOrEmpty(sent) || sent.Length > MaxLength)
        {
            throw new NotificationValidationException(field, $"Enter the {label}");
        }

        return sent;
    }

    private static MediaServerTestResult Failed(string error) => new(false, null, null, error, []);

    private async Task<HashSet<long>> LibraryIdsAsync(CancellationToken cancellationToken) =>
        [.. await _database.Libraries.AsNoTracking().Select(library => library.Id).ToListAsync(cancellationToken).ConfigureAwait(false)];

    /// <summary>Reads the stored connections and registers their secrets.</summary>
    private async Task<MediaServerSettings> LoadAsync(CancellationToken cancellationToken)
    {
        var settings = await _settings
            .GetAsync<MediaServerSettings>(SettingKey, cancellationToken)
            .ConfigureAwait(false) ?? new MediaServerSettings();

        _secrets.Register(settings.Jellyfin?.ApiKey);
        _secrets.Register(settings.Navidrome?.Password);
        _secrets.Register(settings.Autopulse?.Password);

        return settings;
    }

    /// <summary>Writes the connections back, or removes the row when none is left.</summary>
    private async Task StoreAsync(MediaServerSettings settings, CancellationToken cancellationToken)
    {
        if (settings.Jellyfin is null && settings.Navidrome is null && settings.Autopulse is null)
        {
            await _settings.DeleteAsync(SettingKey, cancellationToken).ConfigureAwait(false);

            return;
        }

        await _settings.SetAsync(SettingKey, settings, cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Saved the {Server} connection")]
    private static partial void LogSaved(ILogger logger, MediaServerKind server);

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed the {Server} connection")]
    private static partial void LogRemoved(ILogger logger, MediaServerKind server);
}
