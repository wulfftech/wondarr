using System.Globalization;
using Wondarr.Core.Domain;
using Wondarr.Core.Logging;
using Wondarr.Core.Persistence;
using Wondarr.Core.Plex;
using Microsoft.EntityFrameworkCore;

namespace Wondarr.Core.Requests;

/// <summary>How a sign-in check ended.</summary>
public enum RequesterSignInStatus
{
    /// <summary>The code is not approved on plex.tv yet.</summary>
    Pending,

    /// <summary>plex.tv no longer knows the code.</summary>
    Expired,

    /// <summary>The account cannot reach the selected Plex server, or the owner turned its access off.</summary>
    Refused,

    /// <summary>The person is let in.</summary>
    SignedIn,
}

/// <summary>What a sign-in check found.</summary>
/// <param name="Status">How it ended.</param>
/// <param name="Requester">The person, when they are let in.</param>
public sealed record RequesterSignIn(RequesterSignInStatus Status, Requester? Requester = null);

/// <summary>A requester as the owner sees them.</summary>
/// <param name="Requester">The person.</param>
/// <param name="SongsThisWeek">How many songs they requested in the last seven days.</param>
public sealed record RequesterView(Requester Requester, int SongsThisWeek);

/// <summary>Signs requesters in with their own Plex account, knows the app's users who request, and keeps their settings.</summary>
public interface IRequesterService
{
    /// <summary>Creates the PIN a person approves on plex.tv.</summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <exception cref="PlexException">plex.tv could not be asked.</exception>
    Task<PlexPin> StartSignInAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Checks a PIN. Once it is approved, the account is let in when plex.tv lists the selected Plex server
    /// for it and that server accepts the account. The token is used for that check only: it is neither stored nor returned.
    /// </summary>
    /// <param name="pinId">The PIN.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <exception cref="PlexException">plex.tv could not be asked.</exception>
    Task<RequesterSignIn> CompleteSignInAsync(long pinId, CancellationToken cancellationToken);

    /// <summary>The person a session belongs to, or <see langword="null"/> when it no longer lets them in.</summary>
    /// <param name="id">The requester.</param>
    /// <param name="stamp">The stamp the session carries.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<Requester?> FindSessionAsync(long id, string? stamp, CancellationToken cancellationToken);

    /// <summary>
    /// The requester row of a user of the app, made with the new-requester defaults at the first use and kept
    /// under the name they have now. One whose access is off is returned too: the caller has to look.
    /// </summary>
    /// <param name="accountId">The user's account.</param>
    /// <param name="name">What they are called now; empty leaves the stored name alone.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    Task<Requester> ForAccountAsync(long accountId, string name, CancellationToken cancellationToken);

    /// <summary>Lists everyone who has signed in to the request page or used requests in the app, by name.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<IReadOnlyList<RequesterView>> ListAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Changes a requester's approval, limit and access; <see langword="null"/> leaves one alone. Turning
    /// access off ends their sessions.
    /// </summary>
    /// <param name="id">The requester.</param>
    /// <param name="approval">Whether their requests wait for the owner.</param>
    /// <param name="weeklySongLimit">Songs in seven days; 0 is no limit.</param>
    /// <param name="enabled">Whether they may use the page.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>The requester, or <see langword="null"/> when the id is unknown.</returns>
    /// <exception cref="RequestSettingsException">The limit is out of range.</exception>
    Task<RequesterView?> UpdateAsync(
        long id,
        RequestApproval? approval,
        int? weeklySongLimit,
        bool? enabled,
        CancellationToken cancellationToken);
}

/// <summary>The default <see cref="IRequesterService"/>.</summary>
public sealed class RequesterService : IRequesterService
{
    /// <summary>How stale <see cref="Requester.LastSeenAt"/> may get before a request writes it again.</summary>
    internal static readonly TimeSpan LastSeenInterval = TimeSpan.FromMinutes(1);

    private readonly WondarrDbContext _database;
    private readonly IPlexTvClient _tv;
    private readonly IPlexConnectionService _plex;
    private readonly IPlexServerClient _server;
    private readonly IRequestSettingsService _settings;
    private readonly ISecretRegistry _secrets;
    private readonly TimeProvider _time;

    /// <summary>Initialises a new instance of the <see cref="RequesterService"/> class.</summary>
    /// <param name="database">The Wondarr database.</param>
    /// <param name="tv">plex.tv.</param>
    /// <param name="plex">The owner's connection, for the client identifier and the selected server.</param>
    /// <param name="server">The selected server, which has the last word on who may use it.</param>
    /// <param name="settings">What a new requester starts with.</param>
    /// <param name="secrets">Keeps a requester's token out of the log for as long as it is held.</param>
    /// <param name="time">The clock.</param>
    public RequesterService(
        WondarrDbContext database,
        IPlexTvClient tv,
        IPlexConnectionService plex,
        IPlexServerClient server,
        IRequestSettingsService settings,
        ISecretRegistry secrets,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(tv);
        ArgumentNullException.ThrowIfNull(plex);
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(time);

        _database = database;
        _tv = tv;
        _plex = plex;
        _server = server;
        _settings = settings;
        _secrets = secrets;
        _time = time;
    }

    /// <inheritdoc />
    public Task<PlexPin> StartSignInAsync(CancellationToken cancellationToken) =>
        _plex.StartSignInAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<RequesterSignIn> CompleteSignInAsync(long pinId, CancellationToken cancellationToken)
    {
        // Not IPlexConnectionService.CompleteSignInAsync: that one stores the token as the owner's.
        var connection = await _plex.GetStateAsync(cancellationToken).ConfigureAwait(false);
        var pin = await _tv
            .CheckPinAsync(pinId, connection.ClientIdentifier, cancellationToken)
            .ConfigureAwait(false);

        if (string.IsNullOrEmpty(pin.AuthToken))
        {
            return new RequesterSignIn(pin.Expired ? RequesterSignInStatus.Expired : RequesterSignInStatus.Pending);
        }

        var token = pin.AuthToken;

        // Out of the log while it is in use, and forgotten with the last of these lines.
        using var held = _secrets.Hold(token);

        var servers = await _tv
            .GetServersAsync(token, connection.ClientIdentifier, cancellationToken)
            .ConfigureAwait(false);
        var listed = string.IsNullOrEmpty(connection.MachineIdentifier)
            ? null
            : servers.FirstOrDefault(server => string.Equals(
                server.MachineIdentifier, connection.MachineIdentifier, StringComparison.Ordinal));

        if (listed is null
            || !await IsAcceptedByServerAsync(connection.ServerUrl, listed.AccessToken, cancellationToken).ConfigureAwait(false))
        {
            return new RequesterSignIn(RequesterSignInStatus.Refused);
        }

        var account = await _tv
            .GetAccountAsync(token, connection.ClientIdentifier, cancellationToken)
            .ConfigureAwait(false);

        var requester = await SaveAsync(account, cancellationToken).ConfigureAwait(false);

        return requester.Enabled
            ? new RequesterSignIn(RequesterSignInStatus.SignedIn, requester)
            : new RequesterSignIn(RequesterSignInStatus.Refused);
    }

    /// <inheritdoc />
    public async Task<Requester?> FindSessionAsync(long id, string? stamp, CancellationToken cancellationToken)
    {
        var requester = await _database.Requesters
            .FirstOrDefaultAsync(row => row.Id == id, cancellationToken)
            .ConfigureAwait(false);

        if (requester is not { Enabled: true }
            || string.IsNullOrEmpty(stamp)
            || !string.Equals(requester.SessionStamp, stamp, StringComparison.Ordinal))
        {
            return null;
        }

        var now = _time.GetUtcNow().UtcDateTime;

        if (requester.LastSeenAt is not { } seen || now - seen >= LastSeenInterval)
        {
            requester.LastSeenAt = now;

            // One column, so a page open in two tabs never writes the owner's changes back over.
            await _database.Requesters
                .Where(row => row.Id == id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.LastSeenAt, (DateTime?)now), cancellationToken)
                .ConfigureAwait(false);
        }

        _database.Entry(requester).State = EntityState.Detached;

        return requester;
    }

    /// <inheritdoc />
    public async Task<Requester> ForAccountAsync(long accountId, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);

        var externalId = accountId.ToString(CultureInfo.InvariantCulture);
        var requester = await FindAsync(Requester.AccountProvider, externalId, cancellationToken).ConfigureAwait(false)
            ?? await AddOrFindAsync(
                await NewAsync(
                    Requester.AccountProvider,
                    externalId,
                    name.Length > 0 ? name : "User " + externalId,
                    cancellationToken).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);

        var now = _time.GetUtcNow().UtcDateTime;
        var renamed = name.Length > 0 && !string.Equals(requester.Name, name, StringComparison.Ordinal);
        var seen = requester.Enabled && (requester.LastSeenAt is not { } last || now - last >= LastSeenInterval);

        if (renamed || seen)
        {
            requester.Name = renamed ? name : requester.Name;
            requester.LastSeenAt = seen ? now : requester.LastSeenAt;

            // These two columns only, so this never writes the owner's changes back over.
            await _database.Requesters
                .Where(row => row.Id == requester.Id)
                .ExecuteUpdateAsync(
                    set => set
                        .SetProperty(row => row.Name, requester.Name)
                        .SetProperty(row => row.LastSeenAt, requester.LastSeenAt),
                    cancellationToken)
                .ConfigureAwait(false);
        }

        _database.Entry(requester).State = EntityState.Detached;

        return requester;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RequesterView>> ListAsync(CancellationToken cancellationToken)
    {
        var requesters = await _database.Requesters
            .AsNoTracking()
            .OrderBy(row => row.Name)
            .ThenBy(row => row.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var used = await RequestAllowance
            .Counted(_database.MusicRequests, _time)
            .GroupBy(request => request.RequesterId)
            .Select(group => new { group.Key, Songs = group.Sum(request => request.SongCount) })
            .ToDictionaryAsync(row => row.Key, row => row.Songs, cancellationToken)
            .ConfigureAwait(false);

        return [.. requesters.Select(requester => new RequesterView(requester, used.GetValueOrDefault(requester.Id)))];
    }

    /// <inheritdoc />
    public async Task<RequesterView?> UpdateAsync(
        long id,
        RequestApproval? approval,
        int? weeklySongLimit,
        bool? enabled,
        CancellationToken cancellationToken)
    {
        RequestSettingsService.CheckLimit(weeklySongLimit ?? 0, "weeklySongLimit");
        RequestSettingsService.CheckApproval(approval ?? RequestApproval.Ask, "approval");

        var requester = await _database.Requesters
            .FirstOrDefaultAsync(row => row.Id == id, cancellationToken)
            .ConfigureAwait(false);

        if (requester is null)
        {
            return null;
        }

        requester.Approval = approval ?? requester.Approval;
        requester.WeeklySongLimit = weeklySongLimit ?? requester.WeeklySongLimit;

        if (requester.Enabled && enabled == false)
        {
            // A session from before must not come back to life when access is turned on again.
            requester.SessionStamp = NewStamp();
        }

        requester.Enabled = enabled ?? requester.Enabled;
        await _database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var used = await RequestAllowance.UsedAsync(_database, id, _time, cancellationToken).ConfigureAwait(false);

        return new RequesterView(requester, used);
    }

    /// <summary>
    /// Asks the selected server itself, at the address the owner chose, with the token plex.tv gave this account
    /// for it. The list alone proves only that plex.tv knows a server under that identifier for the account;
    /// another server claiming the same identifier would get a token this one does not accept.
    /// </summary>
    private async Task<bool> IsAcceptedByServerAsync(
        string? serverUrl,
        string? accessToken,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(accessToken) || !Uri.TryCreate(serverUrl, UriKind.Absolute, out var server))
        {
            return false;
        }

        using var held = _secrets.Hold(accessToken);

        try
        {
            await _server.GetSectionsAsync(server, accessToken, cancellationToken).ConfigureAwait(false);

            return true;
        }
        catch (PlexUnauthorizedException)
        {
            return false;
        }
    }

    private async Task<Requester> SaveAsync(PlexAccount account, CancellationToken cancellationToken)
    {
        var externalId = account.Id.ToString(CultureInfo.InvariantCulture);
        var known = await FindAsync(Requester.PlexProvider, externalId, cancellationToken).ConfigureAwait(false);

        if (known is null)
        {
            var added = await NewAsync(Requester.PlexProvider, externalId, account.Name, cancellationToken)
                .ConfigureAwait(false);
            known = await AddOrFindAsync(added, cancellationToken).ConfigureAwait(false);

            if (ReferenceEquals(known, added))
            {
                return added;
            }
        }

        known.Name = account.Name;

        if (known.Enabled)
        {
            known.LastSeenAt = _time.GetUtcNow().UtcDateTime;
        }

        await _database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return known;
    }

    private async Task<Requester> NewAsync(
        string provider,
        string externalId,
        string name,
        CancellationToken cancellationToken)
    {
        var settings = await _settings.GetAsync(cancellationToken).ConfigureAwait(false);

        return new Requester
        {
            Provider = provider,
            ExternalId = externalId,
            Name = name,
            Approval = settings.NewRequesterApproval,
            WeeklySongLimit = settings.NewRequesterWeeklySongLimit,
            SessionStamp = NewStamp(),
            LastSeenAt = _time.GetUtcNow().UtcDateTime,
        };
    }

    /// <summary>Stores a new requester, or answers with the row another request stored in the meantime.</summary>
    private async Task<Requester> AddOrFindAsync(Requester added, CancellationToken cancellationToken)
    {
        _database.Requesters.Add(added);

        try
        {
            await _database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            return added;
        }
        catch (DbUpdateException)
        {
            // Two tabs made the same first row; the other one's is the person.
            _database.Entry(added).State = EntityState.Detached;

            if (await FindAsync(added.Provider, added.ExternalId, cancellationToken).ConfigureAwait(false) is { } known)
            {
                return known;
            }

            throw;
        }
    }

    private Task<Requester?> FindAsync(string provider, string externalId, CancellationToken cancellationToken) =>
        _database.Requesters.FirstOrDefaultAsync(
            row => row.Provider == provider && row.ExternalId == externalId,
            cancellationToken);

    private static string NewStamp() => Guid.NewGuid().ToString("N");
}
