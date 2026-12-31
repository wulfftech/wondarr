namespace Wondarr.ActiveDirectory;

/// <summary>Which domain, and optionally which of its controllers.</summary>
/// <param name="Domain">The domain's DNS name.</param>
/// <param name="Controller">One controller's DNS name, or <see langword="null"/> to find them through DNS.</param>
public sealed record DomainTarget(string Domain, string? Controller = null);

/// <summary>A name and a password in the domain.</summary>
/// <param name="Name">The account name; a computer's ends in a dollar sign.</param>
/// <param name="Password">The password. Never log this.</param>
public sealed record DomainAccount(string Name, string Password)
{
    /// <summary>The name only, so the record can be logged by mistake without harm.</summary>
    public override string ToString() => Name;
}

/// <summary>Who an account is, in the domain's own words.</summary>
/// <param name="Sid">The account.</param>
/// <param name="DomainSid">The domain.</param>
/// <param name="ShortDomainName">The name in front of the backslash.</param>
public sealed record DomainIdentity(string Sid, string DomainSid, string ShortDomainName);

/// <summary>What an entry of the allowed list is.</summary>
public enum DomainPrincipalKind
{
    /// <summary>A person.</summary>
    User,

    /// <summary>A security group.</summary>
    Group,
}

/// <summary>A user or a security group.</summary>
/// <param name="Sid">Its identifier, which a rename does not change.</param>
/// <param name="Name">Its account name.</param>
/// <param name="Kind">Which of the two.</param>
public sealed record DomainPrincipal(string Sid, string Name, DomainPrincipalKind Kind);

/// <summary>A user or a security group somebody can pick from a list.</summary>
/// <param name="Sid">Its identifier.</param>
/// <param name="Name">Its account name.</param>
/// <param name="FullName">The name it is shown by, when that is another one.</param>
/// <param name="Kind">Which of the two.</param>
public sealed record DomainMatch(string Sid, string Name, string? FullName, DomainPrincipalKind Kind);

/// <summary>What the directory says about a user now.</summary>
/// <param name="Sid">The user.</param>
/// <param name="Name">The account name.</param>
/// <param name="IsActive">Not disabled and not expired.</param>
/// <param name="PasswordSet">When the password was last set, in the directory's own units; it changes with the password.</param>
/// <param name="GroupSids">Every security group the user is in, through other groups as well.</param>
public sealed record DomainUser(string Sid, string Name, bool IsActive, long PasswordSet, IReadOnlySet<string> GroupSids);

/// <summary>When the domain locks an account.</summary>
/// <param name="Threshold">After this many wrong passwords; 0 is never.</param>
/// <param name="Window">Each one within this time of the one before.</param>
/// <param name="AlreadyWrong">How many the domain has counted for this account so far.</param>
public sealed record LockoutPolicy(int Threshold, TimeSpan Window, int AlreadyWrong = 0);

/// <summary>What a command-made account looks like after Wondarr took it over.</summary>
/// <param name="Account">The account, with the password that now counts.</param>
/// <param name="PasswordChanged">Whether that is a new one. The domain's minimum password age can forbid it for a day.</param>
public sealed record TakenAccount(DomainAccount Account, bool PasswordChanged);

/// <summary>Everything Wondarr asks of a domain. Every failure is a <see cref="DomainException"/>.</summary>
public interface IDomainClient
{
    /// <summary>
    /// Creates a computer account for Wondarr, or takes back the one it made for the same address earlier.
    /// </summary>
    /// <param name="target">The domain.</param>
    /// <param name="admin">Who creates it. Used for this call only.</param>
    /// <param name="computerName">The wanted name; a number is added when it is taken.</param>
    /// <param name="hosts">The web addresses, host names only.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task<DomainAccount> JoinAsync(DomainTarget target, DomainAccount admin, string computerName, IReadOnlyList<string> hosts, CancellationToken cancellationToken);

    /// <summary>Signs in as an account an admin made with a command, and gives it a password nobody has seen.</summary>
    /// <param name="target">The domain.</param>
    /// <param name="account">The account as the command made it.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task<TakenAccount> TakeOverAsync(DomainTarget target, DomainAccount account, CancellationToken cancellationToken);

    /// <summary>Replaces the web addresses of Wondarr's account.</summary>
    /// <param name="target">The domain.</param>
    /// <param name="admin">Who may do that.</param>
    /// <param name="accountName">Wondarr's account.</param>
    /// <param name="hosts">The web addresses, host names only.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task SetHostsAsync(DomainTarget target, DomainAccount admin, string accountName, IReadOnlyList<string> hosts, CancellationToken cancellationToken);

    /// <summary>Deletes Wondarr's account.</summary>
    /// <param name="target">The domain.</param>
    /// <param name="admin">Who may do that.</param>
    /// <param name="accountName">Wondarr's account.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task LeaveAsync(DomainTarget target, DomainAccount admin, string accountName, CancellationToken cancellationToken);

    /// <summary>Signs in and says who the account is.</summary>
    /// <param name="target">The domain.</param>
    /// <param name="account">Wondarr's account.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task<DomainIdentity> IdentifyAsync(DomainTarget target, DomainAccount account, CancellationToken cancellationToken);

    /// <summary>The web addresses Wondarr's account has in the directory.</summary>
    /// <param name="target">The domain.</param>
    /// <param name="account">Wondarr's account.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task<IReadOnlyList<string>> GetHostsAsync(DomainTarget target, DomainAccount account, CancellationToken cancellationToken);

    /// <summary>The users and security groups a typed name can mean.</summary>
    /// <param name="target">The domain.</param>
    /// <param name="account">Wondarr's account.</param>
    /// <param name="name">An account name, a group's displayed name, a <c>name@domain</c> or an identifier.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task<IReadOnlyList<DomainPrincipal>> FindAsync(DomainTarget target, DomainAccount account, string name, CancellationToken cancellationToken);

    /// <summary>The security groups and the enabled users with a text in one of their names, in no order; some of them when there are hundreds.</summary>
    /// <param name="target">The domain.</param>
    /// <param name="account">Wondarr's account.</param>
    /// <param name="text">Part of a name, or nothing for all of them.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task<IReadOnlyList<DomainMatch>> BrowseAsync(DomainTarget target, DomainAccount account, string text, CancellationToken cancellationToken);

    /// <summary>What the directory says about a user now, or <see langword="null"/> when there is no such user.</summary>
    /// <param name="target">The domain.</param>
    /// <param name="account">Wondarr's account.</param>
    /// <param name="sid">The user.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task<DomainUser?> GetUserAsync(DomainTarget target, DomainAccount account, string sid, CancellationToken cancellationToken);

    /// <summary>Fails with <see cref="DomainFailure.AddressTaken"/> when another account owns one of the web addresses.</summary>
    /// <param name="target">The domain.</param>
    /// <param name="account">Wondarr's account.</param>
    /// <param name="hosts">The web addresses, host names only.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task CheckHostsAsync(DomainTarget target, DomainAccount account, IReadOnlyList<string> hosts, CancellationToken cancellationToken);

    /// <summary>When the domain would lock this user out, and how close that is.</summary>
    /// <param name="target">The domain.</param>
    /// <param name="account">Wondarr's account.</param>
    /// <param name="sid">The user.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task<LockoutPolicy> GetLockoutPolicyAsync(DomainTarget target, DomainAccount account, string sid, CancellationToken cancellationToken);

    /// <summary>
    /// Checks a password and returns the identifier of its owner. The answer comes from a domain controller
    /// that has proved it knows Wondarr's own password too.
    /// </summary>
    /// <param name="target">The domain.</param>
    /// <param name="account">Wondarr's account.</param>
    /// <param name="user">The name and the typed password.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task<string> CheckPasswordAsync(DomainTarget target, DomainAccount account, DomainAccount user, CancellationToken cancellationToken);

    /// <summary>Checks a browser's sign-in ticket and returns the identifier of its owner. A ticket works once.</summary>
    /// <param name="target">The domain.</param>
    /// <param name="account">Wondarr's account.</param>
    /// <param name="ticket">What came after <c>Negotiate</c>.</param>
    /// <param name="host">The address the browser used, which the ticket has to be for.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task<string> CheckTicketAsync(DomainTarget target, DomainAccount account, ReadOnlyMemory<byte> ticket, string host, CancellationToken cancellationToken);
}
