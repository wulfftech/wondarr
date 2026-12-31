using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wondarr.Api.Authentication;
using Xunit;
using static Wondarr.Api.Tests.UserSession;

namespace Wondarr.Api.Tests;

/// <summary>Users with a Wondarr password: making and changing them, what ends a session, and the links to choose a password.</summary>
public sealed class UserApiTests : IAsyncLifetime
{
    private const string Users = "/api/v1/user";
    private const string NewPassword = "a password of my own";

    private static readonly string[] Shown = ["name", "username", "access", "ownAccess"];

    private readonly ShiftedClock _clock = new();
    private WondarrAppFactory _factory = null!;

    public async Task InitializeAsync() => _factory = await CreateFactoryAsync(services =>
    {
        services.RemoveAll<TimeProvider>();
        services.AddSingleton<TimeProvider>(_clock);
    });

    public Task DisposeAsync()
    {
        _factory.Dispose();

        return Task.CompletedTask;
    }

    [Fact]
    public async Task The_list_says_who_is_who()
    {
        await _factory.AddUserAsync("bob", "read");
        using var bob = await _factory.SignedInAsync("bob");
        using var admin = await _factory.SignedInAsync(AdminName);

        (await bob.WhoAsync()).Should().Be("bob read local no key");
        (await admin.WhoAsync()).Should().Be("admin admin local key");
        var users = (await admin.GetFromJsonAsync<JsonElement>(UserSession.Uri(Users))).EnumerateArray().ToList();

        users.Select(user => string.Join(' ', Shown.Select(field => user.GetProperty(field).GetString())))
            .Should().Equal("admin admin admin admin", "bob bob read read");
        users.Select(user => user.GetProperty("isLastAdmin").GetBoolean()).Should().Equal(true, false);
        users.Should().OnlyContain(user => user.GetProperty("hasPassword").GetBoolean() && user.GetProperty("enabled").GetBoolean());
        users[1].GetProperty("lastSignInAt").GetDateTime().Should().BeAfter(DateTime.UtcNow.AddMinutes(-5));
        users[1].GetProperty("domainName").ValueKind.Should().Be(JsonValueKind.Null);
        users[1].EnumerateObject().Select(field => field.Name).Should().NotContain(["hash", "salt", "sessionStamp"]);
    }

    [Fact]
    public async Task A_lowered_user_is_held_to_it_at_their_next_request_and_stays_signed_in()
    {
        var id = await _factory.AddUserAsync("maria", "admin");
        using var maria = await _factory.SignedInAsync("maria");
        (await maria.StatusAsync(Users)).Should().Be(HttpStatusCode.OK);

        await ChangeAsync(id, new { access = "manage" });
        (await maria.StatusAsync(Users)).Should().Be(HttpStatusCode.Forbidden);
        (await maria.StatusAsync("/api/v1/queue")).Should().Be(HttpStatusCode.OK);
        (await maria.WhoAsync()).Should().Be("maria manage local no key");

        await ChangeAsync(id, new { access = "read" });
        (await maria.StatusAsync("/api/v1/queue")).Should().Be(HttpStatusCode.Forbidden);
        (await maria.StatusAsync("/api/v1/song")).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_disabled_or_removed_user_is_out_at_their_next_request_for_good()
    {
        var bob = await _factory.AddUserAsync("bob", "read");
        var carol = await _factory.AddUserAsync("carol", "read");
        using var asBob = await _factory.SignedInAsync("bob");
        using var asCarol = await _factory.SignedInAsync("carol");

        await ChangeAsync(bob, new { enabled = false });
        (await asBob.StatusAsync("/api/v1/song")).Should().Be(HttpStatusCode.Unauthorized);
        (await asBob.LoginAsync("bob", UserSession.Password)).Should().Contain("loginFailed=true");
        await ChangeAsync(bob, new { enabled = true });
        (await asBob.StatusAsync("/api/v1/song")).Should().Be(HttpStatusCode.Unauthorized, "the old session does not come back");
        (await asBob.LoginAsync("bob", UserSession.Password)).Should().Be("/");

        (await SendAsync(HttpMethod.Delete, $"{Users}/{carol}")).Status.Should().Be(HttpStatusCode.NoContent);
        (await asCarol.StatusAsync("/api/v1/song")).Should().Be(HttpStatusCode.Unauthorized);
        (await SendAsync(HttpMethod.Delete, $"{Users}/{carol}")).Status.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Two_admins_who_remove_each_other_at_once_leave_one()
    {
        var first = (await UsersAsync()).Single().GetProperty("id").GetInt64();
        var second = await _factory.AddUserAsync("second", "admin");

        var results = await Task.WhenAll(
            Task.Run(() => SendAsync(HttpMethod.Delete, $"{Users}/{first}")),
            Task.Run(() => SendAsync(HttpMethod.Put, $"{Users}/{second}", new { access = "read" })));

        var refused = results.Where(result => result.Status == HttpStatusCode.Conflict).Should().ContainSingle().Subject;
        refused.Body.GetProperty("title").GetString().Should().Be("The last Admin with a Wondarr password has to stay one.");
        (await UsersAsync()).Count(user => user.GetProperty("isLastAdmin").GetBoolean()).Should().Be(1);
    }

    [Fact]
    public async Task A_value_that_cannot_be_used_is_named()
    {
        var bob = await _factory.AddUserAsync("bob", "read");

        foreach (var (method, path, body, field) in new (HttpMethod, string, object, string)[]
        {
            (HttpMethod.Post, Users, new { username = " ", access = "read" }, "username"),
            (HttpMethod.Post, Users, new { username = new string('x', 65), access = "read" }, "username"),
            (HttpMethod.Post, Users, new { username = "ADMIN", access = "read" }, "username"),
            (HttpMethod.Post, Users, new { username = "carol" }, "access"),
            (HttpMethod.Post, Users, new { username = "carol", access = 7 }, "access"),
            (HttpMethod.Post, Users, new { username = "carol", access = "read", password = "short" }, "password"),
            (HttpMethod.Put, $"{Users}/{bob}", new { username = "admin" }, "username"),
            (HttpMethod.Put, $"{Users}/{bob}", new { access = 0 }, "access"),
            (HttpMethod.Put, $"{Users}/{bob}", new { inheritAccess = true }, "inheritAccess"),
            (HttpMethod.Put, $"{Users}/{bob}", new { inheritAccess = true, access = "admin" }, "inheritAccess"),
        })
        {
            var (status, answer) = await SendAsync(method, path, body);
            status.Should().Be(HttpStatusCode.BadRequest, field);
            answer.GetProperty("errors").TryGetProperty(field, out _).Should().BeTrue(field);
        }

        (await UsersAsync()).Should().HaveCount(2);
        (await SendAsync(HttpMethod.Put, $"{Users}/999", new { enabled = true })).Status.Should().Be(HttpStatusCode.NotFound);
        (await SendAsync(HttpMethod.Post, $"{Users}/{bob}/domain", new { sid = "S-1-5-21-1-2-3-4", keepPassword = true })).Body
            .GetProperty("title").GetString().Should().Be("Connect to a domain first.");
        (await SendAsync(HttpMethod.Delete, $"{Users}/{bob}/domain")).Status.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task More_than_one_user_needs_the_login_everywhere()
    {
        using var open = new WondarrAppFactory(TestConfiguration.Of(("Server:AuthRequired", "DisabledForLocalAddresses")));
        using var key = open.WithKey();

        using var response = await key.PostAsJsonAsync(UserSession.Uri(Users), new { username = "bob", access = "read" });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Require the login everywhere first.");
    }

    [Fact]
    public async Task Somebody_who_may_read_changes_their_own_login_and_nobody_elses()
    {
        await _factory.AddUserAsync("bob", "read");
        using var bob = await _factory.SignedInAsync("bob");
        using var elsewhere = await _factory.SignedInAsync("bob");
        using var admin = await _factory.SignedInAsync(AdminName);

        using (var taken = await bob.PutAsJsonAsync(UserSession.Uri("/api/v1/auth/user"), new { username = AdminName, password = NewPassword }))
        {
            taken.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        using (var changed = await bob.PutAsJsonAsync(UserSession.Uri("/api/v1/auth/user"), new { username = "robert", password = NewPassword }))
        {
            changed.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        (await bob.WhoAsync()).Should().Be("robert read local no key");
        (await elsewhere.StatusAsync("/api/v1/song")).Should().Be(HttpStatusCode.Unauthorized);
        (await admin.WhoAsync()).Should().Be("admin admin local key");
        (await bob.GetStringAsync(UserSession.Uri("/api/v1/auth/user"))).Should().Be("{\"configured\":true,\"username\":\"robert\"}");
        using var key = _factory.WithKey();
        (await key.GetStringAsync(UserSession.Uri("/api/v1/auth/user"))).Should().Be("{\"configured\":true,\"username\":\"admin\"}");
    }

    [Fact]
    public async Task A_link_lets_a_new_user_choose_a_password_once()
    {
        var (status, made) = await SendAsync(HttpMethod.Post, Users, new { username = "<b>bob", access = "read" });
        status.Should().Be(HttpStatusCode.OK);
        made.GetProperty("user").GetProperty("hasPassword").GetBoolean().Should().BeFalse();
        var link = made.GetProperty("passwordLink");
        link.GetProperty("expiresAt").GetDateTimeOffset().Should().BeCloseTo(_clock.GetUtcNow().AddDays(7), TimeSpan.FromMinutes(1));
        var url = link.GetProperty("url").GetString()!;
        url.Should().StartWith("/login/password?token=");
        using var bob = _factory.Browser();

        using (var page = await bob.GetAsync(UserSession.Uri(url)))
        {
            page.StatusCode.Should().Be(HttpStatusCode.OK);
            page.Headers.CacheControl!.NoStore.Should().BeTrue();
            var html = await page.Content.ReadAsStringAsync();
            html.Should().Contain("Choose a password").And.Contain("value=\"&lt;b&gt;bob\" readonly").And.Contain("action=\"/login/password\"");
        }

        (await ChooseAsync(bob, url, "short", "short")).Should().Be((HttpStatusCode.BadRequest, "The password must be at least 8 characters."));
        (await ChooseAsync(bob, url, NewPassword, "another one")).Should().Be((HttpStatusCode.BadRequest, "The two passwords do not match."));
        (await ChooseAsync(bob, url, NewPassword, NewPassword)).Status.Should().Be(HttpStatusCode.Found);
        (await bob.WhoAsync()).Should().Be("<b>bob read local no key");

        var dead = (HttpStatusCode.Gone, "This link does not work any more. Ask an Admin for a new one.");
        (await ChooseAsync(bob, url, "somebody else's", "somebody else's")).Should().Be(dead);
        (await bob.StatusAsync(url)).Should().Be(HttpStatusCode.Gone);
        (await bob.StatusAsync("/login/password")).Should().Be(HttpStatusCode.Gone);
        (await bob.StatusAsync("/login/password?token=made-up")).Should().Be(HttpStatusCode.Gone);
        using var again = _factory.Browser();
        (await again.LoginAsync("<b>bob", NewPassword)).Should().Be("/");
    }

    [Fact]
    public async Task A_reset_link_leaves_the_old_password_until_it_is_used_and_ends_with_the_week_or_the_user()
    {
        var bob = await _factory.AddUserAsync("bob", "read");
        using var signedIn = await _factory.SignedInAsync("bob");
        using var visitor = _factory.Browser();

        var used = await LinkAsync(bob);
        (await visitor.LoginAsync("bob", UserSession.Password)).Should().Be("/", "nothing has changed yet");
        (await signedIn.StatusAsync("/api/v1/song")).Should().Be(HttpStatusCode.OK);
        var other = await LinkAsync(bob);
        (await ChooseAsync(visitor, used, NewPassword, NewPassword)).Status.Should().Be(HttpStatusCode.Found);
        (await visitor.LoginAsync("bob", UserSession.Password)).Should().Contain("loginFailed=true");
        (await signedIn.StatusAsync("/api/v1/song")).Should().Be(HttpStatusCode.Unauthorized);
        (await visitor.StatusAsync(other)).Should().Be(HttpStatusCode.Gone, "using one ends them all");

        var late = await LinkAsync(bob);
        _clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1));
        (await visitor.StatusAsync(late)).Should().Be(HttpStatusCode.OK);
        _clock.Advance(TimeSpan.FromMinutes(2));
        (await visitor.StatusAsync(late)).Should().Be(HttpStatusCode.Gone);
        (await ChooseAsync(visitor, late, NewPassword, NewPassword)).Status.Should().Be(HttpStatusCode.Gone);

        var disabled = await LinkAsync(bob);
        await ChangeAsync(bob, new { enabled = false });
        (await visitor.StatusAsync(disabled)).Should().Be(HttpStatusCode.Gone);
        await ChangeAsync(bob, new { enabled = true });
        (await visitor.StatusAsync(disabled)).Should().Be(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task Of_two_uses_of_a_link_at_once_one_counts()
    {
        var bob = await _factory.AddUserAsync("bob", "read", password: null);
        var url = await LinkAsync(bob);
        using var one = _factory.Browser();
        using var two = _factory.Browser();

        var results = await Task.WhenAll(
            Task.Run(() => ChooseAsync(one, url, "the first password", "the first password")),
            Task.Run(() => ChooseAsync(two, url, "the other password", "the other password")));

        results.Select(result => result.Status).Should().BeEquivalentTo([HttpStatusCode.Found, HttpStatusCode.Gone]);
    }

    [Fact]
    public async Task Choosing_a_password_is_limited_like_a_login_and_only_from_wondarrs_own_page()
    {
        var url = await LinkAsync(await _factory.AddUserAsync("bob", "read", password: null));
        using var visitor = _factory.Browser();
        using (var foreign = new HttpRequestMessage(HttpMethod.Post, UserSession.Uri("/login/password")) { Content = Form(url, NewPassword, NewPassword) })
        {
            foreign.Headers.Add("Origin", "https://evil.example");
            using var refused = await visitor.SendAsync(foreign);
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        for (var attempt = 1; attempt < 10; attempt++)
        {
            (await ChooseAsync(visitor, "x?token=made-up", NewPassword, NewPassword)).Status.Should().Be(HttpStatusCode.Gone);
        }

        using var limited = await visitor.PostAsync(UserSession.Uri("/login/password/"), Form(url, NewPassword, NewPassword));
        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await limited.Content.ReadAsStringAsync()).Should().Contain("Too many sign-in attempts.").And.NotContain("<form");
    }

    [Fact]
    public async Task A_link_is_no_use_to_another_instance_and_does_not_show_what_is_in_it()
    {
        var url = await LinkAsync(await _factory.AddUserAsync("bob", "read", password: null));
        using var other = await CreateFactoryAsync();
        await other.AddUserAsync("bob", "read", password: null);
        using var visitor = other.Browser();

        (await visitor.StatusAsync(url)).Should().Be(HttpStatusCode.Gone);
        url.Should().NotContain("bob");
    }

    private static FormUrlEncodedContent Form(string url, string password, string again) => new(new Dictionary<string, string>
    {
        ["token"] = System.Uri.UnescapeDataString(url.Split("token=")[1]),
        ["password"] = password,
        ["passwordAgain"] = again,
    });

    private static async Task<(HttpStatusCode Status, string Error)> ChooseAsync(HttpClient browser, string url, string password, string again)
    {
        using var response = await browser.PostAsync(UserSession.Uri("/login/password"), Form(url, password, again));
        var html = await response.Content.ReadAsStringAsync();
        var error = html.Contains("<p class=\"error\">", StringComparison.Ordinal)
            ? WebUtility.HtmlDecode(html.Split("<p class=\"error\">")[1].Split("</p>")[0])
            : string.Empty;

        return (response.StatusCode, error);
    }

    private async Task<string> LinkAsync(long id)
    {
        var (status, link) = await SendAsync(HttpMethod.Post, $"{Users}/{id}/password-link");
        status.Should().Be(HttpStatusCode.OK);

        return link.GetProperty("url").GetString()!;
    }

    private async Task ChangeAsync(long id, object change) =>
        (await SendAsync(HttpMethod.Put, $"{Users}/{id}", change)).Status.Should().Be(HttpStatusCode.OK);

    private async Task<List<JsonElement>> UsersAsync() => [.. (await SendAsync(HttpMethod.Get, Users)).Body.EnumerateArray()];

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpMethod method, string path, object? body = null)
    {
        using var key = _factory.WithKey();
        using var request = new HttpRequestMessage(method, UserSession.Uri(path)) { Content = body is null ? null : JsonContent.Create(body) };
        using var response = await key.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();

        return (response.StatusCode, text.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(text));
    }

    /// <summary>The real clock, some way ahead.</summary>
    private sealed class ShiftedClock : TimeProvider
    {
        private TimeSpan _ahead;

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _ahead;

        public void Advance(TimeSpan by) => _ahead += by;
    }
}
