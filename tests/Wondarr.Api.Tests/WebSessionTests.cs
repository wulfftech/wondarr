using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Wondarr.Api.Authentication;
using Wondarr.Core.Domain;
using Xunit;

namespace Wondarr.Api.Tests;

/// <summary>
/// The web UI calling the API on its session instead of the API key: who is let in, that another site's page
/// is not, and the token that opens the event stream.
/// </summary>
public sealed class WebSessionTests : IDisposable
{
    private const string LocalAddress = "192.168.1.20";
    private const string RemoteAddress = "8.8.8.8";
    private const string Username = "admin";
    private const string Password = "correct horse battery";

    private static readonly Uri Api = new("/api/v1/system/status", UriKind.Relative);
    private static readonly Uri EventToken = new("/api/v1/system/event-token", UriKind.Relative);

    private readonly List<WondarrAppFactory> _factories = [];

    [Fact]
    public async Task A_signed_in_browser_uses_the_api_without_the_key()
    {
        using var factory = Create();
        using var browser = await SignedInAsync(factory);

        (await StatusAsync(browser, web: true)).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_session_alone_is_not_enough_because_another_site_can_make_a_browser_send_it()
    {
        using var factory = Create();
        using var browser = await SignedInAsync(factory);

        (await StatusAsync(browser, web: false)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Another_site_is_not_given_permission_to_send_the_header()
    {
        using var factory = Create();
        using var browser = await SignedInAsync(factory);
        using var preflight = new HttpRequestMessage(HttpMethod.Options, Api);
        preflight.Headers.Add("Origin", "https://evil.example");
        preflight.Headers.Add("Access-Control-Request-Method", "GET");
        preflight.Headers.Add("Access-Control-Request-Headers", WebSessionAuthenticationHandler.HeaderName);

        using var response = await browser.SendAsync(preflight);

        response.Headers.Should().NotContain(header => header.Key.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("External")]
    [InlineData("None")]
    public async Task Without_a_login_of_its_own_the_api_still_needs_the_token_the_page_was_given(string auth)
    {
        // A proxy may do the sign-in and let /api through for tools that send the key.
        using var factory = Create(("Server:Auth", auth), ("Server:RequireLocalHost", "false"));
        using var stranger = factory.CreateClient(RemoteAddress);

        foreach (var made in new[] { "web", "CfDJ8AAAAAAAAAAAAAAAAAAAAAA" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Api);
            request.Headers.Add(WebSessionAuthenticationHandler.HeaderName, made);
            using var refused = await stranger.SendAsync(request);
            refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        // The page itself gets one from initialize.json, which the proxy guards.
        var page = await stranger.GetFromJsonAsync<InitializeJson>(new Uri("/initialize.json", UriKind.Relative));
        using var opened = new HttpRequestMessage(HttpMethod.Get, Api);
        opened.Headers.Add(WebSessionAuthenticationHandler.HeaderName, page!.ClientToken);
        using var response = await stranger.SendAsync(opened);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task It_works_under_a_url_base()
    {
        using var factory = Create(("Server:UrlBase", "/wondarr"));
        using var local = factory.CreateClient(LocalAddress);

        using var response = await local.SendAsync(Web(HttpMethod.Get, new Uri("/wondarr/api/v1/system/status", UriKind.Relative)));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_header_without_a_session_is_refused()
    {
        using var factory = Create();
        using var stranger = factory.CreateClient(RemoteAddress);

        (await StatusAsync(stranger, web: true)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_local_network_bypass_covers_the_api_the_way_it_covers_the_page()
    {
        using var factory = Create();
        using var local = factory.CreateClient(LocalAddress);

        (await StatusAsync(local, web: true)).Should().Be(HttpStatusCode.OK);
        (await StatusAsync(local, web: false)).Should().Be(HttpStatusCode.Unauthorized);

        // Through a proxy the address is the proxy's, so nobody is local.
        local.DefaultRequestHeaders.Add("X-Forwarded-For", RemoteAddress);
        (await StatusAsync(local, web: true)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_local_address_needs_a_login_when_authentication_is_required()
    {
        using var factory = Create(("Server:AuthRequired", "Enabled"));
        using var local = factory.CreateClient(LocalAddress);

        (await StatusAsync(local, web: true)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task With_authentication_off_the_host_name_rule_covers_the_api_too()
    {
        using var factory = Create(("Server:Auth", "None"));
        using var client = factory.CreateClient(LocalAddress);

        (await StatusAsync(client, web: true)).Should().Be(HttpStatusCode.OK);

        client.DefaultRequestHeaders.Host = "evil.example:1077";
        (await StatusAsync(client, web: true)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Changing_the_password_ends_the_other_sessions_on_the_api_and_keeps_this_one()
    {
        using var factory = Create();
        using var browser = await SignedInAsync(factory);
        using var other = await SignedInAsync(factory);

        using var change = Web(HttpMethod.Put, new Uri("/api/v1/auth/user", UriKind.Relative));
        change.Content = JsonContent.Create(new { username = Username, password = "a different password" });
        using (var changed = await browser.SendAsync(change))
        {
            changed.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        (await StatusAsync(browser, web: true)).Should().Be(HttpStatusCode.OK);

        using var refused = await other.SendAsync(Web(HttpMethod.Get, Api));
        refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // A late poll must not delete a cookie issued in the meantime.
        refused.Headers.Contains("Set-Cookie").Should().BeFalse();
    }

    [Fact]
    public async Task An_event_token_opens_the_event_stream_and_nothing_else()
    {
        using var factory = Create();
        using var browser = await SignedInAsync(factory);
        var token = await EventTokenAsync(browser);

        await using var connection = Connect(factory, token);
        await connection.StartAsync();
        connection.State.Should().Be(HubConnectionState.Connected);

        using var stranger = factory.CreateClient(RemoteAddress);
        stranger.DefaultRequestHeaders.Add("X-Api-Key", token);
        (await StatusAsync(stranger, web: false)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_event_stream_is_closed_when_its_token_ends()
    {
        // Minted by a clock that runs an hour, less three seconds, behind the real one.
        var clock = new BehindTimeProvider(EventTokenService.Lifetime - TimeSpan.FromSeconds(3));
        using var factory = new WondarrAppFactory(configureServices: services => services.AddSingleton(new EventTokenService(clock)));
        await using var connection = Connect(factory, factory.Services.GetRequiredService<EventTokenService>().Mint(AccessLevel.Admin, EventTokenService.Lifetime));
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Closed += _ =>
        {
            closed.TrySetResult();

            return Task.CompletedTask;
        };

        await connection.StartAsync();

        await closed.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task An_event_token_needs_a_session()
    {
        using var factory = Create();
        using var stranger = factory.CreateClient(RemoteAddress);

        using var response = await stranger.SendAsync(Web(HttpMethod.Post, EventToken));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_made_up_event_token_is_refused()
    {
        using var factory = Create();
        await using var connection = Connect(factory, "99999999999999999.AAAA");

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => connection.StartAsync());

        exception.Message.Should().Contain("401");
    }

    [Fact]
    public void An_event_token_ends_after_an_hour_and_says_when()
    {
        var time = new ManualTimeProvider();
        var service = new EventTokenService(time);
        var token = service.Mint(AccessLevel.Manage, EventTokenService.Lifetime);
        var ends = time.GetUtcNow().Add(EventTokenService.Lifetime);

        service.Validate(token)!.Value.Ends.ToUnixTimeSeconds().Should().Be(ends.ToUnixTimeSeconds());
        service.Validate(token)!.Value.Access.Should().Be(AccessLevel.Manage);
        new EventTokenService(time).Validate(token).Should().BeNull("another process has another key");

        time.Advance(EventTokenService.Lifetime + TimeSpan.FromSeconds(1));
        service.Validate(token).Should().BeNull();
    }

    public void Dispose()
    {
        foreach (var factory in _factories)
        {
            factory.Dispose();
        }
    }

    private HttpRequestMessage Web(HttpMethod method, Uri uri)
    {
        // The token a page got when it was opened; whether it is enough is what each test asks.
        var token = _factories[^1].Services.GetRequiredService<WebClientTokens>().Create();
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Add(WebSessionAuthenticationHandler.HeaderName, token);

        return request;
    }

    private async Task<HttpStatusCode> StatusAsync(HttpClient client, bool web)
    {
        using var request = web ? Web(HttpMethod.Get, Api) : new HttpRequestMessage(HttpMethod.Get, Api);
        using var response = await client.SendAsync(request);

        return response.StatusCode;
    }

    private async Task<string> EventTokenAsync(HttpClient browser)
    {
        using var response = await browser.SendAsync(Web(HttpMethod.Post, EventToken));
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        return (await response.Content.ReadFromJsonAsync<EventTokenJson>())!.Token;
    }

    private static HubConnection Connect(WondarrAppFactory factory, string token) =>
        new HubConnectionBuilder()
            .WithUrl(new Uri(factory.Server.BaseAddress, "signalr/events"), options =>
            {
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
                options.AccessTokenProvider = () => Task.FromResult<string?>(token);
            })
            .Build();

    private static async Task<HttpClient> SignedInAsync(WondarrAppFactory factory)
    {
        using (var admin = factory.CreateClient())
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/v1/auth/user", UriKind.Relative));
            request.Headers.Add("X-Api-Key", factory.ApiKey);
            using var current = await admin.SendAsync(request);
            var user = await current.Content.ReadFromJsonAsync<AuthUserJson>();

            if (!user!.Configured)
            {
                using var create = new HttpRequestMessage(HttpMethod.Put, new Uri("/api/v1/auth/user", UriKind.Relative))
                {
                    Content = JsonContent.Create(new { username = Username, password = Password }),
                };
                create.Headers.Add("X-Api-Key", factory.ApiKey);
                using var created = await admin.SendAsync(create);
                created.StatusCode.Should().Be(HttpStatusCode.NoContent);
            }
        }

        var browser = factory.CreateClient(RemoteAddress);
        using var login = await browser.PostAsync(
            new Uri("/login", UriKind.Relative),
            new FormUrlEncodedContent(new Dictionary<string, string> { ["username"] = Username, ["password"] = Password }));
        login.StatusCode.Should().Be(HttpStatusCode.Found);
        login.Headers.Contains("Set-Cookie").Should().BeTrue();

        return browser;
    }

    private WondarrAppFactory Create(params (string Key, string Value)[] settings)
    {
        var factory = new WondarrAppFactory(TestConfiguration.Of(settings));
        _factories.Add(factory);

        return factory;
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class BehindTimeProvider(TimeSpan by) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() - by;
    }

    private sealed record InitializeJson(string ClientToken);

    private sealed record EventTokenJson(string Token, int ExpiresInSeconds);

    private sealed record AuthUserJson(bool Configured, string? Username);
}
