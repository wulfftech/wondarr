using System.Globalization;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Wondarr.Core.Authentication;
using Wondarr.Core.Domain;
using Wondarr.Core.Messaging;
using Wondarr.Core.Persistence;
using Wondarr.Core.Requests;
using Wondarr.Core.Tests.Persistence;
using Xunit;

namespace Wondarr.Core.Tests.Authentication;

/// <summary>The users: signing in, the rule about the last Admin, and what becomes of rows and requests.</summary>
public sealed class AccountServiceTests : IAsyncLifetime, IDisposable
{
    private const string Password = "correct horse battery staple";
    private const string Sid = "S-1-5-21-1-2-3-1101";
    private static readonly CancellationToken None = CancellationToken.None;

    private readonly SqliteTestDatabase _file = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 31, 9, 0, 0, TimeSpan.Zero));
    private readonly IEventAggregator _events = Substitute.For<IEventAggregator>();
    private WondarrDbContext _database = null!;
    private AccountService _accounts = null!;

    public async Task InitializeAsync()
    {
        await _file.MigrateAsync(_time);
        _database = _file.CreateContext(_time);
        _accounts = Service(_database);
    }

    public async Task DisposeAsync() => await _database.DisposeAsync();

    public void Dispose() => _file.Dispose();

    [Fact]
    public async Task The_right_password_signs_in_whatever_the_case_of_the_name()
    {
        (await _accounts.IsConfiguredAsync(None)).Should().BeFalse();
        var made = await _accounts.TryCreateFirstAsync(" Zoë ", Password, None);

        made!.Username.Should().Be("Zoë");
        made.Access.Should().Be(AccessLevel.Admin);
        (await _accounts.IsConfiguredAsync(None)).Should().BeTrue();
        (await _accounts.VerifyAsync("ZOË ", Password, None))!.Id.Should().Be(made.Id);
        (await _accounts.VerifyAsync("Zoë", "wrong password here", None)).Should().BeNull();
        (await _accounts.VerifyAsync("someone-else", Password, None)).Should().BeNull();
        (await _accounts.VerifyAsync("Zoë", string.Empty, None)).Should().BeNull();
        (await _accounts.FindAsync(made.Id, None))!.LastSignInAt.Should().Be(_time.GetUtcNow().UtcDateTime);
    }

    [Fact]
    public async Task The_password_is_stored_only_as_a_salted_hash()
    {
        await _accounts.SetMainLoginAsync("admin", Password, None);
        var first = await _database.Accounts.AsNoTracking().SingleAsync();
        await _accounts.SetMainLoginAsync("admin", Password, None);
        var second = await _database.Accounts.AsNoTracking().SingleAsync();

        first.Hash.Should().NotBeNullOrEmpty().And.NotContain(Password);
        first.Iterations.Should().BeGreaterThanOrEqualTo(210_000);
        second.Id.Should().Be(first.Id);
        second.Hash.Should().NotBe(first.Hash);
        second.SessionStamp.Should().NotBe(first.SessionStamp, "the same password again still ends the sessions");
    }

    [Fact]
    public async Task An_unknown_name_and_a_disabled_user_cost_a_hash_as_well()
    {
        var hasher = Substitute.For<IPasswordHasher>();
        hasher.Create(Arg.Any<string>()).Returns(new PasswordHash("c2FsdA==", "aGFzaA==", 1));
        hasher.Verify(Arg.Any<string>(), Arg.Any<PasswordHash?>()).Returns(call => call.Arg<PasswordHash?>() is not null);
        var accounts = new AccountService(_database, hasher, _events, _time);
        await accounts.TryCreateFirstAsync("admin", Password, None);
        var off = await accounts.CreateAsync("off", AccessLevel.Read, Password, None);
        await accounts.UpdateAsync(off.Id, new AccountChange(Enabled: false), None);
        await accounts.CreateAsync("pending", AccessLevel.Read, null, None);

        foreach (var name in new[] { "nobody", "off", "pending" })
        {
            (await accounts.VerifyAsync(name, Password, None)).Should().BeNull();
        }

        hasher.Received(3).Verify(Password, null);
    }

    [Fact]
    public async Task Of_two_first_logins_at_once_exactly_one_wins()
    {
        await using var other = _file.CreateContext(_time);
        var results = await Task.WhenAll(
            Task.Run(() => _accounts.TryCreateFirstAsync("first", Password, None)),
            Task.Run(() => Service(other).TryCreateFirstAsync("second", Password, None)));

        results.Count(made => made is not null).Should().Be(1);
        (await _database.Accounts.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Of_two_admins_who_lower_each_other_at_once_one_stays()
    {
        var first = (await _accounts.TryCreateFirstAsync("first", Password, None))!;
        var second = await _accounts.CreateAsync("second", AccessLevel.Admin, Password, None);

        for (var round = 0; round < 5; round++)
        {
            await using var one = _file.CreateContext(_time);
            await using var two = _file.CreateContext(_time);
            var results = await Task.WhenAll(
                RefusedAsync(() => Service(one).UpdateAsync(first.Id, new AccountChange(Access: AccessLevel.Read), None)),
                RefusedAsync(() => Service(two).DeleteAsync(second.Id, null, None)));

            results.Count(refused => refused).Should().Be(1);
            (await _accounts.ListAsync(None)).Count(AccountService.IsMainAdmin).Should().Be(1);

            await _accounts.UpdateAsync(first.Id, new AccountChange(Access: AccessLevel.Admin), None);
            second = (await _accounts.ListAsync(None)).FirstOrDefault(row => row.Username == "second")
                ?? await _accounts.CreateAsync("second", AccessLevel.Admin, Password, None);
        }
    }

    [Fact]
    public async Task The_last_admin_with_a_password_stays_one()
    {
        var admin = (await _accounts.TryCreateFirstAsync("admin", Password, None))!;

        // Neither counts: one has no password yet, the other's level is the domain's to take away.
        await _accounts.CreateAsync("pending", AccessLevel.Admin, null, None);
        var listed = await _accounts.CreateAsync("listed", AccessLevel.Read, Password, None);
        await _accounts.MergeDomainAsync(listed.Id, Sid, "LAB\\listed", AccessLevel.Admin, true, null, None);
        await _accounts.UpdateAsync(listed.Id, new AccountChange(InheritAccess: true), None);

        (await RefusedAsync(() => _accounts.UpdateAsync(admin.Id, new AccountChange(Access: AccessLevel.Manage), None))).Should().BeTrue();
        (await RefusedAsync(() => _accounts.UpdateAsync(admin.Id, new AccountChange(Enabled: false), None))).Should().BeTrue();
        (await RefusedAsync(() => _accounts.DeleteAsync(admin.Id, null, None))).Should().BeTrue();
        (await RefusedAsync(() => _accounts.MergeDomainAsync(admin.Id, Sid + "0", "LAB\\admin", AccessLevel.Admin, false, null, None))).Should().BeTrue();

        var after = await _accounts.FindAsync(admin.Id, None);
        after.Should().BeEquivalentTo(admin, options => options.Excluding(row => row.UpdatedAt));
    }

    [Fact]
    public async Task What_is_saved_beside_a_change_is_not_saved_when_that_is_refused_or_finds_nobody()
    {
        var admin = (await _accounts.TryCreateFirstAsync("admin", Password, None))!;
        var settings = new SettingsRepository(_database);

        (await RefusedAsync(() => _accounts.DeleteAsync(admin.Id, () => settings.SetAsync("k", "v", None), None))).Should().BeTrue();

        (await _accounts.DeleteAsync(999, () => settings.SetAsync("k", "v", None), None)).Should().BeFalse();
        (await settings.GetAsync<string>("k", None)).Should().BeNull();
        await _database.SaveChangesAsync();
        (await _accounts.FindAsync(admin.Id, None)).Should().NotBeNull("the refused delete is not left behind in the context");
    }

    [Fact]
    public async Task A_name_belongs_to_one_user()
    {
        await _accounts.TryCreateFirstAsync("admin", Password, None);
        var bob = await _accounts.CreateAsync("bob", AccessLevel.Read, Password, None);

        foreach (var change in new Func<Task>[]
        {
            () => _accounts.CreateAsync(" ADMIN ", AccessLevel.Read, null, None),
            () => _accounts.UpdateAsync(bob.Id, new AccountChange("Admin"), None),
            () => _accounts.SetOwnLoginAsync(bob.Id, "admin", Password, None),
            () => _accounts.SetMainLoginAsync("BOB", Password, None),
        })
        {
            (await change.Should().ThrowAsync<AccountException>()).Which.Field.Should().Be("username");
        }

        (await _accounts.UpdateAsync(bob.Id, new AccountChange("BOB"), None))!.Username.Should().Be("BOB", "their own name in another case is theirs");
    }

    [Fact]
    public async Task The_first_user_is_an_admin_with_a_password()
    {
        (await RefusedAsync(() => _accounts.CreateAsync("bob", AccessLevel.Read, Password, None))).Should().BeTrue();
        (await RefusedAsync(() => _accounts.CreateAsync("bob", AccessLevel.Admin, null, None))).Should().BeTrue();
        (await _accounts.CreateAsync("bob", AccessLevel.Admin, Password, None)).Id.Should().BePositive();
    }

    [Fact]
    public async Task A_link_sets_a_password_once_and_not_for_somebody_disabled()
    {
        await _accounts.TryCreateFirstAsync("admin", Password, None);
        var bob = await _accounts.CreateAsync("bob", AccessLevel.Read, null, None);

        (await _accounts.SetPasswordWithLinkAsync(bob.Id, "another stamp", Password, None)).Should().BeNull();
        (await _accounts.SetPasswordWithLinkAsync(bob.Id, bob.SessionStamp, Password, None))!.HasPassword.Should().BeTrue();
        (await _accounts.SetPasswordWithLinkAsync(bob.Id, bob.SessionStamp, "another password", None)).Should().BeNull();
        (await _accounts.VerifyAsync("bob", Password, None)).Should().NotBeNull();

        var stamp = (await _accounts.FindAsync(bob.Id, None))!.SessionStamp;
        await _accounts.UpdateAsync(bob.Id, new AccountChange(Enabled: false), None);
        (await _accounts.SetPasswordWithLinkAsync(bob.Id, stamp, Password, None)).Should().BeNull();
        await _accounts.UpdateAsync(bob.Id, new AccountChange(Enabled: true), None);
        (await _accounts.SetPasswordWithLinkAsync(bob.Id, stamp, Password, None)).Should().BeNull("being disabled ended it");
    }

    [Fact]
    public async Task A_domain_user_is_made_once_and_keeps_the_level_that_was_set_on_them()
    {
        await _accounts.TryCreateFirstAsync("admin", Password, None);
        var bob = (await _accounts.SignInDomainAsync(Sid, "LAB\\bob", AccessLevel.Read, None))!;
        bob.Access.Should().BeNull();
        bob.EffectiveAccess.Should().Be(AccessLevel.Read);

        await _accounts.UpdateAsync(bob.Id, new AccountChange(Access: AccessLevel.Manage), None);
        var again = (await _accounts.SignInDomainAsync(Sid, "LAB\\robert", AccessLevel.Admin, None))!;
        again.Id.Should().Be(bob.Id);
        again.DomainName.Should().Be("LAB\\robert");
        again.EffectiveAccess.Should().Be(AccessLevel.Manage);

        await _accounts.UpdateAsync(bob.Id, new AccountChange(Enabled: false), None);
        (await _accounts.SignInDomainAsync(Sid, "LAB\\bob", AccessLevel.Admin, None)).Should().BeNull();

        var carol = (await _accounts.SignInProxyAsync("carol", AccessLevel.Read, None))!;
        (await _accounts.SignInProxyAsync("CAROL", AccessLevel.Read, None))!.Id.Should().Be(carol.Id);
    }

    [Fact]
    public async Task A_level_from_a_list_is_only_for_people_on_one()
    {
        var admin = (await _accounts.TryCreateFirstAsync("admin", Password, None))!;

        var refusal = await FluentActions
            .Awaiting(() => _accounts.UpdateAsync(admin.Id, new AccountChange(InheritAccess: true), None))
            .Should().ThrowAsync<AccountException>();

        refusal.Which.Field.Should().Be("inheritAccess");
    }

    [Fact]
    public async Task Merging_folds_the_requests_and_keeps_one_of_each()
    {
        var alice = (await _accounts.TryCreateFirstAsync("alice", Password, None))!;
        var domain = (await _accounts.SignInDomainAsync(Sid, "LAB\\alice", AccessLevel.Read, None))!;
        var target = await RequesterAsync(alice);
        var source = await RequesterAsync(domain);
        await RequestAsync(target, "both", MusicRequestState.Requested);
        await RequestAsync(source, "both", MusicRequestState.Approved);
        await RequestAsync(target, "both waiting", MusicRequestState.Requested);
        await RequestAsync(source, "both waiting", MusicRequestState.Requested);
        await RequestAsync(target, "declined", MusicRequestState.Declined);
        await RequestAsync(source, "declined", MusicRequestState.Requested);
        await RequestAsync(source, "theirs", MusicRequestState.Requested);

        var merged = (await _accounts.MergeDomainAsync(alice.Id, Sid, "LAB\\alice", AccessLevel.Read, true, null, None))!;

        merged.EffectiveAccess.Should().Be(AccessLevel.Admin);
        (await _accounts.VerifyAsync("alice", Password, None))!.Id.Should().Be(alice.Id);
        (await _accounts.SignInDomainAsync(Sid, "LAB\\alice", AccessLevel.Read, None))!.Id.Should().Be(alice.Id);
        (await _database.Accounts.CountAsync()).Should().Be(1);
        (await _database.Requesters.AsNoTracking().Select(row => row.Id).ToListAsync()).Should().Equal(target.Id);
        (await _database.MusicRequests.AsNoTracking().OrderBy(row => row.SourceId).ThenBy(row => row.State).ToListAsync())
            .Select(row => $"{row.SourceId} {row.State}")
            .Should().BeEquivalentTo("both Approved", "both waiting Requested", "declined Declined", "declined Requested", "theirs Requested");
        await _events.Received(1).PublishAsync(Arg.Any<MusicRequestsChangedEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Merging_somebody_who_never_asked_takes_the_other_ones_requests_and_settings()
    {
        var alice = (await _accounts.TryCreateFirstAsync("alice", Password, None))!;
        var domain = (await _accounts.SignInDomainAsync(Sid, "LAB\\alice", AccessLevel.Read, None))!;
        var source = await RequesterAsync(domain);
        await RequestAsync(source, "one", MusicRequestState.Requested);

        await _accounts.MergeDomainAsync(alice.Id, Sid, "LAB\\alice", AccessLevel.Read, true, null, None);

        var requester = await _database.Requesters.AsNoTracking().Include(row => row.Requests).SingleAsync();
        requester.ExternalId.Should().Be(alice.Id.ToString(CultureInfo.InvariantCulture));
        requester.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task Merging_without_the_password_ends_that_way_in()
    {
        await _accounts.TryCreateFirstAsync("admin", Password, None);
        var bob = await _accounts.CreateAsync("bob", AccessLevel.Manage, Password, None);

        var merged = (await _accounts.MergeDomainAsync(bob.Id, Sid, "LAB\\bob", AccessLevel.Read, false, null, None))!;

        merged.HasPassword.Should().BeFalse();
        merged.SessionStamp.Should().NotBe(bob.SessionStamp);
        merged.EffectiveAccess.Should().Be(AccessLevel.Manage);
        (await _accounts.VerifyAsync("bob", Password, None)).Should().BeNull();
        (await RefusedAsync(() => _accounts.SeparateDomainAsync(bob.Id, null, None))).Should().BeTrue();
        (await RefusedAsync(() => _accounts.MergeDomainAsync(bob.Id, Sid + "0", "LAB\\other", AccessLevel.Read, false, null, None))).Should().BeTrue();
    }

    [Fact]
    public async Task Separating_keeps_the_password_and_the_level()
    {
        var admin = (await _accounts.TryCreateFirstAsync("admin", Password, None))!;
        var bob = await _accounts.CreateAsync("bob", AccessLevel.Read, Password, None);
        await _accounts.MergeDomainAsync(bob.Id, Sid, "LAB\\bob", AccessLevel.Manage, true, null, None);
        await _accounts.UpdateAsync(bob.Id, new AccountChange(InheritAccess: true), None);

        var separated = (await _accounts.SeparateDomainAsync(bob.Id, null, None))!;

        separated.DomainSid.Should().BeNull();
        separated.Access.Should().Be(AccessLevel.Manage);
        (await _accounts.VerifyAsync("bob", Password, None)).Should().NotBeNull();
        (await RefusedAsync(() => _accounts.SeparateDomainAsync(admin.Id, null, None))).Should().BeTrue();
    }

    [Fact]
    public async Task Leaving_a_domain_converts_who_is_not_removed_and_numbers_a_name_that_is_taken()
    {
        await _accounts.TryCreateFirstAsync("bob", Password, None);
        var bob = (await _accounts.SignInDomainAsync(Sid, "LAB\\bob", AccessLevel.Manage, None))!;
        var carol = (await _accounts.SignInDomainAsync(Sid + "1", "LAB\\carol", AccessLevel.Read, None))!;
        var off = (await _accounts.SignInDomainAsync(Sid + "2", "LAB\\off", AccessLevel.Admin, None))!;
        await _accounts.SetListedAccessAsync(off.Id, null, None);
        await RequestAsync(await RequesterAsync(bob), "bobs", MusicRequestState.Requested);
        await RequestAsync(await RequesterAsync(carol), "carols", MusicRequestState.Approved);

        var converted = await _accounts.LeaveDomainAsync([carol.Id], null, None);

        converted.Select(row => $"{row.Username} {row.Access} {row.DomainSid} {row.HasPassword}")
            .Should().Equal("bob2 Manage  False", "off Read  False");
        (await _accounts.FindAsync(carol.Id, None)).Should().BeNull();
        (await _database.MusicRequests.AsNoTracking().Select(row => row.SourceId).ToListAsync()).Should().Equal("bobs");
    }

    [Fact]
    public async Task Requests_get_the_new_name_at_once()
    {
        await _accounts.TryCreateFirstAsync("admin", Password, None);
        var bob = await _accounts.CreateAsync("bob", AccessLevel.Read, Password, None);
        await RequestAsync(await RequesterAsync(bob), "bobs", MusicRequestState.Requested);
        await RequesterAsync(bob, Requester.PlexProvider);

        await _accounts.MergeDomainAsync(bob.Id, Sid, "LAB\\bob", AccessLevel.Read, true, null, None);
        (await NamesAsync()).Should().Equal("LAB\\bob", "somebody");

        await _accounts.LeaveDomainAsync([], null, None);
        (await NamesAsync()).Should().Equal("bob", "somebody");

        await _accounts.UpdateAsync(bob.Id, new AccountChange(Username: "robert"), None);
        (await NamesAsync()).Should().Equal("robert", "somebody");

        await _accounts.UpdateAsync(bob.Id, new AccountChange(Access: AccessLevel.Manage), None);
        await FluentActions.Awaiting(() => _accounts.MergeDomainAsync(
            bob.Id, Sid, "LAB\\bob", AccessLevel.Read, true, () => throw new InvalidOperationException(), None)).Should().ThrowAsync<InvalidOperationException>();
        (await NamesAsync()).Should().Equal("robert", "somebody");
        await _events.Received(3).PublishAsync(Arg.Any<MusicRequestsChangedEvent>(), Arg.Any<CancellationToken>());

        async Task<List<string>> NamesAsync() =>
            await _database.Requesters.AsNoTracking().OrderBy(row => row.Id).Select(row => row.Name).ToListAsync();
    }

    [Fact]
    public async Task Leaving_a_domain_refuses_a_stranger_and_the_last_admin()
    {
        var admin = (await _accounts.TryCreateFirstAsync("admin", Password, None))!;
        var bob = await _accounts.CreateAsync("bob", AccessLevel.Read, Password, None);
        await _accounts.MergeDomainAsync(admin.Id, Sid, "LAB\\admin", AccessLevel.Admin, true, null, None);

        (await FluentActions.Awaiting(() => _accounts.CheckLeaveDomainAsync([bob.Id], None)).Should().ThrowAsync<AccountException>())
            .Which.Field.Should().Be("users");
        (await RefusedAsync(() => _accounts.CheckLeaveDomainAsync([admin.Id], None))).Should().BeTrue();
        (await RefusedAsync(() => _accounts.LeaveDomainAsync([admin.Id], null, None))).Should().BeTrue();
        (await _accounts.FindAsync(admin.Id, None))!.DomainSid.Should().Be(Sid);
    }

    [Fact]
    public async Task Deleting_a_user_deletes_their_requests_and_nobody_elses()
    {
        await _accounts.TryCreateFirstAsync("admin", Password, None);
        var bob = await _accounts.CreateAsync("bob", AccessLevel.Read, Password, None);
        await RequestAsync(await RequesterAsync(bob), "bobs", MusicRequestState.Requested);
        var plex = await RequesterAsync(bob, Requester.PlexProvider);
        await RequestAsync(plex, "somebody at Plex with the same number", MusicRequestState.Requested);

        (await _accounts.DeleteAsync(bob.Id, null, None)).Should().BeTrue();
        (await _accounts.DeleteAsync(bob.Id, null, None)).Should().BeFalse();

        (await _database.Requesters.AsNoTracking().Select(row => row.Id).ToListAsync()).Should().Equal(plex.Id);
        (await _database.MusicRequests.CountAsync()).Should().Be(1);
    }

    private static async Task<bool> RefusedAsync(Func<Task> change)
    {
        try
        {
            await Task.Run(change);

            return false;
        }
        catch (AccountException exception) when (exception.Field is null)
        {
            return true;
        }
    }

    private AccountService Service(WondarrDbContext database) => new(database, new PasswordHasher(), _events, _time);

    private async Task<Requester> RequesterAsync(Account account, string provider = "account")
    {
        var requester = new Requester
        {
            Provider = provider,
            ExternalId = account.Id.ToString(CultureInfo.InvariantCulture),
            Name = "somebody",
        };
        _database.Requesters.Add(requester);
        await _database.SaveChangesAsync();
        _database.ChangeTracker.Clear();

        return requester;
    }

    private async Task RequestAsync(Requester requester, string what, MusicRequestState state)
    {
        _database.MusicRequests.Add(new MusicRequest
        {
            RequesterId = requester.Id,
            Source = "deezer",
            SourceId = what,
            Title = what,
            State = state,
        });
        await _database.SaveChangesAsync();
        _database.ChangeTracker.Clear();
    }
}
