using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wondarr.ActiveDirectory;
using Wondarr.Api.Authentication;
using Wondarr.Api.Authentication.DomainSignIn;
using Wondarr.Core.Persistence;
using Xunit;

namespace Wondarr.Api.Tests;

/// <summary>
/// Sign-in with a domain account, against a domain in memory: connecting, who gets in with a password or a
/// browser's ticket, what ends a session, and what is never sent to the domain. The real domain client has its
/// own tests (<c>scripts/ad-lab.sh</c>).
/// </summary>
public sealed class DomainSignInTests : IDisposable
{
    private const string Host = "wondarr.lab.test";
    private const string Settings = "/api/v1/config/domain-sign-in";
    private const string OwnName = "alice";
    private const string OwnPassword = "correct horse battery";
    private const string Desktop = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/140.0";

    private static readonly string[] OwnHost = [Host];
    private static readonly string[] TypedHosts = ["https://Wondarr.lab.test/", "music.lab.test"];

    private readonly FakeDomain _domain = new();
    private readonly ShiftedClock _clock = new();
    private readonly WondarrAppFactory _factory;

    public DomainSignInTests()
    {
        _factory = new WondarrAppFactory(
            TestConfiguration.Of(("Server:AuthRequired", "Enabled")),
            services =>
            {
                services.RemoveAll<IDomainClient>();
                services.AddSingleton<IDomainClient>(_domain);
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
            });
        _domain.AddGroup("Wondarr Users");
        _domain.AddPerson("alice", "alice's password", "Wondarr Users");
        _domain.AddPerson("bob", "bob's password", "Wondarr Users");
        _domain.AddPerson("mallory", "mallory's password");
    }

    [Fact]
    public async Task Joining_needs_https_and_keeps_nothing_of_the_admin()
    {
        await SetOwnLoginAsync();
        using var admin = Admin();

        using (var plain = await admin.PostAsJsonAsync(Uri(Settings + "/join"), JoinBody()))
        {
            (await plain.Content.ReadAsStringAsync()).Should().Contain("Open Wondarr by its https address to connect a domain.");
            plain.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        admin.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        using var joined = await admin.PostAsJsonAsync(Uri(Settings + "/join"), JoinBody());

        joined.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await joined.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("connected").GetBoolean().Should().BeTrue();
        body.GetProperty("domain").GetString().Should().Be("lab.test");
        body.GetProperty("accountName").GetString().Should().Be("WONDARR$");
        body.GetProperty("hosts").EnumerateArray().Select(host => host.GetString()).Should().Equal(Host);

        await using var scope = _factory.Services.CreateAsyncScope();
        var state = await _factory.Services.GetRequiredService<DomainSignInService>().GetAsync(CancellationToken.None);
        var stored = (await scope.ServiceProvider.GetRequiredService<ISettingsRepository>()
            .GetAsync<JsonElement>(DomainSignInService.SettingKey, CancellationToken.None)).GetRawText();
        stored.Should().NotContain(FakeDomain.AdminPassword).And.NotContain(state.Account!.Password);
        body.GetRawText().Should().NotContain(state.Account.Password);

        using var again = await admin.PostAsJsonAsync(Uri(Settings + "/join"), JoinBody());
        (await again.Content.ReadAsStringAsync()).Should().Contain("Leave lab.test first.");
    }

    [Theory]
    [InlineData("domain", "lab", "domain")]
    [InlineData("domain", "192.168.1.1", "domain")]
    [InlineData("domain", "lab.test'; Remove-Item x", "domain")]
    [InlineData("controller", "10.0.0.1", "controller")]
    [InlineData("hosts", "wondarr", "hosts")]
    [InlineData("hosts", "a.test' -Foo '", "hosts")]
    [InlineData("adminUsername", "admin@other.test", "adminUsername")]
    [InlineData("adminPassword", "", "adminPassword")]
    [InlineData("adminPassword", "wrong", "adminPassword")]
    public async Task A_value_that_cannot_be_used_is_named(string field, string value, string at)
    {
        await SetOwnLoginAsync();
        using var admin = Admin(https: true);
        var body = new Dictionary<string, object?>
        {
            ["domain"] = "lab.test",
            ["controller"] = null,
            ["adminUsername"] = "LAB\\admin",
            ["adminPassword"] = FakeDomain.AdminPassword,
            ["hosts"] = new[] { Host },
        };
        body[field] = field == "hosts" ? new[] { value } : value;

        using var response = await admin.PostAsJsonAsync(Uri(Settings + "/join"), body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors").TryGetProperty(at, out _).Should().BeTrue();
    }

    [Fact]
    public async Task A_command_does_the_same_without_an_admins_password()
    {
        await SetOwnLoginAsync();
        using var admin = Admin(https: true);

        using var made = await admin.PostAsJsonAsync(Uri(Settings + "/command"), new { domain = "LAB.test", hosts = TypedHosts });
        var command = (await made.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("command").GetString()!;
        command.Should().StartWith("New-ADComputer WONDARR -Server lab.test -KerberosEncryptionType AES256 -ServicePrincipalNames 'HTTP/wondarr.lab.test','HTTP/music.lab.test'");

        using (var early = await admin.PostAsync(Uri(Settings + "/connect"), null))
        {
            (await early.Content.ReadAsStringAsync()).Should().Contain("Run the command first.");
        }

        _domain.RunCommand(command);
        using var connected = await admin.PostAsync(Uri(Settings + "/connect"), null);
        connected.StatusCode.Should().Be(HttpStatusCode.OK);

        var state = await _factory.Services.GetRequiredService<DomainSignInService>().GetAsync(CancellationToken.None);
        command.Should().NotContain(state.Account!.Password, "the one in the command no longer counts");
        state.Settings.PasswordFromCommand.Should().BeFalse();
        state.Settings.Pending.Should().BeNull();
    }

    [Fact]
    public async Task A_command_password_the_domain_will_not_change_yet_is_changed_later()
    {
        await SetOwnLoginAsync();
        using var admin = Admin(https: true);
        using var made = await admin.PostAsJsonAsync(Uri(Settings + "/command"), new { domain = "lab.test", hosts = new[] { Host } });
        var command = (await made.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("command").GetString()!;
        _domain.RunCommand(command);
        _domain.AllowsPasswordChange = false;
        using (var connected = await admin.PostAsync(Uri(Settings + "/connect"), null))
        {
            connected.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await AllowAsync("Wondarr Users");
        using var bob = Browser();
        (await LoginAsync(bob, "bob", "bob's password")).Should().Be("/");
        _domain.AllowsPasswordChange = true;
        _clock.Advance(TimeSpan.FromHours(25));

        // The health check runs by itself, and tries again.
        (await HealthAsync()).Should().Be("ok Sign-in OK");

        var state = await _factory.Services.GetRequiredService<DomainSignInService>().GetAsync(CancellationToken.None);
        state.Settings.PasswordFromCommand.Should().BeFalse();
        command.Should().NotContain(state.Account!.Password);
        (await LoginAsync(bob, "bob", "bob's password")).Should().Be("/");
    }

    [Theory]
    [InlineData("bob")]
    [InlineData("BOB")]
    [InlineData("LAB\\bob")]
    [InlineData("lab.test\\bob")]
    [InlineData("bob@lab.test")]
    public async Task A_domain_password_gets_an_allowed_person_in(string typed)
    {
        await ConnectAsync("Wondarr Users");
        using var browser = Browser();

        (await LoginAsync(browser, typed, "bob's password", "/songs")).Should().Be("/songs");
        (await ApiAsync(browser)).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Everybody_else_stays_out_and_is_told_what_helps()
    {
        await ConnectAsync("Wondarr Users");
        _domain.AddPerson("late", "late's password", "Wondarr Users").MustChange = true;
        _domain.AddPerson("gone", "gone's password", "Wondarr Users").IsActive = false;
        using var browser = Browser();

        (await FailureAsync(browser, "bob", "wrong")).Should().Be("Incorrect username or password.");
        (await FailureAsync(browser, "nobody", "wrong")).Should().Be("Incorrect username or password.");
        (await FailureAsync(browser, "OTHER\\bob", "bob's password")).Should().Be("Incorrect username or password.");
        (await FailureAsync(browser, "gone", "gone's password")).Should().Be("Incorrect username or password.");
        (await FailureAsync(browser, "mallory", "mallory's password")).Should().Be("This account may not use Wondarr.");
        (await FailureAsync(browser, "late", "late's password")).Should().Be("Your domain password has to be changed first.");
        _domain.Failing = DomainFailure.Unreachable;
        (await FailureAsync(browser, "bob", "bob's password")).Should().StartWith("The domain does not answer.");

        (await ApiAsync(browser)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_domain_password_is_not_taken_over_plain_http()
    {
        await ConnectAsync("Wondarr Users");
        using var browser = Browser(https: false);

        (await FailureAsync(browser, "bob", "bob's password")).Should().Be("Open Wondarr by its https address to use a domain account.");
        _domain.Tried.Should().BeEmpty();
    }

    [Fact]
    public async Task Wondarrs_own_name_never_goes_to_the_domain_unless_it_is_typed_with_it()
    {
        // The stored login and a domain account are both called alice.
        await ConnectAsync("Wondarr Users");
        using var browser = Browser();

        (await FailureAsync(browser, "Alice", "alice's password")).Should().Be("Incorrect username or password.");
        _domain.Tried.Should().BeEmpty();
        (await LoginAsync(browser, "Alice", OwnPassword)).Should().Be("/");
        (await ManagesAccessAsync(browser)).Should().BeTrue();

        using var other = Browser();
        (await LoginAsync(other, "LAB\\alice", "alice's password")).Should().Be("/");
        (await ManagesAccessAsync(other)).Should().BeFalse();
        (await FailureAsync(other, "LAB\\alice", OwnPassword)).Should().Be("Incorrect username or password.");
    }

    [Fact]
    public async Task Guessing_stops_before_the_domain_locks_the_account()
    {
        _domain.Threshold = 4;
        await ConnectAsync("Wondarr Users");
        using var browser = Browser();

        foreach (var typed in new[] { "bob", "LAB\\bob", "bob@lab.test" })
        {
            (await FailureAsync(browser, typed, "wrong")).Should().Be("Incorrect username or password.");
        }

        (await FailureAsync(browser, "BOB", "bob's password")).Should().Be("Too many wrong passwords for this account. Try again in 20 min.");
        _domain.Tried.Should().HaveCount(3);

        // Somebody else is not held up, and the wait ends.
        using var other = Browser("8.8.4.4");
        (await LoginAsync(other, "LAB\\alice", "alice's password")).Should().Be("/");
        _clock.Advance(TimeSpan.FromMinutes(21));
        (await LoginAsync(other, "bob", "bob's password")).Should().Be("/");
    }

    [Fact]
    public async Task A_domain_that_is_away_uses_up_no_tries()
    {
        _domain.Threshold = 2;
        await ConnectAsync("Wondarr Users");
        using var browser = Browser();
        _domain.Failing = DomainFailure.Unreachable;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            (await FailureAsync(browser, "bob", "bob's password")).Should().StartWith("The domain does not answer.");
        }

        _domain.Failing = null;
        (await LoginAsync(browser, "bob", "bob's password")).Should().Be("/");
    }

    [Fact]
    public async Task Another_site_cannot_make_a_browser_guess()
    {
        await ConnectAsync("Wondarr Users");
        using var browser = Browser();
        browser.DefaultRequestHeaders.Add("Sec-Fetch-Site", "cross-site");

        using var response = await PostLoginAsync(browser, "bob", "bob's password", string.Empty);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _domain.Tried.Should().BeEmpty();
    }

    [Fact]
    public async Task A_session_ends_with_the_account_the_password_or_the_group()
    {
        await ConnectAsync("Wondarr Users");
        Action<FakeDomain.Person>[] changes =
        [
            person => person.IsActive = false,
            person => person.PasswordSet++,
            person => person.Groups.Clear(),
        ];

        foreach (var (change, index) in changes.Select((change, index) => (change, index)))
        {
            var person = _domain.AddPerson($"person{index}", "a password", "Wondarr Users");
            using var browser = Browser($"8.8.1.{index}");
            (await LoginAsync(browser, person.Name, "a password")).Should().Be("/");
            change(person);

            (await ApiAsync(browser)).Should().Be(HttpStatusCode.OK, "the domain is asked every 15 minutes");
            _clock.Advance(DomainSignInService.CheckEvery + TimeSpan.FromSeconds(1));
            (await ApiAsync(browser)).Should().Be(HttpStatusCode.Unauthorized);
        }
    }

    [Fact]
    public async Task A_session_goes_on_for_a_day_while_the_domain_is_away()
    {
        await ConnectAsync("Wondarr Users");
        using var browser = Browser();
        (await LoginAsync(browser, "bob", "bob's password")).Should().Be("/");
        _domain.Failing = DomainFailure.Unreachable;

        _clock.Advance(TimeSpan.FromHours(23));
        (await ApiAsync(browser)).Should().Be(HttpStatusCode.OK);
        _clock.Advance(TimeSpan.FromHours(2));
        (await ApiAsync(browser)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Taking_a_group_off_the_list_or_leaving_ends_the_sessions_at_once()
    {
        _domain.AddGroup("Others");
        await ConnectAsync("Wondarr Users", "Others");
        using var browser = Browser();
        (await LoginAsync(browser, "bob", "bob's password")).Should().Be("/");

        await AllowAsync("Wondarr Users", "Others", "mallory");
        (await ApiAsync(browser)).Should().Be(HttpStatusCode.OK, "adding somebody ends nothing");
        await AllowAsync("Others");
        (await ApiAsync(browser)).Should().Be(HttpStatusCode.Unauthorized);

        await AllowAsync("Others", "bob");
        (await LoginAsync(browser, "bob", "bob's password")).Should().Be("/");
        using var admin = Admin(https: true);
        using (var left = await admin.PostAsJsonAsync(Uri(Settings + "/leave"), new { }))
        {
            left.StatusCode.Should().Be(HttpStatusCode.OK);
            (await left.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("connected").GetBoolean().Should().BeFalse();
        }

        (await ApiAsync(browser)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_domain_session_may_not_change_who_gets_in()
    {
        await ConnectAsync("Wondarr Users");
        using var browser = Browser();
        await LoginAsync(browser, "bob", "bob's password");

        foreach (var (method, path) in new[]
        {
            (HttpMethod.Get, Settings), (HttpMethod.Put, Settings), (HttpMethod.Post, Settings + "/join"), (HttpMethod.Post, Settings + "/command"),
            (HttpMethod.Post, Settings + "/connect"), (HttpMethod.Post, Settings + "/hosts"), (HttpMethod.Post, Settings + "/test"),
            (HttpMethod.Get, Settings + "/directory"), (HttpMethod.Post, Settings + "/leave"), (HttpMethod.Put, "/api/v1/auth/user"), (HttpMethod.Get, "/api/v1/config/proxy-sign-in"),
        })
        {
            using var request = Web(method, path);
            request.Content = method == HttpMethod.Get ? null : JsonContent.Create(new { });
            using var response = await browser.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{method} {path}");
        }

        using var bootstrap = await browser.GetAsync(Uri("/initialize.json"));
        (await bootstrap.Content.ReadAsStringAsync()).Should().NotContain(_factory.ApiKey);
    }

    [Fact]
    public async Task The_allowed_list_takes_only_names_that_mean_one_thing()
    {
        await ConnectAsync("Wondarr Users");
        using var admin = Admin();

        foreach (var (names, message) in new[]
        {
            (Array.Empty<string>(), "Add at least one group or user."),
            (["Wondarr Users", "nobody"], "nobody is not a user or security group of lab.test."),
            (["OTHER\\bob"], "is not a user or security group of lab.test."),
        })
        {
            using var response = await admin.PutAsJsonAsync(Uri(Settings), new { allowed = names, windowsSignIn = false });
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await response.Content.ReadAsStringAsync()).Should().Contain(message);
        }
    }

    [Fact]
    public async Task The_groups_and_users_of_the_domain_can_be_picked()
    {
        await ConnectAsync("Wondarr Users");
        _domain.AddGroup("Family");
        _domain.AddGroup("All users");
        using var admin = Admin();

        (await BrowseAsync(admin, string.Empty)).Select(match => match.Name)
            .Should().Equal(["All users", "Family", "Wondarr Users", "alice", "bob", "mallory"], "groups come first, and the controllers' own are left out");
        (await BrowseAsync(admin, "%20LAB%5Cal%20")).Select(match => match.Name).Should().Equal("All users", "alice", "mallory");
        (await BrowseAsync(admin, "OTHER%5Calice")).Should().BeEmpty();
        (await BrowseAsync(admin, new string('a', 300))).Should().BeEmpty();

        // What was picked is saved by its identifier, which stays the same when the domain renames it.
        var family = (await BrowseAsync(admin, "fam")).Single();
        using var saved = await admin.PutAsJsonAsync(Uri(Settings), new { allowed = new[] { family.Sid }, windowsSignIn = false });
        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("allowed")[0].GetProperty("name").GetString().Should().Be("Family");

        _domain.Failing = DomainFailure.Unreachable;
        using var away = await admin.GetAsync(Uri(Settings + "/directory"));
        away.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await away.Content.ReadAsStringAsync()).Should().Contain("The domain controller does not answer.");
    }

    [Fact]
    public async Task The_test_says_what_is_missing()
    {
        await ConnectAsync("Wondarr Users");
        using var admin = Admin();

        (await TestAsync(admin)).Should().Equal("controller True ", "account True ", "allowed True ", "hosts True ");
        _domain.Failing = DomainFailure.Unreachable;
        (await TestAsync(admin)).Should().Equal("controller False Unreachable");
        _domain.Failing = DomainFailure.NotAllowed;
        (await TestAsync(admin)).Should().Equal("controller True ", "account False NotAllowed");
    }

    [Fact]
    public async Task The_health_page_says_when_the_domain_stops_working()
    {
        (await HealthAsync()).Should().Be("ok Sign-in OK");
        await ConnectAsync("Wondarr Users");
        (await HealthAsync()).Should().Be("ok Sign-in OK");
        _domain.Failing = DomainFailure.Unreachable;
        (await HealthAsync()).Should().StartWith("warning No domain controller of lab.test answers.");
        _domain.Failing = DomainFailure.WrongPassword;
        (await HealthAsync()).Should().StartWith("error lab.test no longer accepts Wondarr's account WONDARR$.");
    }

    [Fact]
    public async Task Windows_sign_in_asks_for_a_ticket_and_then_works_by_itself()
    {
        await ConnectAsync("Wondarr Users");
        await AllowAsync(windows: true, "Wondarr Users");
        using var browser = Browser();

        // The first time it waits for a click.
        (await PageAsync(browser, "/login?returnUrl=/songs")).Should()
            .Contain("Sign in with Windows").And.Contain("name=\"returnUrl\" value=\"/songs\"");
        using (var asked = await browser.GetAsync(Uri("/login/windows?returnUrl=/songs")))
        {
            asked.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            asked.Headers.WwwAuthenticate.ToString().Should().Be("Negotiate");
            (await asked.Content.ReadAsStringAsync()).Should().Contain("Windows sign-in did not work.").And.Contain("name=\"password\"");
        }

        (await TicketAsync(browser, FakeDomain.Ticket("bob", Host), "/songs")).Should().Be("/songs");
        (await ApiAsync(browser)).Should().Be(HttpStatusCode.OK);
        (await ManagesAccessAsync(browser)).Should().BeFalse();

        // From then on the login page goes there by itself, except after signing out.
        await AllowAsync(windows: true, "bob");
        (await LocationAsync(browser, "/login?returnUrl=/songs")).Should().Be("/login/windows?returnUrl=%2Fsongs");
        (await TicketAsync(browser, FakeDomain.Ticket("bob", Host))).Should().Be("/");
        (await LocationAsync(browser, "/logout")).Should().Be("/");
        (await PageAsync(browser, "/login")).Should().Contain("Sign in with Windows");
    }

    [Fact]
    public async Task A_bad_ticket_ends_at_the_login_form_and_not_in_a_circle()
    {
        await ConnectAsync("Wondarr Users");
        await AllowAsync(windows: true, "Wondarr Users");
        using var browser = Browser();
        await TicketAsync(browser, FakeDomain.Ticket("bob", Host));
        await AllowAsync(windows: true, "LAB\\alice");

        (await TicketAsync(browser, FakeDomain.Ticket("bob", Host))).Should().Contain("problem=NotAllowed");
        (await PageAsync(browser, "/login")).Should().Contain("Sign in with Windows", "it no longer goes there by itself");
        (await TicketAsync(browser, FakeDomain.Ticket("bob", "other.lab.test"))).Should().Contain("problem=Windows");
        (await TicketAsync(browser, "!!!")).Should().BeNull("something that is not base64 is asked again");
    }

    [Fact]
    public async Task Windows_sign_in_is_offered_only_where_it_can_work()
    {
        await ConnectAsync("Wondarr Users");
        using var browser = Browser();
        (await PageAsync(browser, "/login")).Should().NotContain("Sign in with Windows", "the switch is off");
        await AllowAsync(windows: true, "Wondarr Users");

        (await PageAsync(browser, "/login")).Should().Contain("Sign in with Windows");
        using var http = Browser(https: false);
        (await PageAsync(http, "/login")).Should().NotContain("Sign in with Windows");
        using var elsewhere = Browser(host: "192.168.1.5");
        (await PageAsync(elsewhere, "/login")).Should().NotContain("Sign in with Windows");
        using var phone = Browser(agent: "Mozilla/5.0 (iPhone; CPU iPhone OS 19_0 like Mac OS X) Mobile/15E148");
        (await PageAsync(phone, "/login")).Should().NotContain("Sign in with Windows");
        (await LocationAsync(phone, "/login/windows")).Should().Be("/login");
    }

    [Fact]
    public async Task While_the_command_password_counts_no_ticket_does()
    {
        await SetOwnLoginAsync();
        using var admin = Admin(https: true);
        using var made = await admin.PostAsJsonAsync(Uri(Settings + "/command"), new { domain = "lab.test", hosts = OwnHost });
        var command = (await made.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("command").GetString()!;
        _domain.RunCommand(command);
        _domain.OtherComputer = Host;

        using (var taken = await admin.PostAsync(Uri(Settings + "/connect"), null))
        {
            (await taken.Content.ReadAsStringAsync()).Should().Contain($"{Host} belongs to OTHER$.");
        }

        _domain.OtherComputer = null;
        _domain.AllowsPasswordChange = false;
        using (var connected = await admin.PostAsync(Uri(Settings + "/connect"), null))
        {
            connected.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await AllowAsync(windows: true, "Wondarr Users");
        using var browser = Browser();
        (await PageAsync(browser, "/login")).Should().NotContain("Sign in with Windows");
        (await TicketAsync(browser, FakeDomain.Ticket("bob", Host))).Should().Be("/login");
        (await TestAsync(admin)).Should().Contain("account False CommandPassword");
        (await HealthAsync()).Should().StartWith("warning lab.test does not let Wondarr change the password");

        _domain.AllowsPasswordChange = true;
        (await TestAsync(admin)).Should().Contain("account True ");
        (await TicketAsync(browser, FakeDomain.Ticket("bob", Host))).Should().Be("/");
    }

    [Fact]
    public async Task A_link_elsewhere_does_not_undo_signing_out()
    {
        await ConnectAsync("Wondarr Users");
        await AllowAsync(windows: true, "Wondarr Users");
        using var browser = Browser();
        await TicketAsync(browser, FakeDomain.Ticket("bob", Host));
        await LocationAsync(browser, "/logout");

        browser.DefaultRequestHeaders.Add("Sec-Fetch-Site", "cross-site");
        (await LocationAsync(browser, "/login/windows")).Should().Be("/login");
        browser.DefaultRequestHeaders.Remove("Sec-Fetch-Site");
        browser.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        (await TicketAsync(browser, FakeDomain.Ticket("bob", Host))).Should().Be("/");
    }

    [Fact]
    public async Task Many_browsers_behind_one_proxy_can_sign_in_with_windows_at_once()
    {
        await ConnectAsync("Wondarr Users");
        await AllowAsync(windows: true, "Wondarr Users");

        for (var number = 0; number < 25; number++)
        {
            using var browser = Browser("192.168.1.2");
            (await TicketAsync(browser, FakeDomain.Ticket("bob", Host))).Should().Be("/");
        }
    }

    [Fact]
    public async Task Spaces_around_wondarrs_own_name_do_not_send_its_password_to_the_domain()
    {
        await ConnectAsync("Wondarr Users");
        using var browser = Browser();

        await FailureAsync(browser, " alice ", OwnPassword);

        _domain.Tried.Should().BeEmpty();
    }

    [Fact]
    public void Tries_spread_over_the_window_do_not_add_up_to_a_lockout()
    {
        // A domain forgets nothing until the whole window has passed since the last wrong password.
        var attempts = new PasswordAttempts(_clock);
        var policy = new LockoutPolicy(5, TimeSpan.FromMinutes(30));

        foreach (var wait in new[] { 0, 10, 10, 9 })
        {
            _clock.Advance(TimeSpan.FromMinutes(wait));
            attempts.Take("S-1", policy).Should().BeNull();
        }

        _clock.Advance(TimeSpan.FromMinutes(2));
        attempts.Take("S-1", policy)!.Value.Should().BeCloseTo(TimeSpan.FromMinutes(28), TimeSpan.FromSeconds(10));
        _clock.Advance(TimeSpan.FromMinutes(29));
        attempts.Take("S-1", policy).Should().BeNull();

        // Wrong passwords typed elsewhere, or before a restart, count too.
        attempts.Take("S-2", policy with { AlreadyWrong = 4 }).Should().Be(TimeSpan.FromMinutes(30));
        attempts.Take("S-2", policy with { AlreadyWrong = 3 }).Should().BeNull();
    }

    [Fact]
    public void Many_tries_at_once_do_not_slip_past_the_limit()
    {
        var attempts = new PasswordAttempts(_clock);
        var policy = new LockoutPolicy(5, TimeSpan.FromMinutes(30));

        var taken = Enumerable.Range(0, 200).AsParallel().Count(_ => attempts.Take("S-1", policy) is null);

        taken.Should().Be(4);
        attempts.Forgive("S-1");
        attempts.Take("S-1", policy).Should().BeNull();
    }

    public void Dispose() => _factory.Dispose();

    private static Uri Uri(string path) => new(path, UriKind.Relative);

    private static object JoinBody() => new
    {
        domain = "lab.test",
        adminUsername = "LAB\\admin",
        adminPassword = FakeDomain.AdminPassword,
        hosts = new[] { Host },
    };

    private static Task<HttpResponseMessage> PostLoginAsync(HttpClient browser, string name, string password, string returnUrl) =>
        browser.PostAsync(
            Uri("/login?returnUrl=" + System.Uri.EscapeDataString(returnUrl)),
            new FormUrlEncodedContent(new Dictionary<string, string> { ["username"] = name, ["password"] = password }));

    private static async Task<string> LoginAsync(HttpClient browser, string name, string password, string returnUrl = "")
    {
        using var response = await PostLoginAsync(browser, name, password, returnUrl);
        response.StatusCode.Should().Be(HttpStatusCode.Found);

        return response.Headers.Location!.ToString();
    }

    /// <summary>The words the login page shows after a failed sign-in.</summary>
    private static async Task<string> FailureAsync(HttpClient browser, string name, string password)
    {
        var location = await LoginAsync(browser, name, password);
        location.Should().Contain("loginFailed=true");
        var page = await PageAsync(browser, location);

        return WebUtility.HtmlDecode(page.Split("<p class=\"error\">")[1].Split("</p>")[0]);
    }

    private static async Task<string> PageAsync(HttpClient browser, string path)
    {
        using var response = await browser.GetAsync(Uri(path));
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<string?> LocationAsync(HttpClient browser, string path)
    {
        using var response = await browser.GetAsync(Uri(path));

        return response.Headers.Location?.ToString();
    }

    private static async Task<string?> TicketAsync(HttpClient browser, string ticket, string returnUrl = "/")
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Uri("/login/windows?returnUrl=" + System.Uri.EscapeDataString(returnUrl)));
        request.Headers.TryAddWithoutValidation("Authorization", "Negotiate " + ticket);
        using var response = await browser.SendAsync(request);

        return response.Headers.Location?.ToString();
    }

    private async Task<string> HealthAsync()
    {
        using var admin = Admin();

        // 503 when something is wrong, with the same body.
        using var response = await admin.GetAsync(Uri("/api/v1/health?refresh=true"));
        var entries = await response.Content.ReadFromJsonAsync<JsonElement>();
        var entry = entries.EnumerateArray().Single(item => item.GetProperty("source").GetString() == nameof(SignInHealthCheck));

        return $"{entry.GetProperty("type").GetString()} {entry.GetProperty("message").GetString()}";
    }

    private static async Task<bool> ManagesAccessAsync(HttpClient browser)
    {
        using var response = await browser.GetAsync(Uri("/initialize.json"));

        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("managesAccess").GetBoolean();
    }

    private static async Task<List<(string Name, string Sid)>> BrowseAsync(HttpClient admin, string term)
    {
        var found = await admin.GetFromJsonAsync<JsonElement>(Uri($"{Settings}/directory?term={term}"));

        return [.. found.EnumerateArray().Select(match => (match.GetProperty("name").GetString()!, match.GetProperty("sid").GetString()!))];
    }

    private static async Task<List<string>> TestAsync(HttpClient admin)
    {
        using var response = await admin.PostAsync(Uri(Settings + "/test"), null);

        return [.. (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray()
            .Select(item => $"{item.GetProperty("name").GetString()} {item.GetProperty("ok").GetBoolean()} {item.GetProperty("problem").GetString()}")];
    }

    private HttpClient Admin(bool https = false)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", _factory.ApiKey);

        if (https)
        {
            client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        }

        return client;
    }

    private HttpClient Browser(string address = "8.8.8.8", bool https = true, string host = Host, string agent = Desktop)
    {
        // Cookies marked Secure only come back over https, so the client's own address has to say so too.
        var client = _factory.CreateClient(
            new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                BaseAddress = new Uri((https ? "https://" : "http://") + host),
            },
            address);
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", agent);

        return client;
    }

    private HttpRequestMessage Web(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, Uri(path));
        request.Headers.Add(WebSessionAuthenticationHandler.HeaderName, _factory.Services.GetRequiredService<WebClientTokens>().Create());

        return request;
    }

    private async Task<HttpStatusCode> ApiAsync(HttpClient browser)
    {
        using var response = await browser.SendAsync(Web(HttpMethod.Get, "/api/v1/system/status"));

        return response.StatusCode;
    }

    private async Task SetOwnLoginAsync()
    {
        using var admin = Admin();
        using var response = await admin.PutAsJsonAsync(Uri("/api/v1/auth/user"), new { username = OwnName, password = OwnPassword });
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    private Task AllowAsync(params string[] names) => AllowAsync(windows: false, names);

    private async Task AllowAsync(bool windows, params string[] names)
    {
        using var admin = Admin();
        using var response = await admin.PutAsJsonAsync(Uri(Settings), new { allowed = names, windowsSignIn = windows });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private async Task ConnectAsync(params string[] allowed)
    {
        await SetOwnLoginAsync();
        using var admin = Admin(https: true);
        using var joined = await admin.PostAsJsonAsync(Uri(Settings + "/join"), JoinBody());
        joined.StatusCode.Should().Be(HttpStatusCode.OK, await joined.Content.ReadAsStringAsync());
        await AllowAsync(allowed);
    }

    /// <summary>The real clock, some way ahead.</summary>
    private sealed class ShiftedClock : TimeProvider
    {
        private TimeSpan _ahead;

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _ahead;

        public void Advance(TimeSpan by) => _ahead += by;
    }
}
