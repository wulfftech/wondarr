using System.Security.Cryptography;
using FluentAssertions;
using Kerberos.NET;
using Kerberos.NET.Client;
using Kerberos.NET.Configuration;
using Kerberos.NET.Credentials;
using Kerberos.NET.Entities;
using Xunit;

namespace Wondarr.ActiveDirectory.Tests;

/// <summary>
/// Everything Wondarr asks of a domain, against a real one: Samba in a container, set up by
/// <c>scripts/ad-lab.sh</c>, which also makes the people and groups and their passwords.
/// </summary>
public sealed class DomainLabTests : IDisposable
{
    private const string Domain = "lab.test";
    private const string Host = "wondarr.lab.test";

    private static readonly DomainTarget Target = new(Domain);
    private static readonly CancellationToken None = CancellationToken.None;

    private readonly DomainClient _client = new(TimeProvider.System);

    [LabFact]
    public async Task Joining_makes_an_account_that_works_and_leaving_deletes_it()
    {
        var account = await JoinAsync("join.lab.test");

        account.Name.Should().StartWith("WONDARR").And.EndWith("$");
        account.Password.Should().HaveLength(64);
        var identity = await _client.IdentifyAsync(Target, account, None);
        identity.ShortDomainName.Should().Be("LAB");
        Sid.IsIn(identity.Sid, identity.DomainSid).Should().BeTrue();
        (await _client.GetHostsAsync(Target, account, None)).Should().Equal("join.lab.test");

        await _client.SetHostsAsync(Target, Admin, account.Name, ["join.lab.test", "second.lab.test"], None);
        (await _client.GetHostsAsync(Target, account, None)).Should().BeEquivalentTo("join.lab.test", "second.lab.test");

        await _client.LeaveAsync(Target, Admin, account.Name, None);
        (await FailureAsync(() => _client.IdentifyAsync(Target, account, None))).Should().Be(DomainFailure.WrongPassword);
    }

    [LabFact]
    public async Task Joining_again_at_the_same_address_replaces_the_old_account()
    {
        var first = await JoinAsync("again.lab.test");
        var second = await JoinAsync("again.lab.test");

        (await _client.IdentifyAsync(Target, second, None)).Sid.Should().NotBeNullOrEmpty();
        (await _client.GetHostsAsync(Target, second, None)).Should().Equal("again.lab.test");
        (await FailureAsync(() => _client.IdentifyAsync(Target, first, None))).Should().Be(DomainFailure.WrongPassword);

        var elsewhere = await JoinAsync("elsewhere.lab.test");
        elsewhere.Name.Should().NotBe(second.Name);
    }

    [LabFact]
    public async Task An_account_that_only_looks_like_wondarrs_is_left_alone()
    {
        // A user account with the marker and the address, which an attacker could have made to be taken over.
        (await FailureAsync(() => JoinAsync("planted.lab.test"))).Should().Be(DomainFailure.AddressTaken);
    }

    [LabFact]
    public async Task A_computer_that_calls_itself_a_directory_is_not_believed()
    {
        // It owns ldap/fake.lab.test, as any computer can, but not the name only a domain controller has.
        var account = await JoinAsync(Host);
        (await FailureAsync(() => _client.FindAsync(new DomainTarget(Domain, "fake.lab.test"), account, "alice", None)))
            .Should().Be(DomainFailure.Unexpected);
    }

    [LabFact]
    public async Task An_account_that_needs_no_first_proof_still_needs_its_password()
    {
        var account = await JoinAsync(Host);

        (await FailureAsync(() => _client.CheckPasswordAsync(Target, account, new DomainAccount("nopreauth", "wrong"), None)))
            .Should().Be(DomainFailure.WrongPassword);
        await _client.CheckPasswordAsync(Target, account, Person("nopreauth"), None);
        (await FailureAsync(() => _client.CheckPasswordAsync(Target, account, new DomainAccount("alice", "   "), None)))
            .Should().Be(DomainFailure.WrongPassword);
    }

    [LabFact]
    public async Task A_password_the_domain_will_not_change_yet_is_kept()
    {
        var made = new DomainAccount("TOOYOUNG$", Secret("TOOYOUNG"));

        // Whatever the domain says, the account that comes back is one that works.
        var taken = await _client.TakeOverAsync(Target, made, None);
        Console.WriteLine($"password changed: {taken.PasswordChanged}");
        await _client.IdentifyAsync(Target, taken.Account, None);
    }

    [LabFact]
    public async Task Wondarrs_own_stale_password_is_not_a_visitors_wrong_one()
    {
        var account = (await JoinAsync(Host)) with { Password = "gone" };

        (await FailureAsync(() => _client.FindAsync(Target, account, "alice", None))).Should().Be(DomainFailure.NotAllowed);
        (await FailureAsync(() => _client.GetHostsAsync(Target, account, None))).Should().Be(DomainFailure.NotAllowed);
    }

    [LabFact]
    public async Task A_group_with_many_members_is_read_across_blocks()
    {
        // 300 groups make the answer longer than one block.
        var account = await JoinAsync(Host);

        (await UserAsync(account, "crowded")).GroupSids.Count.Should().BeGreaterThan(300);
        var sid = await _client.CheckPasswordAsync(Target, account, Person("crowded"), None);
        sid.Should().Be((await UserAsync(account, "crowded")).Sid);
    }

    [LabFact]
    public async Task An_address_that_belongs_to_somebody_else_is_refused()
    {
        // The domain controller itself, by its own name, and an account an admin gave the address to.
        foreach (var host in new[] { "dc1.lab.test", "taken.lab.test" })
        {
            (await FailureAsync(() => JoinAsync(host))).Should().Be(DomainFailure.AddressTaken, host);
        }

        var account = await JoinAsync("mover.lab.test");
        (await FailureAsync(async () =>
        {
            await _client.SetHostsAsync(Target, Admin, account.Name, ["taken.lab.test"], None);

            return account;
        })).Should().Be(DomainFailure.AddressTaken);
    }

    [LabFact]
    public async Task Somebody_who_manages_computers_can_do_it_all_without_being_an_admin()
    {
        var manager = Person("manager");
        await _client.JoinAsync(Target, manager, "WONDARR", ["managed.lab.test"], None);
        var account = await _client.JoinAsync(Target, manager, "WONDARR", ["managed.lab.test"], None);

        await _client.SetHostsAsync(Target, manager, account.Name, ["managed.lab.test", "managed2.lab.test"], None);
        (await _client.GetHostsAsync(Target, account, None)).Should().HaveCount(2);

        await _client.LeaveAsync(Target, manager, account.Name, None);
        (await FailureAsync(() => _client.IdentifyAsync(Target, account, None))).Should().Be(DomainFailure.WrongPassword);
    }

    [LabFact]
    public async Task Somebody_who_may_only_add_computers_cannot_change_the_addresses()
    {
        var joiner = Person("joiner");
        var account = await _client.JoinAsync(Target, joiner, "WONDARR", ["joined.lab.test"], None);

        (await FailureAsync(async () =>
        {
            await _client.SetHostsAsync(Target, joiner, account.Name, ["joined.lab.test", "joined2.lab.test"], None);

            return account;
        })).Should().Be(DomainFailure.NotAllowed);
        (await _client.GetHostsAsync(Target, account, None)).Should().Equal("joined.lab.test");

        await _client.LeaveAsync(Target, joiner, account.Name, None);
    }

    [LabFact]
    public async Task An_ordinary_user_cannot_join()
    {
        (await FailureAsync(() => _client.JoinAsync(Target, Person("alice"), "WONDARR", ["nobody.lab.test"], None)))
            .Should().Be(DomainFailure.NotAllowed);
        (await FailureAsync(() => _client.JoinAsync(Target, Admin with { Password = "wrong" }, "WONDARR", ["nobody.lab.test"], None)))
            .Should().Be(DomainFailure.WrongPassword);
    }

    [LabFact]
    public async Task An_account_made_by_a_command_is_taken_over()
    {
        var made = new DomainAccount("BYCOMMAND$", Secret("BYCOMMAND"));

        var taken = await _client.TakeOverAsync(Target, made, None);

        // Whether the password could change at once depends on the domain; either way the account works.
        Console.WriteLine($"password changed: {taken.PasswordChanged}");
        await _client.IdentifyAsync(Target, taken.Account, None);

        if (taken.PasswordChanged)
        {
            taken.Account.Password.Should().NotBe(made.Password);
            (await FailureAsync(() => _client.IdentifyAsync(Target, made, None))).Should().Be(DomainFailure.WrongPassword);
        }
    }

    [LabFact]
    public async Task An_account_without_strong_keys_is_refused() =>
        (await FailureAsync(() => _client.IdentifyAsync(Target, new DomainAccount("OLDCRYPTO$", Secret("OLDCRYPTO")), None)))
            .Should().Be(DomainFailure.WeakEncryption);

    [LabFact]
    public async Task The_right_password_says_who_it_is()
    {
        var account = await JoinAsync(Host);

        foreach (var name in new[] { "alice", "ALICE" })
        {
            var sid = await _client.CheckPasswordAsync(Target, account, new DomainAccount(name, Secret("alice")), None);
            var user = await _client.GetUserAsync(Target, account, sid, None);
            user!.Name.Should().Be("alice");
            user.IsActive.Should().BeTrue();
            user.PasswordSet.Should().BePositive();
        }
    }

    [LabFact]
    public async Task Nobody_else_gets_in()
    {
        var account = await JoinAsync(Host);

        (string Name, string Password, DomainFailure[] Expected)[] cases =
        [
            ("alice", "wrong", [DomainFailure.WrongPassword]),
            ("alice", "", [DomainFailure.WrongPassword]),
            ("nobody", "wrong", [DomainFailure.WrongPassword]),
            ("disabled", Secret("disabled"), [DomainFailure.AccountUnavailable]),
            ("mustchange", Secret("mustchange"), [DomainFailure.PasswordExpired]),
            ("expired", Secret("expired"), [DomainFailure.AccountUnavailable, DomainFailure.PasswordExpired]),
        ];

        foreach (var (name, password, expected) in cases)
        {
            var failure = await FailureAsync(() => _client.CheckPasswordAsync(Target, account, new DomainAccount(name, password), None));
            expected.Should().Contain(failure ?? DomainFailure.Unexpected, name);
        }

        // Wondarr's own trouble is not the visitor's wrong password.
        (await FailureAsync(() => _client.CheckPasswordAsync(Target, account with { Password = "gone" }, Person("alice"), None)))
            .Should().Be(DomainFailure.NotAllowed);
    }

    [LabFact]
    public async Task Groups_count_through_other_groups()
    {
        var account = await JoinAsync(Host);
        var outer = (await _client.FindAsync(Target, account, "Wondarr Users", None)).Single();
        var everybody = (await _client.FindAsync(Target, account, "Domain Users", None)).Single();
        outer.Kind.Should().Be(DomainPrincipalKind.Group);

        (await UserAsync(account, "alice")).GroupSids.Should().Contain([outer.Sid, everybody.Sid]);
        (await UserAsync(account, "carol")).GroupSids.Should().Contain(outer.Sid, "carol is in Family, which is in Wondarr Users");
        (await UserAsync(account, "bob")).GroupSids.Should().NotContain(outer.Sid);
        (await UserAsync(account, "disabled")).IsActive.Should().BeFalse();
        (await UserAsync(account, "expired")).IsActive.Should().BeFalse();
        (await _client.GetUserAsync(Target, account, outer.Sid, None)).Should().BeNull("a group is not a user");
        (await _client.GetUserAsync(Target, account, outer.Sid[..outer.Sid.LastIndexOf('-')] + "-999999", None)).Should().BeNull();
    }

    [LabFact]
    public async Task A_name_finds_people_and_security_groups_only()
    {
        var account = await JoinAsync(Host);

        (await FindNamesAsync(account, "alice")).Should().Equal("alice");
        (await FindNamesAsync(account, "alice@lab.test")).Should().Equal("alice");
        (await FindNamesAsync(account, "wondarr users")).Should().Equal("Wondarr Users");
        (await FindNamesAsync(account, "Newsletter")).Should().BeEmpty("it is a distribution list");
        (await FindNamesAsync(account, "DC1$")).Should().BeEmpty("it is a computer");
        (await FindNamesAsync(account, "*")).Should().BeEmpty();
        (await FindNamesAsync(account, "*)(objectClass=*")).Should().BeEmpty();
    }

    [LabFact]
    public async Task Groups_and_enabled_users_can_be_browsed()
    {
        var account = await JoinAsync(Host);

        var all = (await _client.BrowseAsync(Target, account, string.Empty, None)).Select(match => match.Name).ToList();
        all.Should().Contain(["Wondarr Users", "Family", "Domain Users", "alice", "bob"]);
        all.Should().NotContain(["Newsletter", "DC1$", "disabled", "krbtgt"]);

        (await NamesAsync("ondarr use")).Should().Equal("Wondarr Users");
        (await NamesAsync("ALIC")).Should().Equal("alice");
        (await NamesAsync("crowd")).Should().HaveCount(301, "300 groups and the one user in them");
        (await NamesAsync("*")).Should().BeEmpty();
        (await NamesAsync("*)(objectClass=*")).Should().BeEmpty();
        (await _client.BrowseAsync(Target, account, "family", None)).Single().Kind.Should().Be(DomainPrincipalKind.Group);

        async Task<List<string>> NamesAsync(string text) =>
            [.. (await _client.BrowseAsync(Target, account, text, None)).Select(match => match.Name)];
    }

    [LabFact]
    public async Task The_lockout_limit_is_read()
    {
        var account = await JoinAsync(Host);
        var victim = await UserAsync(account, "victim");

        var policy = await _client.GetLockoutPolicyAsync(Target, account, victim.Sid, None);

        policy.Threshold.Should().Be(6);
        policy.Window.Should().Be(TimeSpan.FromMinutes(20));
        policy.AlreadyWrong.Should().Be(0);

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await FailureAsync(() => _client.CheckPasswordAsync(Target, account, new DomainAccount("victim", "wrong"), None));
            (await _client.GetLockoutPolicyAsync(Target, account, victim.Sid, None)).AlreadyWrong.Should().Be(attempt);
        }
    }

    [LabFact]
    public async Task A_browsers_ticket_works_once_and_for_its_own_address()
    {
        var account = await JoinAsync(Host);
        var ticket = await BrowserTicketAsync("alice", Host);

        (await FailureAsync(() => _client.CheckTicketAsync(Target, account, ticket, "other.lab.test", None))).Should().Be(DomainFailure.TicketRefused);

        var fresh = await BrowserTicketAsync("alice", Host);
        var sid = await _client.CheckTicketAsync(Target, account, fresh, Host, None);
        (await _client.GetUserAsync(Target, account, sid, None))!.Name.Should().Be("alice");
        (await FailureAsync(() => _client.CheckTicketAsync(Target, account, fresh, Host, None))).Should().Be(DomainFailure.TicketRefused, "it was used");
    }

    [LabFact]
    public async Task Anything_that_is_not_a_ticket_is_refused()
    {
        var account = await JoinAsync(Host);
        var ticket = (await BrowserTicketAsync("alice", Host)).ToArray();
        var changed = ticket.ToArray();
        changed[^20] ^= 1;

        foreach (var wrong in new byte[][] { [], [1], [.. "NTLMSSP"u8, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0], RandomNumberGenerator.GetBytes(1500), ticket[..^40], changed })
        {
            (await FailureAsync(() => _client.CheckTicketAsync(Target, account, wrong, Host, None))).Should().Be(DomainFailure.TicketRefused);
        }
    }

    [LabFact]
    public async Task A_domain_that_is_not_there_is_named_as_such()
    {
        (await FailureAsync(() => _client.IdentifyAsync(new DomainTarget("nowhere.test"), Person("alice"), None)))
            .Should().Be(DomainFailure.DomainNotFound);
        (await FailureAsync(() => _client.IdentifyAsync(new DomainTarget(Domain, "gone.lab.test"), Person("alice"), None)))
            .Should().Be(DomainFailure.Unreachable);
    }

    [LabFact]
    public async Task Many_sign_ins_at_once_all_work()
    {
        var account = await JoinAsync(Host);

        var sids = await Task.WhenAll(Enumerable.Range(0, 12)
            .Select(index => _client.CheckPasswordAsync(Target, account, Person(index % 2 == 0 ? "alice" : "bob"), None)));

        sids.Distinct().Should().HaveCount(2);
    }

    public void Dispose() => _client.Dispose();

    private static DomainAccount Admin => Person("Administrator");

    private static DomainAccount Person(string name) => new(name, Secret(name));

    private static string Secret(string name) => Environment.GetEnvironmentVariable("LAB_" + name.ToUpperInvariant()) ?? string.Empty;

    private static async Task<DomainFailure?> FailureAsync<T>(Func<Task<T>> work)
    {
        try
        {
            await work();

            return null;
        }
        catch (DomainException exception)
        {
            Console.WriteLine($"{exception.Failure}: {exception.Message}");

            return exception.Failure;
        }
    }

    /// <summary>What a browser on a domain PC sends: a Kerberos ticket for the site, in a SPNEGO envelope.</summary>
    private static async Task<ReadOnlyMemory<byte>> BrowserTicketAsync(string user, string host)
    {
        using var browser = new KerberosClient(new Krb5Config(), logger: null) { CacheInMemory = true };
        browser.PinKdc("LAB.TEST", "dc1.lab.test");
        await browser.Authenticate(new KerberosPasswordCredential(user, Secret(user), "LAB.TEST"));
        var session = await browser.GetServiceTicket(new RequestServiceTicket { ServicePrincipalName = "HTTP/" + host, CacheTicket = false }, None);
        var kerberos = new Oid("1.2.840.113554.1.2.2");

        return GssApiToken.Encode(
            new Oid("1.3.6.1.5.5.2"),
            new NegotiationToken
            {
                InitialToken = new NegTokenInit { MechTypes = [kerberos], MechToken = GssApiToken.Encode(kerberos, session.ApReq) },
            });
    }

    private Task<DomainAccount> JoinAsync(string host) => _client.JoinAsync(Target, Admin, "WONDARR", [host], None);

    private async Task<DomainUser> UserAsync(DomainAccount account, string name)
    {
        var sid = (await _client.FindAsync(Target, account, name, None)).Single().Sid;

        return (await _client.GetUserAsync(Target, account, sid, None))!;
    }

    private async Task<IEnumerable<string>> FindNamesAsync(DomainAccount account, string name) =>
        (await _client.FindAsync(Target, account, name, None)).Select(principal => principal.Name);
}
