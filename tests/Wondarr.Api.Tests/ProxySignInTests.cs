using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Wondarr.Api.Authentication;
using Wondarr.Api.Authentication.ProxySignIn;
using Wondarr.Api.Extensions;
using Wondarr.Core.Domain;
using Xunit;

namespace Wondarr.Api.Tests;

/// <summary>
/// Sign-in by a reverse proxy that names the person in a header: who gets in, that nobody can without the
/// proxy's key, what ends a session, and what such a session may not do.
/// </summary>
public sealed class ProxySignInTests : IDisposable
{
    private const string ProxyAddress = "192.168.1.2";
    private const string UserHeader = "Remote-User";
    private const string Username = "admin";
    private const string Password = "correct horse battery";
    private const string Settings = "/api/v1/config/proxy-sign-in";

    private readonly List<WondarrAppFactory> _factories = [];

    [Fact]
    public async Task A_person_the_proxy_names_goes_straight_in_and_lands_where_they_were_going()
    {
        using var factory = await CreateAsync("alice");
        using var browser = Browser(factory);

        using var response = await ThroughProxyAsync(factory, browser, "/login?returnUrl=%2Fsongs%3Fpage%3D2", "Alice");

        response.StatusCode.Should().Be(HttpStatusCode.Found);
        response.Headers.Location!.ToString().Should().Be("/songs?page=2");
        (await ApiStatusAsync(factory, browser, "Alice")).Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("/login")]
    [InlineData("/login?returnUrl=/login")]
    [InlineData("/login?returnUrl=/logout")]
    [InlineData("/login?returnUrl=/LOGIN/%3Fa=b")]
    [InlineData("/login?returnUrl=https://evil.example/")]
    public async Task It_never_goes_round_in_circles_or_to_another_site(string path)
    {
        using var factory = await CreateAsync("alice");
        using var browser = Browser(factory);

        using var response = await ThroughProxyAsync(factory, browser, path, "alice");

        response.StatusCode.Should().Be(HttpStatusCode.Found);
        response.Headers.Location!.ToString().Should().Be("/");
    }

    [Fact]
    public async Task The_name_counts_for_nothing_without_the_right_key()
    {
        using var factory = await CreateAsync("alice");

        foreach (var keys in new string[][] { [], ["wrong"], [KeyOf(factory), "wrong"], [KeyOf(factory).ToUpperInvariant()] })
        {
            using var browser = Browser(factory);
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/login", UriKind.Relative));
            request.Headers.Add(UserHeader, "alice");

            if (keys.Length > 0)
            {
                request.Headers.Add(ProxySignInService.KeyHeader, keys);
            }

            using var response = await browser.SendAsync(request);

            response.StatusCode.Should().Be(HttpStatusCode.OK, "the login page is shown");
            response.Headers.Contains("Set-Cookie").Should().BeFalse();
        }
    }

    [Theory]
    [InlineData("mallory")]
    [InlineData("alice,mallory")]
    [InlineData("alice@example.com")]
    public async Task Anyone_else_gets_the_login_page(string name)
    {
        using var factory = await CreateAsync("alice");
        using var browser = Browser(factory);

        using var response = await ThroughProxyAsync(factory, browser, "/login", name);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.Contains("Set-Cookie").Should().BeFalse();
        (await response.Content.ReadAsStringAsync()).Should().NotContain("Continue as");
    }

    [Fact]
    public async Task Two_name_headers_are_nobody()
    {
        using var factory = await CreateAsync("alice");
        using var browser = Browser(factory);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/login", UriKind.Relative));
        request.Headers.Add(ProxySignInService.KeyHeader, KeyOf(factory));
        request.Headers.Add(UserHeader, ["alice", "alice"]);

        using var response = await browser.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_name_alone_opens_nothing_but_the_login()
    {
        using var factory = await CreateAsync("alice");
        using var browser = Browser(factory);

        (await ApiStatusAsync(factory, browser, "alice")).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Taking_a_person_off_the_list_ends_their_session()
    {
        using var factory = await CreateAsync("alice", "bob");
        using var alice = await SignedInAsync(factory, "alice");
        using var bob = await SignedInAsync(factory, "bob");

        await SaveAsync(factory, enabled: true, "bob");

        (await ApiStatusAsync(factory, alice, "alice")).Should().Be(HttpStatusCode.Unauthorized);
        using (var again = await ThroughProxyAsync(factory, alice, "/login", "alice"))
        {
            again.StatusCode.Should().Be(HttpStatusCode.OK, "the login page is shown");
        }

        // Whoever stays is let in again without a click, and somebody put back on the list starts afresh.
        using (var stays = await ThroughProxyAsync(factory, bob, "/login", "bob"))
        {
            stays.StatusCode.Should().Be(HttpStatusCode.Found);
        }

        await SaveAsync(factory, enabled: true, "bob", "alice");
        (await ApiStatusAsync(factory, alice, "alice")).Should().Be(HttpStatusCode.Unauthorized);
        (await ApiStatusAsync(factory, bob, "bob")).Should().Be(HttpStatusCode.OK, "adding somebody ends nothing");
    }

    [Fact]
    public async Task It_all_works_under_a_url_base()
    {
        using var factory = await CreateAsync([("Server:AuthRequired", "Enabled"), ("Server:UrlBase", "/wondarr")], "alice");
        using var browser = Browser(factory);

        foreach (var (returnUrl, landing) in new[]
        {
            ("/wondarr/songs", "/wondarr/songs"),
            ("/wondarr/login", "/wondarr/"),
            ("/wondarr/logout/", "/wondarr/"),
            ("", "/wondarr/"),
        })
        {
            using var fresh = Browser(factory);
            using var response = await ThroughProxyAsync(factory, fresh, "/wondarr/login?returnUrl=" + Uri.EscapeDataString(returnUrl), "alice");
            response.StatusCode.Should().Be(HttpStatusCode.Found);
            response.Headers.Location!.ToString().Should().Be(landing);
        }

        using var logout = await ThroughProxyAsync(factory, browser, "/wondarr/logout", "alice");
        logout.Headers.GetValues("Set-Cookie").Should()
            .Contain(cookie => cookie.StartsWith("WondarrSignedOut=1", StringComparison.Ordinal) && cookie.Contains("path=/wondarr", StringComparison.OrdinalIgnoreCase) && cookie.Contains("max-age=60;", StringComparison.OrdinalIgnoreCase));
        using var page = await ThroughProxyAsync(factory, browser, "/wondarr/login", "alice");
        (await page.Content.ReadAsStringAsync()).Should().Contain("action=\"/wondarr/login/proxy\"");
    }

    [Fact]
    public async Task A_session_lasts_seven_days_and_use_does_not_extend_it()
    {
        using var factory = await CreateAsync("alice");
        using var browser = Browser(factory);

        using var response = await ThroughProxyAsync(factory, browser, "/login", "alice");

        var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith("WondarrAuth=", StringComparison.Ordinal));
        var options = factory.Services
            .GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>>()
            .Get("Forms");
        var ticket = options.TicketDataFormat.Unprotect(Uri.UnescapeDataString(cookie.Split('=', 2)[1].Split(';')[0]));
        ticket!.Properties.AllowRefresh.Should().BeFalse();
        ticket.Properties.ExpiresUtc.Should().BeCloseTo(DateTimeOffset.UtcNow.AddDays(7), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task Coming_back_with_a_click_needs_the_proxy_and_wondarrs_own_page()
    {
        using var factory = await CreateAsync("alice");
        using var browser = Browser(factory);

        using (var stranger = await ThroughProxyAsync(factory, browser, "/login/proxy", "mallory", method: HttpMethod.Post))
        {
            stranger.Headers.Location!.ToString().Should().Be("/login");
        }

        using (var noKey = await ThroughProxyAsync(factory, browser, "/login/proxy", "alice", "wrong", HttpMethod.Post))
        {
            noKey.Headers.Location!.ToString().Should().Be("/login");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/login/proxy", UriKind.Relative));
        request.Headers.Add(ProxySignInService.KeyHeader, KeyOf(factory));
        request.Headers.Add(UserHeader, "alice");
        request.Headers.Add("Origin", "https://evil.example");
        using var elsewhere = await browser.SendAsync(request);
        elsewhere.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Nobody_without_a_session_may_test_the_proxy()
    {
        using var factory = await CreateAsync("alice");
        using var stranger = Browser(factory);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/login/proxy/check", UriKind.Relative))
        {
            Content = JsonContent.Create(new { userHeader = UserHeader, probe = "made-up-0123456789abcdef" }),
        };

        using var response = await stranger.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Switching_off_ends_the_sessions_for_good()
    {
        using var factory = await CreateAsync("alice");
        using var alice = await SignedInAsync(factory, "alice");

        await SaveAsync(factory, enabled: false, "alice");
        (await ApiStatusAsync(factory, alice, "alice")).Should().Be(HttpStatusCode.Unauthorized);

        await PassCheckAsync(factory);
        await SaveAsync(factory, enabled: true, "alice");
        (await ApiStatusAsync(factory, alice, "alice")).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_new_key_ends_the_sessions_and_the_old_key()
    {
        using var factory = await CreateAsync("alice");
        using var alice = await SignedInAsync(factory, "alice");
        var oldKey = KeyOf(factory);

        using var admin = Admin(factory);
        using (var made = await admin.PostAsync(new Uri(Settings + "/key", UriKind.Relative), null))
        {
            made.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        KeyOf(factory).Should().NotBe(oldKey);
        (await ApiStatusAsync(factory, alice, "alice")).Should().Be(HttpStatusCode.Unauthorized);
        using var response = await ThroughProxyAsync(factory, alice, "/login", "alice", oldKey);
        response.StatusCode.Should().Be(HttpStatusCode.OK, "the login page is shown");
    }

    [Fact]
    public async Task A_different_person_at_the_proxy_replaces_the_session()
    {
        using var factory = await CreateAsync("alice", "bob");
        using var browser = await SignedInAsync(factory, "alice");

        (await ApiStatusAsync(factory, browser, "bob")).Should().Be(HttpStatusCode.Unauthorized);

        // A path the proxy lets through without a sign-in names nobody, and ends nothing.
        (await ApiStatusAsync(factory, browser, name: null)).Should().Be(HttpStatusCode.OK);

        using var response = await ThroughProxyAsync(factory, browser, "/login", "bob");
        response.StatusCode.Should().Be(HttpStatusCode.Found);
        (await ApiStatusAsync(factory, browser, "bob")).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task After_signing_out_the_page_waits_for_a_click()
    {
        using var factory = await CreateAsync("alice");
        using var browser = await SignedInAsync(factory, "alice");

        using (var logout = await ThroughProxyAsync(factory, browser, "/logout", "alice"))
        {
            logout.StatusCode.Should().Be(HttpStatusCode.Found);
        }

        using (var page = await ThroughProxyAsync(factory, browser, "/login", "alice"))
        {
            page.StatusCode.Should().Be(HttpStatusCode.OK);
            (await page.Content.ReadAsStringAsync()).Should().Contain("Continue as alice").And.Contain("action=\"/login/proxy\"");
        }

        using (var click = await ThroughProxyAsync(factory, browser, "/login/proxy", "alice", method: HttpMethod.Post))
        {
            click.StatusCode.Should().Be(HttpStatusCode.Found);
        }

        (await ApiStatusAsync(factory, browser, "alice")).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Somebody_who_may_read_never_gets_what_would_let_them_back_in()
    {
        using var factory = await CreateAsync("alice");
        using var alice = await SignedInAsync(factory, "alice");
        using var admin = Admin(factory);
        using var made = await admin.PostAsync(new Uri("/api/v1/system/backup", UriKind.Relative), null);
        var backup = (await made.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();

        using (var bootstrap = await alice.GetAsync(new Uri("/initialize.json", UriKind.Relative)))
        {
            var body = await bootstrap.Content.ReadAsStringAsync();
            body.Should().NotContain(factory.ApiKey);
            using var json = JsonDocument.Parse(body);
            json.RootElement.GetProperty("apiKey").ValueKind.Should().Be(JsonValueKind.Null);
            var user = json.RootElement.GetProperty("user");
            user.GetProperty("name").GetString().Should().Be("alice");
            user.GetProperty("access").GetString().Should().Be("read");
            user.GetProperty("source").GetString().Should().Be("proxy");
            user.GetProperty("hasPassword").GetBoolean().Should().BeFalse();
        }

        (HttpMethod Method, string Path, object? Body)[] refused =
        [
            (HttpMethod.Get, Settings, null),
            (HttpMethod.Put, Settings, new { enabled = true, userHeader = UserHeader, allowedUsers = new[] { new { name = "mallory", access = "admin" } } }),
            (HttpMethod.Post, Settings + "/key", null),
            (HttpMethod.Post, "/login/proxy/check", new { userHeader = UserHeader, probe = "made-up-0123456789abcdef" }),
            (HttpMethod.Put, "/api/v1/config/security", new { requireLocalHost = false }),
            (HttpMethod.Post, "/api/v1/config/security/require-login", null),
            (HttpMethod.Get, $"/api/v1/system/backup/{backup}/download", null),
            (HttpMethod.Post, $"/api/v1/system/backup/restore/{backup}", null),
            (HttpMethod.Post, "/api/v1/system/backup/restore/upload", null),
            (HttpMethod.Post, "/api/v1/system/download-token", new { path = $"/api/v1/system/backup/{backup}/download" }),
        ];

        foreach (var (method, path, body) in refused)
        {
            using var request = Web(factory, method, path);
            request.Content = body is null ? null : JsonContent.Create(body);
            using var response = await alice.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{method} {path}");
        }

        // They have no Wondarr password to change, and must not be able to make themselves one.
        using var password = Web(factory, HttpMethod.Put, "/api/v1/auth/user");
        password.Content = JsonContent.Create(new { username = "alice", password = "a password of mine" });
        using var conflict = await alice.SendAsync(password);
        conflict.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task The_level_on_the_list_counts_from_the_next_request()
    {
        using var factory = await CreateAsync("alice");
        using var alice = await SignedInAsync(factory, "Alice");
        (await ApiStatusAsync(factory, alice, "alice", "/api/v1/queue")).Should().Be(HttpStatusCode.Forbidden);

        await LevelAsync(factory, "manage");
        (await ApiStatusAsync(factory, alice, "alice", "/api/v1/queue")).Should().Be(HttpStatusCode.OK);
        await LevelAsync(factory, "admin");
        (await ApiStatusAsync(factory, alice, "alice", "/api/v1/user")).Should().Be(HttpStatusCode.OK);
        await LevelAsync(factory, "read");
        (await ApiStatusAsync(factory, alice, "alice", "/api/v1/queue")).Should().Be(HttpStatusCode.Forbidden);
        (await ApiStatusAsync(factory, alice, "alice")).Should().Be(HttpStatusCode.OK, "a level signs nobody out");

        static async Task LevelAsync(WondarrAppFactory factory, string access)
        {
            using var admin = Admin(factory);
            using var saved = await admin.PutAsJsonAsync(
                new Uri(Settings, UriKind.Relative),
                new { enabled = true, userHeader = UserHeader, allowedUsers = new[] { new { name = "alice", access } } });
            saved.StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task A_disabled_or_removed_user_sees_the_login_page_and_does_not_go_round_in_circles()
    {
        using var factory = await CreateAsync("alice", "bob");
        using var alice = await SignedInAsync(factory, "alice");
        using var admin = Admin(factory);
        var users = await admin.GetFromJsonAsync<JsonElement>(new Uri("/api/v1/user", UriKind.Relative));
        var id = users.EnumerateArray().Single(user => user.GetProperty("proxyName").GetString() == "alice").GetProperty("id").GetInt64();

        using (var disabled = await admin.PutAsJsonAsync(new Uri($"/api/v1/user/{id}", UriKind.Relative), new { enabled = false }))
        {
            disabled.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        (await ApiStatusAsync(factory, alice, "alice")).Should().Be(HttpStatusCode.Unauthorized);
        using (var page = await ThroughProxyAsync(factory, alice, "/login", "alice"))
        {
            page.StatusCode.Should().Be(HttpStatusCode.OK);
            (await page.Content.ReadAsStringAsync()).Should().Contain("This account may not use Wondarr.").And.NotContain("Continue as");
        }

        using (var click = await ThroughProxyAsync(factory, alice, "/login/proxy", "alice", method: HttpMethod.Post))
        {
            click.Headers.Location!.ToString().Should().Contain("problem=NotAllowed");
        }

        using (var removed = await admin.DeleteAsync(new Uri($"/api/v1/user/{id}", UriKind.Relative)))
        {
            removed.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        (await SettingsAsync(factory)).GetProperty("allowedUsers").EnumerateArray()
            .Select(user => user.GetProperty("name").GetString()).Should().Equal("bob");
        using var after = await ThroughProxyAsync(factory, alice, "/login", "alice");
        after.StatusCode.Should().Be(HttpStatusCode.OK, "the login page is shown");
    }

    [Fact]
    public void A_stored_list_from_before_there_were_levels_reads_as_read()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        var old = JsonSerializer.Deserialize<ProxySignInSettings>("{\"enabled\":true,\"allowedUsers\":[\"alice\",{\"name\":\"bob\"},{\"name\":\"eve\",\"access\":\"9\"}]}", options)!;
        var again = JsonSerializer.Deserialize<ProxySignInSettings>(
            JsonSerializer.Serialize(new ProxySignInSettings { AllowedUsers = [new AllowedProxyUser("alice", AccessLevel.Manage)] }, options),
            options)!;

        old.AllowedUsers.Should().Equal(
            new AllowedProxyUser("alice", AccessLevel.Read),
            new AllowedProxyUser("bob", AccessLevel.Read),
            new AllowedProxyUser("eve", AccessLevel.Read));
        again.AllowedUsers.Should().Equal(new AllowedProxyUser("alice", AccessLevel.Manage));
    }

    [Fact]
    public async Task Wondarrs_own_login_still_works_beside_the_proxy()
    {
        using var factory = await CreateAsync("alice");
        using var browser = Browser(factory);

        using (var login = await browser.PostAsync(
            new Uri("/login", UriKind.Relative),
            new FormUrlEncodedContent(new Dictionary<string, string> { ["username"] = Username, ["password"] = Password })))
        {
            login.StatusCode.Should().Be(HttpStatusCode.Found);
        }

        // The proxy names somebody else all along, and that does not take the owner's session away.
        using var request = Web(factory, HttpMethod.Get, Settings, KeyOf(factory), "alice");
        using var response = await browser.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task It_stops_when_the_local_network_may_skip_the_login()
    {
        using var factory = Create(("Server:AuthRequired", "DisabledForLocalAddresses"));
        await SetLoginAsync(factory);

        using var refused = await PutAsync(factory, enabled: true, "alice");

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("Require the login everywhere first.");
    }

    [Fact]
    public async Task Switching_on_needs_a_proxy_that_passed_the_check_and_somebody_to_let_in()
    {
        using var factory = Create();
        await SetLoginAsync(factory);
        (await SettingsAsync(factory)).GetProperty("key").GetString().Should().HaveLength(64);

        using (var untested = await PutAsync(factory, enabled: true, "alice"))
        {
            untested.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await untested.Content.ReadAsStringAsync()).Should().Contain("Test the proxy first.");
        }

        await PassCheckAsync(factory);

        using (var nobody = await PutAsync(factory, enabled: true))
        {
            nobody.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await nobody.Content.ReadAsStringAsync()).Should().Contain("Add at least one user.");
        }

        using var saved = await PutAsync(factory, enabled: true, " alice ", "ALICE");
        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        (await SettingsAsync(factory)).GetProperty("allowedUsers").EnumerateArray()
            .Select(user => $"{user.GetProperty("name").GetString()} {user.GetProperty("access").GetString()}")
            .Should().Equal("alice read");
    }

    [Fact]
    public async Task The_check_tells_a_good_proxy_from_one_that_lets_a_made_up_name_through()
    {
        using var factory = Create();
        await SetLoginAsync(factory);
        await SettingsAsync(factory);
        const string probe = "made-up-0123456789abcdef";

        (await CheckAsync(factory, probe, key: null, probe)).Should().Be("False unknown ");
        (await CheckAsync(factory, probe, KeyOf(factory), probe)).Should().Be("True notOverwritten ");
        (await CheckAsync(factory, probe, KeyOf(factory), "alice", probe)).Should().Be("True notOverwritten ");
        (await CheckAsync(factory, probe, KeyOf(factory))).Should().Be("True missing ");
        (await CheckAsync(factory, probe, KeyOf(factory), "alice")).Should().Be("True received alice");
    }

    [Theory]
    [InlineData("X-Api-Key")]
    [InlineData("Cookie")]
    [InlineData("X-Forwarded-For")]
    [InlineData("X-Wondarr-Proxy-Key")]
    [InlineData("Remote User")]
    [InlineData("")]
    public async Task A_header_that_means_something_else_cannot_carry_the_name(string header)
    {
        using var factory = Create();
        await SetLoginAsync(factory);
        using var admin = Admin(factory);

        using var response = await admin.PutAsJsonAsync(
            new Uri(Settings, UriKind.Relative),
            new { enabled = false, userHeader = header, allowedUsers = Array.Empty<string>() });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_key_is_stored_encrypted()
    {
        using var factory = await CreateAsync("alice");
        await using var scope = factory.Services.CreateAsyncScope();

        var stored = await scope.ServiceProvider
            .GetRequiredService<Core.Persistence.ISettingsRepository>()
            .GetAsync<JsonElement>(ProxySignInService.SettingKey, CancellationToken.None);

        stored.GetRawText().Should().NotContain(KeyOf(factory)).And.Contain("alice");
    }

    [Fact]
    public async Task Behind_the_proxy_one_persons_wrong_passwords_do_not_lock_out_the_rest()
    {
        using var factory = await CreateAsync("alice");

        for (var attempt = 0; attempt < LoginRateLimiting.AttemptsPerMinute; attempt++)
        {
            (await WrongPasswordAsync(factory, "8.8.8.8")).Should().Be(HttpStatusCode.Found);
        }

        (await WrongPasswordAsync(factory, "8.8.8.8")).Should().Be(HttpStatusCode.TooManyRequests);

        // The visitor can write what comes before the proxy's own entry, and it changes nothing.
        (await WrongPasswordAsync(factory, "1.2.3.4, 8.8.8.8")).Should().Be(HttpStatusCode.TooManyRequests);
        (await WrongPasswordAsync(factory, "8.8.4.4")).Should().Be(HttpStatusCode.Found);
    }

    [Fact]
    public async Task Without_the_key_a_forwarded_address_is_not_believed()
    {
        using var factory = await CreateAsync("alice");

        for (var attempt = 0; attempt < LoginRateLimiting.AttemptsPerMinute; attempt++)
        {
            (await WrongPasswordAsync(factory, $"8.8.8.{attempt}", "wrong")).Should().Be(HttpStatusCode.Found);
        }

        (await WrongPasswordAsync(factory, "8.8.4.4", "wrong")).Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Requiring_the_login_everywhere_needs_a_login_to_exist()
    {
        using var factory = Create(("Server:AuthRequired", "DisabledForLocalAddresses"));
        using var admin = Admin(factory);

        using var refused = await admin.PostAsync(new Uri("/api/v1/config/security/require-login", UriKind.Relative), null);

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("Set a username and password first.");
    }

    public void Dispose()
    {
        foreach (var factory in _factories)
        {
            factory.Dispose();
        }
    }

    private static HttpClient Browser(WondarrAppFactory factory) => factory.CreateClient(ProxyAddress);

    private static HttpClient Admin(WondarrAppFactory factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", factory.ApiKey);

        return client;
    }

    private static string KeyOf(WondarrAppFactory factory) =>
        factory.Services.GetRequiredService<ProxySignInService>().Loaded!.Key!;

    private static HttpRequestMessage Web(WondarrAppFactory factory, HttpMethod method, string path, string? key = null, string? name = null)
    {
        var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        request.Headers.Add(WebSessionAuthenticationHandler.HeaderName, factory.Services.GetRequiredService<WebClientTokens>().Create());

        if (key is not null)
        {
            request.Headers.Add(ProxySignInService.KeyHeader, key);
        }

        if (name is not null)
        {
            request.Headers.Add(UserHeader, name);
        }

        return request;
    }

    private static async Task<HttpResponseMessage> ThroughProxyAsync(
        WondarrAppFactory factory,
        HttpClient browser,
        string path,
        string name,
        string? key = null,
        HttpMethod? method = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Add(ProxySignInService.KeyHeader, key ?? KeyOf(factory));
        request.Headers.Add(UserHeader, name);

        return await browser.SendAsync(request);
    }

    private static async Task<HttpClient> SignedInAsync(WondarrAppFactory factory, string name)
    {
        var browser = Browser(factory);
        using var response = await ThroughProxyAsync(factory, browser, "/login", name);
        response.StatusCode.Should().Be(HttpStatusCode.Found);

        return browser;
    }

    private static async Task<HttpStatusCode> ApiStatusAsync(WondarrAppFactory factory, HttpClient browser, string? name, string path = "/api/v1/tag")
    {
        using var request = Web(factory, HttpMethod.Get, path, KeyOf(factory), name);
        using var response = await browser.SendAsync(request);

        return response.StatusCode;
    }

    private static async Task<HttpStatusCode> WrongPasswordAsync(WondarrAppFactory factory, string forwardedFor, string? key = null)
    {
        using var browser = Browser(factory);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/login", UriKind.Relative))
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["username"] = Username, ["password"] = "wrong password" }),
        };
        request.Headers.Add(ProxySignInService.KeyHeader, key ?? KeyOf(factory));
        request.Headers.Add("X-Forwarded-For", forwardedFor);
        using var response = await browser.SendAsync(request);

        return response.StatusCode;
    }

    private static async Task<string> CheckAsync(WondarrAppFactory factory, string probe, string? key, params string[] names)
    {
        using var admin = Admin(factory);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/login/proxy/check", UriKind.Relative))
        {
            Content = JsonContent.Create(new { userHeader = UserHeader, probe }),
        };

        if (key is not null)
        {
            request.Headers.Add(ProxySignInService.KeyHeader, key);
        }

        if (names.Length > 0)
        {
            request.Headers.Add(UserHeader, names);
        }

        using var response = await admin.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();

        return $"{result.GetProperty("keyReceived").GetBoolean()} {result.GetProperty("userHeader").GetString()} {result.GetProperty("user").GetString()}";
    }

    private static async Task PassCheckAsync(WondarrAppFactory factory) =>
        (await CheckAsync(factory, "made-up-0123456789abcdef", KeyOf(factory), "alice")).Should().Be("True received alice");

    private static async Task<JsonElement> SettingsAsync(WondarrAppFactory factory)
    {
        using var admin = Admin(factory);

        return await admin.GetFromJsonAsync<JsonElement>(new Uri(Settings, UriKind.Relative));
    }

    private static async Task<HttpResponseMessage> PutAsync(WondarrAppFactory factory, bool enabled, params string[] users)
    {
        using var admin = Admin(factory);

        return await admin.PutAsJsonAsync(
            new Uri(Settings, UriKind.Relative),
            new { enabled, userHeader = UserHeader, allowedUsers = users.Select(name => new { name }) });
    }

    private static async Task SaveAsync(WondarrAppFactory factory, bool enabled, params string[] users)
    {
        using var response = await PutAsync(factory, enabled, users);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static async Task SetLoginAsync(WondarrAppFactory factory)
    {
        using var admin = Admin(factory);
        using var response = await admin.PutAsJsonAsync(
            new Uri("/api/v1/auth/user", UriKind.Relative),
            new { username = Username, password = Password });
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    private Task<WondarrAppFactory> CreateAsync(params string[] users) => CreateAsync([], users);

    private async Task<WondarrAppFactory> CreateAsync((string Key, string Value)[] settings, params string[] users)
    {
        var factory = Create(settings);
        await SetLoginAsync(factory);
        await SettingsAsync(factory);
        await PassCheckAsync(factory);
        await SaveAsync(factory, enabled: true, users);

        return factory;
    }

    private WondarrAppFactory Create(params (string Key, string Value)[] settings)
    {
        var factory = new WondarrAppFactory(TestConfiguration.Of(settings.Length > 0 ? settings : [("Server:AuthRequired", "Enabled")]));
        _factories.Add(factory);

        return factory;
    }
}
