using System.Globalization;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Wondarr.Core.Domain;
using Wondarr.Core.Messaging;
using Wondarr.Core.Persistence;
using Wondarr.Core.Requests;

namespace Wondarr.Core.Authentication;

/// <inheritdoc />
public sealed class AccountService : IAccountService
{
    /// <summary>The longest username.</summary>
    public const int MaxUsernameLength = 64;

    private const string LastAdmin = "The last Admin with a Wondarr password has to stay one.";

    // The provider of a requester row that belongs to an account; its external id is the account's id.
    private const string RequesterProvider = "account";

    // One write at a time per process. Wondarr is a single process on a single SQLite file, and the service is
    // scoped per request, so the gate is static: every request shares it.
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private readonly WondarrDbContext _database;
    private readonly IPasswordHasher _hasher;
    private readonly IEventAggregator _events;
    private readonly TimeProvider _time;

    // How many requests the change that is running removed, moved or renamed.
    private int _requests;

    /// <summary>Initialises a new instance of the <see cref="AccountService"/> class.</summary>
    /// <param name="database">Holds the users and their requests.</param>
    /// <param name="hasher">Makes and checks password hashes.</param>
    /// <param name="events">Says when requests went away or changed hands.</param>
    /// <param name="time">The clock.</param>
    public AccountService(WondarrDbContext database, IPasswordHasher hasher, IEventAggregator events, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(hasher);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(time);

        _database = database;
        _hasher = hasher;
        _events = events;
        _time = time;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Whether somebody counts for the last-Admin rule. A level that comes from a list does not count: the list, or
    /// the domain, can take it away.
    /// </summary>
    /// <param name="account">The user.</param>
    public static bool IsMainAdmin(Account account) =>
        account is { Enabled: true, HasPassword: true, Access: AccessLevel.Admin };

    /// <inheritdoc />
    public async Task<bool> IsConfiguredAsync(CancellationToken cancellationToken) =>
        await FindMainAdminAsync(cancellationToken).ConfigureAwait(false) is not null;

    /// <inheritdoc />
    public async Task<IReadOnlyList<Account>> ListAsync(CancellationToken cancellationToken) =>
        await _database.Accounts.AsNoTracking().OrderBy(row => row.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<Account?> FindAsync(long id, CancellationToken cancellationToken) =>
        _database.Accounts.AsNoTracking().FirstOrDefaultAsync(row => row.Id == id, cancellationToken);

    /// <inheritdoc />
    public Task<Account?> FindMainAdminAsync(CancellationToken cancellationToken) =>
        _database.Accounts
            .AsNoTracking()
            .Where(row => row.Enabled && row.Access == AccessLevel.Admin && row.Username != null && row.Hash != null)
            .OrderBy(row => row.Id)
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<Account?> VerifyAsync(string username, string password, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
        {
            return null;
        }

        var named = await _database.Accounts
            .AsNoTracking()
            .Where(row => row.Username != null)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var account = named.Find(row => IsSame(row.Username, username));
        var stored = account is { Enabled: true, HasPassword: true }
            ? new PasswordHash(account.Salt!, account.Hash!, account.Iterations)
            : null;

        if (!_hasher.Verify(password, stored))
        {
            return null;
        }

        account!.LastSignInAt = Now;
        await _database.Accounts
            .Where(row => row.Id == account.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.LastSignInAt, account.LastSignInAt), cancellationToken)
            .ConfigureAwait(false);

        return account;
    }

    /// <inheritdoc />
    public Task<Account?> TryCreateFirstAsync(string username, string password, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        var hash = _hasher.Create(password);

        return WriteAsync(
            accounts => accounts.Exists(IsMainAdmin) ? null : Add(accounts, username, AccessLevel.Admin, hash),
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<Account> SetMainLoginAsync(string username, string password, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        var hash = _hasher.Create(password);

        return WriteAsync(
            accounts =>
            {
                if (accounts.Find(IsMainAdmin) is not { } admin)
                {
                    return Add(accounts, username, AccessLevel.Admin, hash);
                }

                SetUsername(accounts, admin, username);
                SetPassword(admin, hash);

                return admin;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<Account> SetOwnLoginAsync(long id, string username, string password, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        var hash = _hasher.Create(password);

        return WriteAsync(
            accounts =>
            {
                if (accounts.Find(row => row.Id == id) is not { Enabled: true, HasPassword: true } account)
                {
                    throw new AccountException(null, "You have no Wondarr password.");
                }

                SetUsername(accounts, account, username);
                SetPassword(account, hash);

                return account;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<Account?> SetPasswordWithLinkAsync(long id, string stamp, string password, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(stamp);
        var hash = _hasher.Create(password);

        return WriteAsync<Account?>(
            accounts =>
            {
                if (accounts.Find(row => row.Id == id) is not { Enabled: true, Username: not null } account ||
                    !string.Equals(account.SessionStamp, stamp, StringComparison.Ordinal))
                {
                    return null;
                }

                SetPassword(account, hash);
                account.LastSignInAt = Now;

                return account;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<Account> CreateAsync(string username, AccessLevel access, string? password, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        var hash = password is null ? null : _hasher.Create(password);

        return WriteAsync(
            accounts => !accounts.Exists(IsMainAdmin) && (access != AccessLevel.Admin || hash is null)
                ? throw new AccountException(null, "Make an Admin with a password first.")
                : Add(accounts, username, access, hash),
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<Account?> UpdateAsync(long id, AccountChange change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);

        return WriteAsync(
            accounts =>
            {
                if (accounts.Find(row => row.Id == id) is not { } account)
                {
                    return null;
                }

                if (change.Username is { } username)
                {
                    SetUsername(accounts, account, username);
                }

                if (change.InheritAccess)
                {
                    account.Access = account.DomainSid is not null || account.ProxyName is not null
                        ? null
                        : throw new AccountException("inheritAccess", "Only a domain or proxy user can take the level from a list.");
                }
                else if (change.Access is { } access)
                {
                    account.Access = access;
                }

                if (account.Enabled && change.Enabled == false)
                {
                    // A session or a link from before must not come back to life when they are enabled again.
                    account.SessionStamp = NewStamp();
                }

                account.Enabled = change.Enabled ?? account.Enabled;

                return account;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<Account?> EnsureUsernameAsync(long id, CancellationToken cancellationToken) =>
        WriteAsync(
            accounts =>
            {
                var account = accounts.Find(row => row.Id == id);

                if (account is not null)
                {
                    account.Username ??= FreeUsername(accounts, account);
                }

                return account;
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<bool> DeleteAsync(long id, Func<Task>? alsoSave, CancellationToken cancellationToken) =>
        WriteAsync(
            async accounts =>
            {
                if (accounts.Find(row => row.Id == id) is not { } account)
                {
                    return false;
                }

                await RemoveAsync(accounts, account).ConfigureAwait(false);

                return true;
            },
            alsoSave,
            cancellationToken);

    /// <inheritdoc />
    public Task<Account?> SignInDomainAsync(string sid, string name, AccessLevel listed, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(sid);
        ArgumentException.ThrowIfNullOrEmpty(name);

        return SignInAsync(
            row => row.DomainSid == sid,
            account =>
            {
                account.DomainSid = sid;
                account.DomainName = name;
            },
            listed,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<Account?> SignInProxyAsync(string name, AccessLevel listed, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        return SignInAsync(row => IsSame(row.ProxyName, name), account => account.ProxyName = name, listed, cancellationToken);
    }

    /// <inheritdoc />
    public Task SetListedAccessAsync(long id, AccessLevel? listed, CancellationToken cancellationToken) =>
        _database.Accounts
            .Where(row => row.Id == id && row.ListedAccess != listed)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.ListedAccess, listed), cancellationToken);

    /// <inheritdoc />
    public Task<Account?> MergeDomainAsync(
        long id,
        string sid,
        string name,
        AccessLevel listed,
        bool keepPassword,
        Func<Task>? alsoSave,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(sid);
        ArgumentException.ThrowIfNullOrEmpty(name);

        return WriteAsync(
            async accounts =>
            {
                if (accounts.Find(row => row.Id == id) is not { } account)
                {
                    return null;
                }

                if (account.DomainSid is not null || account.ProxyName is not null)
                {
                    throw new AccountException(null, account.DomainSid is not null
                        ? "This user has a domain account already."
                        : "A proxy user cannot have a domain account too.");
                }

                if (accounts.Find(row => row.DomainSid == sid) is { } other)
                {
                    if (other.Username is not null)
                    {
                        throw new AccountException(null, $"{name} belongs to {other.Username} already.");
                    }

                    await FoldRequestsAsync(other, account).ConfigureAwait(false);
                    accounts.Remove(other);
                    _database.Accounts.Remove(other);

                    // The identifier is unique, so the old row has to be gone before this one takes it.
                    await _database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

                    if (account.LastSignInAt is null || other.LastSignInAt > account.LastSignInAt)
                    {
                        account.LastSignInAt = other.LastSignInAt;
                    }
                }

                account.DomainSid = sid;
                account.DomainName = name;
                account.ListedAccess = listed;

                if (!keepPassword)
                {
                    account.Username = null;
                    account.Salt = null;
                    account.Hash = null;
                    account.Iterations = 0;
                    account.SessionStamp = NewStamp();
                }

                return account;
            },
            alsoSave,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<Account?> SeparateDomainAsync(long id, Func<Task>? alsoSave, CancellationToken cancellationToken) =>
        WriteAsync(
            accounts =>
            {
                var account = accounts.Find(row => row.Id == id);

                if (account is { DomainSid: null })
                {
                    throw new AccountException(null, "This user has no domain account.");
                }

                if (account is { HasPassword: false })
                {
                    throw new AccountException(null, "This user needs a Wondarr password first.");
                }

                if (account is not null)
                {
                    Unlink(accounts, account);
                }

                return Task.FromResult(account);
            },
            alsoSave,
            cancellationToken);

    /// <inheritdoc />
    public async Task CheckLeaveDomainAsync(IReadOnlyCollection<long> remove, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(remove);

        CheckLeave([.. await ListAsync(cancellationToken).ConfigureAwait(false)], remove);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<Account>> LeaveDomainAsync(
        IReadOnlyCollection<long> remove,
        Func<Task>? alsoSave,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(remove);

        return WriteAsync<IReadOnlyList<Account>>(
            async accounts =>
            {
                CheckLeave(accounts, remove);

                foreach (var account in accounts.FindAll(row => remove.Contains(row.Id)))
                {
                    await RemoveAsync(accounts, account).ConfigureAwait(false);
                }

                var stay = accounts.FindAll(row => row.DomainSid is not null);
                stay.ForEach(account => Unlink(accounts, account));

                return stay;
            },
            alsoSave,
            cancellationToken);
    }

    private static string NewStamp() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    // The index compares without case for ASCII only; this is the comparison sign-in uses.
    private static bool IsSame(string? stored, string name) =>
        stored is not null && string.Equals(stored.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string ExternalId(Account account) => account.Id.ToString(CultureInfo.InvariantCulture);

    private static void CheckLeave(List<Account> accounts, IReadOnlyCollection<long> remove)
    {
        if (remove.Any(id => !accounts.Exists(row => row.Id == id && row.DomainSid is not null)))
        {
            throw new AccountException("users", "One of these is not a domain user.");
        }

        if (accounts.Exists(IsMainAdmin) && !accounts.Exists(row => IsMainAdmin(row) && !remove.Contains(row.Id)))
        {
            throw new AccountException(null, LastAdmin);
        }
    }

    private static void SetUsername(List<Account> accounts, Account account, string username)
    {
        var name = username.Trim();

        if (accounts.Exists(other => !ReferenceEquals(other, account) && IsSame(other.Username, name)))
        {
            throw new AccountException("username", "Another user has this name.");
        }

        account.Username = name;
    }

    private static void SetPassword(Account account, PasswordHash hash)
    {
        account.Salt = hash.Salt;
        account.Hash = hash.Hash;
        account.Iterations = hash.Iterations;
        account.SessionStamp = NewStamp();
    }

    /// <summary>Turns a domain user into a Wondarr user with the level they had.</summary>
    private static void Unlink(List<Account> accounts, Account account)
    {
        account.Username ??= FreeUsername(accounts, account);
        account.Access = account.EffectiveAccess;
        account.DomainSid = null;
        account.DomainName = null;
        account.ListedAccess = null;
    }

    /// <summary>The name from the domain or the proxy, with a number behind it when somebody has it.</summary>
    private static string FreeUsername(List<Account> accounts, Account account)
    {
        var full = account.DomainName ?? account.ProxyName ?? string.Empty;
        var name = full[(full.LastIndexOf('\\') + 1)..].Trim();
        name = name.Length > 0 ? name : "user";

        for (var number = 1; ; number++)
        {
            var suffix = number == 1 ? string.Empty : number.ToString(CultureInfo.InvariantCulture);
            var candidate = name[..Math.Min(name.Length, MaxUsernameLength - suffix.Length)].Trim() + suffix;

            if (!accounts.Exists(other => IsSame(other.Username, candidate)))
            {
                return candidate;
            }
        }
    }

    private Task<T> WriteAsync<T>(Func<List<Account>, T> change, CancellationToken cancellationToken) =>
        WriteAsync(accounts => Task.FromResult(change(accounts)), null, cancellationToken);

    /// <summary>
    /// Runs a change on every row, read fresh, in the gate and one transaction, and refuses it when it would leave no
    /// Admin with a Wondarr password where there was one. The requests of a user whose name changed get the new one.
    /// </summary>
    private async Task<T> WriteAsync<T>(Func<List<Account>, Task<T>> change, Func<Task>? alsoSave, CancellationToken cancellationToken)
    {
        T result;
        int requests;
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            ForgetTracked();
            _requests = 0;
            await using var transaction = await _database.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            // There are only so many users, so the rules read them all rather than each asking its own question.
            var accounts = await _database.Accounts.OrderBy(row => row.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
            var hadAdmin = accounts.Exists(IsMainAdmin);
            var names = accounts.ToDictionary(row => row.Id, row => row.DisplayName);
            result = await change(accounts).ConfigureAwait(false);

            if (hadAdmin && !accounts.Exists(IsMainAdmin))
            {
                throw new AccountException(null, LastAdmin);
            }

            await _database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            foreach (var account in accounts.Where(row => names.TryGetValue(row.Id, out var name) && name != row.DisplayName))
            {
                await RenameRequesterAsync(account, cancellationToken).ConfigureAwait(false);
            }

            // Nothing goes with a change that found nobody to change.
            if (alsoSave is not null && result is not (null or false))
            {
                await alsoSave().ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            requests = _requests;
        }
        finally
        {
            // A refused change must not be saved by whatever uses the context next.
            ForgetTracked();
            Gate.Release();
        }

        if (requests > 0)
        {
            // After the transaction: whoever listens reads the database.
            await _events.PublishAsync(new MusicRequestsChangedEvent(), CancellationToken.None).ConfigureAwait(false);
        }

        return result;
    }

    private void ForgetTracked()
    {
        foreach (var entry in _database.ChangeTracker.Entries<Account>().ToList())
        {
            entry.State = EntityState.Detached;
        }
    }

    private Account Add(List<Account> accounts, string username, AccessLevel access, PasswordHash? hash)
    {
        var account = new Account { Access = access, SessionStamp = NewStamp() };
        SetUsername(accounts, account, username);

        if (hash is not null)
        {
            SetPassword(account, hash);
        }

        _database.Accounts.Add(account);
        accounts.Add(account);

        return account;
    }

    private Task<Account?> SignInAsync(Predicate<Account> isThem, Action<Account> name, AccessLevel listed, CancellationToken cancellationToken) =>
        WriteAsync(
            accounts =>
            {
                var account = accounts.Find(isThem);

                if (account is { Enabled: false })
                {
                    return null;
                }

                if (account is null)
                {
                    account = new Account { SessionStamp = NewStamp() };
                    _database.Accounts.Add(account);
                }

                name(account);
                account.ListedAccess = listed;
                account.LastSignInAt = Now;

                return account;
            },
            cancellationToken);

    /// <summary>Deletes a user with everything they asked for; the songs stay.</summary>
    private async Task RemoveAsync(List<Account> accounts, Account account)
    {
        var externalId = ExternalId(account);
        _requests += await _database.MusicRequests
            .CountAsync(row => row.Requester.Provider == RequesterProvider && row.Requester.ExternalId == externalId)
            .ConfigureAwait(false);

        // The database deletes the requests with their requester.
        await _database.Requesters
            .Where(row => row.Provider == RequesterProvider && row.ExternalId == externalId)
            .ExecuteDeleteAsync()
            .ConfigureAwait(false);
        _database.Accounts.Remove(account);
        accounts.Remove(account);
    }

    /// <summary>Puts a user's new name on what they asked for, rather than at their next visit.</summary>
    private async Task RenameRequesterAsync(Account account, CancellationToken cancellationToken)
    {
        var externalId = ExternalId(account);
        var name = account.DisplayName;
        var renamed = await _database.Requesters
            .Where(row => row.Provider == RequesterProvider && row.ExternalId == externalId && row.Name != name)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.Name, name), cancellationToken)
            .ConfigureAwait(false);

        if (renamed > 0)
        {
            _requests += await _database.MusicRequests
                .CountAsync(row => row.Requester.Provider == RequesterProvider && row.Requester.ExternalId == externalId, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Gives the requests of one user to another. A requester has at most one request for a thing that is not
    /// declined, so where both asked for the same one stays: an approved one before a waiting one, then the newer.
    /// </summary>
    private async Task FoldRequestsAsync(Account from, Account to)
    {
        var fromId = ExternalId(from);
        var toId = ExternalId(to);
        var requesters = await _database.Requesters
            .AsNoTracking()
            .Where(row => row.Provider == RequesterProvider && (row.ExternalId == fromId || row.ExternalId == toId))
            .Select(row => new { row.Id, row.ExternalId })
            .ToListAsync()
            .ConfigureAwait(false);

        if (requesters.Find(row => row.ExternalId == fromId) is not { } source)
        {
            return;
        }

        if (requesters.Find(row => row.ExternalId == toId) is not { } target)
        {
            await _database.Requesters
                .Where(row => row.Id == source.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.ExternalId, toId))
                .ConfigureAwait(false);

            _requests += await _database.MusicRequests.CountAsync(row => row.RequesterId == source.Id).ConfigureAwait(false);

            return;
        }

        var open = await _database.MusicRequests
            .AsNoTracking()
            .Where(row => (row.RequesterId == source.Id || row.RequesterId == target.Id) && row.State != MusicRequestState.Declined)
            .Select(row => new { row.Id, row.RequesterId, row.Kind, row.Source, row.SourceId, row.State })
            .ToListAsync()
            .ConfigureAwait(false);
        var twice = open
            .GroupBy(row => (row.Kind, row.Source, row.SourceId))
            .Where(group => group.Select(row => row.RequesterId).Distinct().Count() > 1)
            .SelectMany(group => group
                .OrderByDescending(row => row.State == MusicRequestState.Approved)
                .ThenByDescending(row => row.Id)
                .Skip(1)
                .Select(row => row.Id))
            .ToList();

        await _database.MusicRequests.Where(row => twice.Contains(row.Id)).ExecuteDeleteAsync().ConfigureAwait(false);
        var moved = await _database.MusicRequests
            .Where(row => row.RequesterId == source.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.RequesterId, target.Id))
            .ConfigureAwait(false);
        await _database.Requesters.Where(row => row.Id == source.Id).ExecuteDeleteAsync().ConfigureAwait(false);

        _requests += moved + twice.Count;
    }
}
