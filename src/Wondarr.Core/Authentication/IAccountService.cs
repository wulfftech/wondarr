using Wondarr.Core.Domain;

namespace Wondarr.Core.Authentication;

/// <summary>A change to a user that cannot be made.</summary>
public sealed class AccountException : Exception
{
    /// <summary>Initialises a new instance of the <see cref="AccountException"/> class.</summary>
    /// <param name="field">The camelCase name of the value at fault, or <see langword="null"/> when a rule stands in the way.</param>
    /// <param name="message">What is wrong, in one line.</param>
    public AccountException(string? field, string message)
        : base(message) => Field = field;

    /// <summary>The value at fault, or <see langword="null"/> when a rule stands in the way.</summary>
    public string? Field { get; }
}

/// <summary>A change to a user; what is <see langword="null"/> stays as it is.</summary>
/// <param name="Username">The new name to sign in with.</param>
/// <param name="Access">Their own level.</param>
/// <param name="InheritAccess">Whether to clear their own level, so the domain or proxy list decides.</param>
/// <param name="Enabled">Whether they may sign in.</param>
public sealed record AccountChange(string? Username = null, AccessLevel? Access = null, bool InheritAccess = false, bool? Enabled = null);

/// <summary>
/// The users of the app (ADR-0017). Every write goes through one gate and one transaction, so the rule that an
/// Admin with a Wondarr password always exists holds however many people change something at once.
/// </summary>
public interface IAccountService
{
    /// <summary>Whether an enabled Admin with a Wondarr password exists. Until then the login page offers to make one.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<bool> IsConfiguredAsync(CancellationToken cancellationToken);

    /// <summary>The users, in the order they were made.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<IReadOnlyList<Account>> ListAsync(CancellationToken cancellationToken);

    /// <summary>One user, or <see langword="null"/>.</summary>
    /// <param name="id">The user.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<Account?> FindAsync(long id, CancellationToken cancellationToken);

    /// <summary>The oldest Admin with a Wondarr password, or <see langword="null"/>.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<Account?> FindMainAdminAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Checks a username, in any case, and a Wondarr password, and notes the sign-in. It takes as long for a name
    /// nobody has, and for a disabled user, as for a wrong password.
    /// </summary>
    /// <param name="username">The name as typed.</param>
    /// <param name="password">The password as typed.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>The user, or <see langword="null"/>.</returns>
    Task<Account?> VerifyAsync(string username, string password, CancellationToken cancellationToken);

    /// <summary>
    /// Makes the first Admin. Returns <see langword="null"/>, changing nothing, when there is one already; of any
    /// number of calls at once, exactly one makes it.
    /// </summary>
    /// <param name="username">The name.</param>
    /// <param name="password">The password.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <exception cref="AccountException">Another user has the name.</exception>
    Task<Account?> TryCreateFirstAsync(string username, string password, CancellationToken cancellationToken);

    /// <summary>Changes the login of the oldest Admin with a Wondarr password, or makes the first one.</summary>
    /// <param name="username">The name.</param>
    /// <param name="password">The password.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <exception cref="AccountException">Another user has the name.</exception>
    Task<Account> SetMainLoginAsync(string username, string password, CancellationToken cancellationToken);

    /// <summary>Changes somebody's own username and password, which ends their sessions.</summary>
    /// <param name="id">The user.</param>
    /// <param name="username">The name.</param>
    /// <param name="password">The password.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <exception cref="AccountException">Another user has the name, or they have no Wondarr password.</exception>
    Task<Account> SetOwnLoginAsync(long id, string username, string password, CancellationToken cancellationToken);

    /// <summary>
    /// Sets the password of the user who holds a link, as long as nothing has ended it: the stamp is still theirs
    /// and they are enabled. The stamp changes with the password, so a link works once.
    /// </summary>
    /// <param name="id">The user.</param>
    /// <param name="stamp">The stamp in the link.</param>
    /// <param name="password">The password.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>The user, or <see langword="null"/> when the link is dead.</returns>
    Task<Account?> SetPasswordWithLinkAsync(long id, string stamp, string password, CancellationToken cancellationToken);

    /// <summary>Makes a user.</summary>
    /// <param name="username">The name.</param>
    /// <param name="access">Their level.</param>
    /// <param name="password">The password, or <see langword="null"/> when they will choose it through a link.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <exception cref="AccountException">The name is taken, or no Admin with a password exists yet and this is none.</exception>
    Task<Account> CreateAsync(string username, AccessLevel access, string? password, CancellationToken cancellationToken);

    /// <summary>Changes a user. Disabling somebody ends their sessions; a new level counts from their next request.</summary>
    /// <param name="id">The user.</param>
    /// <param name="change">What to change.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>The user, or <see langword="null"/> when there is none.</returns>
    /// <exception cref="AccountException">The name is taken, or the last Admin would be gone.</exception>
    Task<Account?> UpdateAsync(long id, AccountChange change, CancellationToken cancellationToken);

    /// <summary>Gives a user without a username one made from their domain or proxy name, so they can have a password.</summary>
    /// <param name="id">The user.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>The user, or <see langword="null"/> when there is none.</returns>
    Task<Account?> EnsureUsernameAsync(long id, CancellationToken cancellationToken);

    /// <summary>Deletes a user and their requests.</summary>
    /// <param name="id">The user.</param>
    /// <param name="alsoSave">Writes something else in the same transaction, when there is such a user; or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>Whether there was one.</returns>
    /// <exception cref="AccountException">The last Admin would be gone.</exception>
    Task<bool> DeleteAsync(long id, Func<Task>? alsoSave, CancellationToken cancellationToken);

    /// <summary>Notes a sign-in with a domain account, making the user at the first one.</summary>
    /// <param name="sid">The domain account.</param>
    /// <param name="name">It as <c>DOMAIN\name</c>.</param>
    /// <param name="listed">The level the allowed list gives it.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>The user, or <see langword="null"/> when they are disabled.</returns>
    Task<Account?> SignInDomainAsync(string sid, string name, AccessLevel listed, CancellationToken cancellationToken);

    /// <summary>Notes a sign-in through the proxy, making the user at the first one.</summary>
    /// <param name="name">The name the proxy sends.</param>
    /// <param name="listed">The level the allowed list gives it.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>The user, or <see langword="null"/> when they are disabled.</returns>
    Task<Account?> SignInProxyAsync(string name, AccessLevel listed, CancellationToken cancellationToken);

    /// <summary>Notes the level a list gives somebody now.</summary>
    /// <param name="id">The user.</param>
    /// <param name="listed">The level, or <see langword="null"/> when they are not on it.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    Task SetListedAccessAsync(long id, AccessLevel? listed, CancellationToken cancellationToken);

    /// <summary>
    /// Links a user to a domain account. The row the domain account may have already is folded in, with its requests.
    /// </summary>
    /// <param name="id">The user.</param>
    /// <param name="sid">The domain account.</param>
    /// <param name="name">It as <c>DOMAIN\name</c>.</param>
    /// <param name="listed">The level the allowed list gives it.</param>
    /// <param name="keepPassword">Whether the Wondarr password keeps working.</param>
    /// <param name="alsoSave">Writes something else in the same transaction, when there is such a user; or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>The user, or <see langword="null"/> when there is none.</returns>
    /// <exception cref="AccountException">One of the two is linked already, or the last Admin would lose the password.</exception>
    Task<Account?> MergeDomainAsync(
        long id,
        string sid,
        string name,
        AccessLevel listed,
        bool keepPassword,
        Func<Task>? alsoSave,
        CancellationToken cancellationToken);

    /// <summary>Takes the domain account off a user, who keeps the level.</summary>
    /// <param name="id">The user.</param>
    /// <param name="alsoSave">Writes something else in the same transaction, when there is such a user; or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>The user, or <see langword="null"/> when there is none.</returns>
    /// <exception cref="AccountException">They have no domain account, or no Wondarr password to sign in with.</exception>
    Task<Account?> SeparateDomainAsync(long id, Func<Task>? alsoSave, CancellationToken cancellationToken);

    /// <summary>Checks that <see cref="LeaveDomainAsync"/> would work, before the domain is told anything.</summary>
    /// <param name="remove">The domain users to delete.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="AccountException">One is not a domain user, or the last Admin would be gone.</exception>
    Task CheckLeaveDomainAsync(IReadOnlyCollection<long> remove, CancellationToken cancellationToken);

    /// <summary>
    /// Ends every link to the domain: the named users are deleted, the others become Wondarr users with the level
    /// they had. Nothing of it asks the domain.
    /// </summary>
    /// <param name="remove">The domain users to delete.</param>
    /// <param name="alsoSave">Writes something else in the same transaction, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>The converted users.</returns>
    /// <exception cref="AccountException">One is not a domain user, or the last Admin would be gone.</exception>
    Task<IReadOnlyList<Account>> LeaveDomainAsync(IReadOnlyCollection<long> remove, Func<Task>? alsoSave, CancellationToken cancellationToken);
}
