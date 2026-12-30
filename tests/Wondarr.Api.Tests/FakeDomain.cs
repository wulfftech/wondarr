using System.Collections.Concurrent;
using System.Text;
using Wondarr.ActiveDirectory;

namespace Wondarr.Api.Tests;

/// <summary>A domain in memory: <c>lab.test</c>, with an admin and the people and groups a test puts in it.</summary>
internal sealed class FakeDomain : IDomainClient
{
    public const string DomainSid = "S-1-5-21-1-2-3";
    public const string AdminPassword = "the admin's password";

    private readonly ConcurrentDictionary<string, Person> _people = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _groups = new(StringComparer.OrdinalIgnoreCase);
    private DomainAccount? _account;
    private List<string> _hosts = [];
    private int _next = 1100;

    /// <summary>Set to make every call fail this way.</summary>
    public DomainFailure? Failing { get; set; }

    public int Threshold { get; set; }

    public int AlreadyWrong { get; set; }

    /// <summary>The names whose passwords were really tried.</summary>
    public ConcurrentQueue<string> Tried { get; } = new();

    public bool AllowsPasswordChange { get; set; } = true;

    public string AddGroup(string name) => _groups[name] = $"{DomainSid}-{Interlocked.Increment(ref _next)}";

    public Person AddPerson(string name, string password, params string[] groups)
    {
        var person = new Person(name, $"{DomainSid}-{Interlocked.Increment(ref _next)}", password, [.. groups.Select(group => _groups[group])]);
        _people[name] = person;

        return person;
    }

    /// <summary>What running the command does.</summary>
    public void RunCommand(string command)
    {
        _account = new DomainAccount("WONDARR$", command.Split("ConvertTo-SecureString '")[1].Split('\'')[0]);
        _hosts = [.. command.Split("'HTTP/")[1..].Select(part => part.Split('\'')[0])];
    }

    public static string Ticket(string person, string host) => Convert.ToBase64String(Encoding.UTF8.GetBytes($"{person}|{host}"));

    public Task<DomainAccount> JoinAsync(DomainTarget target, DomainAccount admin, string computerName, IReadOnlyList<string> hosts, CancellationToken cancellationToken)
    {
        CheckAdmin(admin);
        _hosts = [.. hosts];

        return Task.FromResult(_account = new DomainAccount(computerName + "$", Guid.NewGuid().ToString("N")));
    }

    public Task<TakenAccount> TakeOverAsync(DomainTarget target, DomainAccount account, CancellationToken cancellationToken)
    {
        CheckAccount(account);

        if (!AllowsPasswordChange)
        {
            return Task.FromResult(new TakenAccount(account, false));
        }

        return Task.FromResult(new TakenAccount(_account = account with { Password = Guid.NewGuid().ToString("N") }, true));
    }

    public Task SetHostsAsync(DomainTarget target, DomainAccount admin, string accountName, IReadOnlyList<string> hosts, CancellationToken cancellationToken)
    {
        CheckAdmin(admin);
        _hosts = [.. hosts];

        return Task.CompletedTask;
    }

    public Task LeaveAsync(DomainTarget target, DomainAccount admin, string accountName, CancellationToken cancellationToken)
    {
        CheckAdmin(admin);
        _account = null;

        return Task.CompletedTask;
    }

    public Task<DomainIdentity> IdentifyAsync(DomainTarget target, DomainAccount account, CancellationToken cancellationToken)
    {
        if (_account != account)
        {
            throw new DomainException(Failing ?? DomainFailure.WrongPassword, "No such account.");
        }

        CheckAccount(account);

        return Task.FromResult(new DomainIdentity(DomainSid + "-1000", DomainSid, "LAB"));
    }

    public Task<IReadOnlyList<string>> GetHostsAsync(DomainTarget target, DomainAccount account, CancellationToken cancellationToken)
    {
        CheckAccount(account);

        return Task.FromResult<IReadOnlyList<string>>(_hosts);
    }

    public Task<IReadOnlyList<DomainPrincipal>> FindAsync(DomainTarget target, DomainAccount account, string name, CancellationToken cancellationToken)
    {
        CheckAccount(account);

        return Task.FromResult<IReadOnlyList<DomainPrincipal>>(
        [
            .. _people.Values.Where(person => person.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || person.Sid == name)
                .Select(person => new DomainPrincipal(person.Sid, person.Name, DomainPrincipalKind.User)),
            .. _groups.Where(group => group.Key.Equals(name, StringComparison.OrdinalIgnoreCase) || group.Value == name)
                .Select(group => new DomainPrincipal(group.Value, group.Key, DomainPrincipalKind.Group)),
        ]);
    }

    public Task<IReadOnlyList<DomainMatch>> BrowseAsync(DomainTarget target, DomainAccount account, string text, CancellationToken cancellationToken)
    {
        CheckAccount(account);

        return Task.FromResult<IReadOnlyList<DomainMatch>>(
        [
            .. _people.Values.Where(person => person.IsActive && person.Name.Contains(text, StringComparison.OrdinalIgnoreCase))
                .Select(person => new DomainMatch(person.Sid, person.Name, null, DomainPrincipalKind.User)),
            .. _groups.Where(group => group.Key.Contains(text, StringComparison.OrdinalIgnoreCase))
                .Select(group => new DomainMatch(group.Value, group.Key, null, DomainPrincipalKind.Group)),
            .. "Administrators".Contains(text, StringComparison.OrdinalIgnoreCase)
                ? [new DomainMatch("S-1-5-32-544", "Administrators", null, DomainPrincipalKind.Group)]
                : Array.Empty<DomainMatch>(),
        ]);
    }

    public Task<DomainUser?> GetUserAsync(DomainTarget target, DomainAccount account, string sid, CancellationToken cancellationToken)
    {
        CheckAccount(account);
        var person = _people.Values.SingleOrDefault(entry => entry.Sid == sid);

        return Task.FromResult(person is null
            ? null
            : new DomainUser(person.Sid, person.Name, person.IsActive, person.PasswordSet, person.Groups.ToHashSet()));
    }

    /// <summary>What another computer in this domain is called.</summary>
    public string? OtherComputer { get; set; }

    public Task CheckHostsAsync(DomainTarget target, DomainAccount account, IReadOnlyList<string> hosts, CancellationToken cancellationToken)
    {
        CheckAccount(account);

        return hosts.Contains(OtherComputer)
            ? throw new DomainException(DomainFailure.AddressTaken, $"{OtherComputer} belongs to OTHER$.")
            : Task.CompletedTask;
    }

    public Task<LockoutPolicy> GetLockoutPolicyAsync(DomainTarget target, DomainAccount account, string sid, CancellationToken cancellationToken)
    {
        CheckAccount(account);

        return Task.FromResult(new LockoutPolicy(Threshold, TimeSpan.FromMinutes(20), AlreadyWrong));
    }

    public Task<string> CheckPasswordAsync(DomainTarget target, DomainAccount account, DomainAccount user, CancellationToken cancellationToken)
    {
        CheckAccount(account);
        Tried.Enqueue(user.Name);

        return _people.TryGetValue(user.Name, out var person) && person.Password == user.Password
            ? person.MustChange
                ? throw new DomainException(DomainFailure.PasswordExpired, "Expired.")
                : Task.FromResult(person.Sid)
            : throw new DomainException(DomainFailure.WrongPassword, "Wrong.");
    }

    public Task<string> CheckTicketAsync(DomainTarget target, DomainAccount account, ReadOnlyMemory<byte> ticket, string host, CancellationToken cancellationToken)
    {
        CheckAccount(account);
        var parts = Encoding.UTF8.GetString(ticket.Span).Split('|');

        return parts.Length == 2 && parts[1] == host && _people.TryGetValue(parts[0], out var person)
            ? Task.FromResult(person.Sid)
            : throw new DomainException(DomainFailure.TicketRefused, "Not a ticket for this address.");
    }

    private void CheckAdmin(DomainAccount admin)
    {
        ThrowIfFailing();

        if (admin != new DomainAccount("admin", AdminPassword))
        {
            throw new DomainException(DomainFailure.WrongPassword, "Wrong.");
        }
    }

    private void CheckAccount(DomainAccount account)
    {
        ThrowIfFailing();

        if (account != _account)
        {
            throw new DomainException(DomainFailure.NotAllowed, "Not the account.");
        }
    }

    private void ThrowIfFailing()
    {
        if (Failing is { } failure)
        {
            throw new DomainException(failure, "Made to fail.");
        }
    }

    internal sealed class Person(string name, string sid, string password, List<string> groups)
    {
        public string Name { get; } = name;

        public string Sid { get; } = sid;

        public string Password { get; set; } = password;

        public List<string> Groups { get; } = groups;

        public bool IsActive { get; set; } = true;

        public bool MustChange { get; set; }

        public long PasswordSet { get; set; } = 1;
    }
}
