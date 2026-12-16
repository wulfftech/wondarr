using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Wondarr.Core.MediaServers;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Xunit;

namespace Wondarr.Api.Tests;

/// <summary>
/// The Jellyfin, Navidrome and autopulse settings endpoints. The servers are NSubstitute fakes, so no test reaches
/// a real server, and every response body is kept so the tests can prove no key or password ever leaves.
/// </summary>
public sealed class MediaServerApiTests
{
    private const string Endpoint = "/api/v1/mediaserver";
    private const string Key = "jellyfin-key-2f8c1d47e6a94b03";
    private const string Password = "navidrome-pass-8b1e5a92c7f34d60";
    private const string AutopulsePassword = "autopulse-pass-3c9d71e0b5a84f26";
    private const string Mask = "********";

    [Fact]
    public async Task A_new_install_has_neither_server_configured()
    {
        using var factory = Factory(Substitute.For<IJellyfinClient>(), Substitute.For<INavidromeClient>());
        using var api = new Session(factory);

        var (status, body) = await api.GetAsync(Endpoint);

        status.Should().Be(HttpStatusCode.OK);
        var state = (JsonObject)body!;
        state["jellyfin"]!["configured"]!.GetValue<bool>().Should().BeFalse();
        state["jellyfin"]!["apiKey"].Should().BeNull();
        state["jellyfin"]!["paths"]!.AsArray().Should().BeEmpty();
        state["navidrome"]!["configured"]!.GetValue<bool>().Should().BeFalse();
        state["navidrome"]!["password"].Should().BeNull();
    }

    [Fact]
    public async Task Jellyfin_round_trips_with_a_masked_key_and_the_paths_it_was_saved_with()
    {
        using var factory = Factory(Substitute.For<IJellyfinClient>(), Substitute.For<INavidromeClient>());
        using var api = new Session(factory);
        var libraryId = await api.FirstLibraryIdAsync();

        var (saved, savedBody) = await api.PutAsync(
            $"{Endpoint}/jellyfin",
            new
            {
                url = "http://Jellyfin.local:8096/",
                apiKey = Key,
                paths = new[] { new { libraryId, path = "/media/music" } },
            });

        saved.Should().Be(HttpStatusCode.OK);
        var jellyfin = (JsonObject)savedBody!;
        jellyfin["configured"]!.GetValue<bool>().Should().BeTrue();
        jellyfin["url"]!.GetValue<string>().Should().Be("http://jellyfin.local:8096");
        jellyfin["apiKey"]!.GetValue<string>().Should().Be(Mask);
        jellyfin["paths"]!.AsArray().Should().ContainSingle();
        jellyfin["paths"]![0]!["libraryId"]!.GetValue<long>().Should().Be(libraryId);
        jellyfin["paths"]![0]!["path"]!.GetValue<string>().Should().Be("/media/music");

        var (read, readBody) = await api.GetAsync(Endpoint);

        read.Should().Be(HttpStatusCode.OK);
        ((JsonObject)readBody!)["jellyfin"]!.ToJsonString().Should().Be(jellyfin.ToJsonString());
        ((JsonObject)readBody)["navidrome"]!["configured"]!.GetValue<bool>().Should().BeFalse();

        // The mask sent back keeps the key.
        var (kept, _) = await api.PutAsync(
            $"{Endpoint}/jellyfin",
            new { url = "http://jellyfin.local:8096", apiKey = Mask, paths = Array.Empty<object>() });
        kept.Should().Be(HttpStatusCode.OK);

        var context = await factory.Services.CreateScope().ServiceProvider
            .GetRequiredService<IMediaServerConnectionService>()
            .GetJellyfinContextAsync(CancellationToken.None);
        context!.ApiKey.Should().Be(Key);

        api.AssertNoSecret(Key);
    }

    [Fact]
    public async Task Navidrome_round_trips_with_a_masked_password()
    {
        using var factory = Factory(Substitute.For<IJellyfinClient>(), Substitute.For<INavidromeClient>());
        using var api = new Session(factory);

        var (saved, body) = await api.PutAsync(
            $"{Endpoint}/navidrome",
            new { url = "https://music.example/navidrome", username = "wondarr", password = Password });

        saved.Should().Be(HttpStatusCode.OK);
        var navidrome = (JsonObject)body!;
        navidrome["configured"]!.GetValue<bool>().Should().BeTrue();
        navidrome["url"]!.GetValue<string>().Should().Be("https://music.example/navidrome");
        navidrome["username"]!.GetValue<string>().Should().Be("wondarr");
        navidrome["password"]!.GetValue<string>().Should().Be(Mask);

        var (_, readBody) = await api.GetAsync(Endpoint);
        ((JsonObject)readBody!)["navidrome"]!.ToJsonString().Should().Be(navidrome.ToJsonString());

        api.AssertNoSecret(Password);
    }

    [Fact]
    public async Task Each_server_is_deleted_on_its_own_and_deleting_nothing_is_fine()
    {
        using var factory = Factory(Substitute.For<IJellyfinClient>(), Substitute.For<INavidromeClient>());
        using var api = new Session(factory);

        await api.PutAsync($"{Endpoint}/jellyfin", new { url = "http://jf:8096", apiKey = Key });
        await api.PutAsync($"{Endpoint}/navidrome", new { url = "http://nd:4533", username = "u", password = Password });

        (await api.DeleteAsync($"{Endpoint}/jellyfin")).Status.Should().Be(HttpStatusCode.NoContent);

        var (_, afterJellyfin) = await api.GetAsync(Endpoint);
        ((JsonObject)afterJellyfin!)["jellyfin"]!["configured"]!.GetValue<bool>().Should().BeFalse();
        ((JsonObject)afterJellyfin)["navidrome"]!["configured"]!.GetValue<bool>().Should().BeTrue();

        (await api.DeleteAsync($"{Endpoint}/navidrome")).Status.Should().Be(HttpStatusCode.NoContent);
        (await api.DeleteAsync($"{Endpoint}/navidrome")).Status.Should().Be(HttpStatusCode.NoContent);

        var (_, afterBoth) = await api.GetAsync(Endpoint);
        ((JsonObject)afterBoth!)["navidrome"]!["configured"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task A_bad_address_or_a_missing_secret_is_a_validation_problem_on_its_field()
    {
        using var factory = Factory(Substitute.For<IJellyfinClient>(), Substitute.For<INavidromeClient>());
        using var api = new Session(factory);

        var (badUrl, urlBody) = await api.PutAsync($"{Endpoint}/jellyfin", new { url = "ftp://jf", apiKey = Key });
        badUrl.Should().Be(HttpStatusCode.BadRequest);
        ((JsonObject)urlBody!)["errors"]!["url"].Should().NotBeNull();

        var (noKey, keyBody) = await api.PutAsync($"{Endpoint}/jellyfin", new { url = "http://jf:8096", apiKey = Mask });
        noKey.Should().Be(HttpStatusCode.BadRequest);
        ((JsonObject)keyBody!)["errors"]!["apiKey"].Should().NotBeNull("the mask with nothing stored is not a key");

        var (noUser, userBody) = await api.PutAsync($"{Endpoint}/navidrome", new { url = "http://nd", username = "", password = Password });
        noUser.Should().Be(HttpStatusCode.BadRequest);
        ((JsonObject)userBody!)["errors"]!["username"].Should().NotBeNull();

        var (testBad, _) = await api.PostAsync($"{Endpoint}/navidrome/test", new { url = "nope", username = "u", password = Password });
        testBad.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_mask_for_another_address_must_be_entered_again_on_a_save_and_on_a_test()
    {
        var jellyfin = Substitute.For<IJellyfinClient>();
        var navidrome = Substitute.For<INavidromeClient>();
        using var factory = Factory(jellyfin, navidrome);
        using var api = new Session(factory);

        await api.PutAsync($"{Endpoint}/jellyfin", new { url = "http://jf:8096", apiKey = Key });
        await api.PutAsync($"{Endpoint}/navidrome", new { url = "http://nd:4533", username = "u", password = Password });

        var (save, saveBody) = await api.PutAsync($"{Endpoint}/jellyfin", new { url = "http://other:8096", apiKey = Mask });
        save.Should().Be(HttpStatusCode.BadRequest);
        ((JsonObject)saveBody!)["errors"]!["apiKey"]![0]!.GetValue<string>().Should().Contain("again");

        var (test, testBody) = await api.PostAsync($"{Endpoint}/jellyfin/test", new { url = "http://other:8096", apiKey = Mask });
        test.Should().Be(HttpStatusCode.BadRequest);
        ((JsonObject)testBody!)["errors"]!["apiKey"].Should().NotBeNull();

        var (navTest, navBody) = await api.PostAsync($"{Endpoint}/navidrome/test", new { url = "http://other:4533", username = "u", password = Mask });
        navTest.Should().Be(HttpStatusCode.BadRequest);
        ((JsonObject)navBody!)["errors"]!["password"].Should().NotBeNull();

        await jellyfin.DidNotReceiveWithAnyArgs().GetServerInfoAsync(default!, default!, default);
        await navidrome.DidNotReceiveWithAnyArgs().PingAsync(default!, default);
        api.AssertNoSecret(Key, Password);
    }

    [Fact]
    public async Task Testing_Jellyfin_returns_the_server_and_the_libraries_it_does_not_contain()
    {
        var jellyfin = Substitute.For<IJellyfinClient>();
        jellyfin.GetServerInfoAsync(Arg.Any<Uri>(), Key, Arg.Any<CancellationToken>())
            .Returns(new JellyfinServerInfo("Home Jellyfin", "10.10.7"));
        jellyfin.GetVirtualFoldersAsync(Arg.Any<Uri>(), Key, Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<JellyfinVirtualFolder>>([new JellyfinVirtualFolder("Elsewhere", "music", ["/nowhere/at/all"], "1")]);

        using var factory = Factory(jellyfin, Substitute.For<INavidromeClient>());
        using var api = new Session(factory);
        var libraryId = await api.FirstLibraryIdAsync();

        var (status, body) = await api.PostAsync(
            $"{Endpoint}/jellyfin/test",
            new { url = "http://jf:8096", apiKey = Key, paths = new[] { new { libraryId, path = "/media/music" } } });

        status.Should().Be(HttpStatusCode.OK);
        var result = (JsonObject)body!;
        result["ok"]!.GetValue<bool>().Should().BeTrue();
        result["serverName"]!.GetValue<string>().Should().Be("Home Jellyfin");
        result["version"]!.GetValue<string>().Should().Be("10.10.7");
        result["error"].Should().BeNull();

        var unmatched = result["unmatchedLibraries"]!.AsArray();
        unmatched.Should().NotBeEmpty();
        unmatched.Select(item => item!["libraryId"]!.GetValue<long>()).Should().Contain(libraryId);
        unmatched.Single(item => item!["libraryId"]!.GetValue<long>() == libraryId)!["path"]!
            .GetValue<string>().Should().Be("/media/music");
        unmatched[0]!["name"]!.GetValue<string>().Should().NotBeNullOrEmpty();

        api.AssertNoSecret(Key);
    }

    [Fact]
    public async Task A_failed_test_is_ok_false_with_HTTP_200_and_no_secret()
    {
        var jellyfin = Substitute.For<IJellyfinClient>();
        jellyfin.GetServerInfoAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<JellyfinServerInfo>>(_ => throw new MediaServerUnauthorizedException("refused"));

        var navidrome = Substitute.For<INavidromeClient>();
        navidrome.PingAsync(Arg.Any<NavidromeCredentials>(), Arg.Any<CancellationToken>())
            .Returns<Task<NavidromeServerInfo>>(_ => throw new MediaServerException("The Navidrome server could not be reached: refused"));

        using var factory = Factory(jellyfin, navidrome);
        using var api = new Session(factory);

        var (jfStatus, jfBody) = await api.PostAsync($"{Endpoint}/jellyfin/test", new { url = "http://jf:8096", apiKey = Key });
        var (ndStatus, ndBody) = await api.PostAsync($"{Endpoint}/navidrome/test", new { url = "http://nd:4533", username = "u", password = Password });

        jfStatus.Should().Be(HttpStatusCode.OK);
        ((JsonObject)jfBody!)["ok"]!.GetValue<bool>().Should().BeFalse();
        ((JsonObject)jfBody)["error"]!.GetValue<string>().Should().NotBeNullOrEmpty();
        ((JsonObject)jfBody)["unmatchedLibraries"]!.AsArray().Should().BeEmpty();

        ndStatus.Should().Be(HttpStatusCode.OK);
        ((JsonObject)ndBody!)["ok"]!.GetValue<bool>().Should().BeFalse();
        ((JsonObject)ndBody)["error"]!.GetValue<string>().Should().Contain("could not be reached");

        api.AssertNoSecret(Key, Password);
    }

    [Fact]
    public async Task Testing_Navidrome_needs_an_admin_and_never_lists_unmatched_libraries()
    {
        var navidrome = Substitute.For<INavidromeClient>();
        navidrome.PingAsync(Arg.Any<NavidromeCredentials>(), Arg.Any<CancellationToken>())
            .Returns(new NavidromeServerInfo("navidrome", "0.54.5"));
        navidrome.GetUserAsync(Arg.Any<NavidromeCredentials>(), Arg.Any<CancellationToken>())
            .Returns(new NavidromeUserInfo("wondarr", AdminRole: true), new NavidromeUserInfo("wondarr", AdminRole: false));

        using var factory = Factory(Substitute.For<IJellyfinClient>(), navidrome);
        using var api = new Session(factory);

        var (_, okBody) = await api.PostAsync($"{Endpoint}/navidrome/test", new { url = "http://nd:4533", username = "wondarr", password = Password });
        var ok = (JsonObject)okBody!;
        ok["ok"]!.GetValue<bool>().Should().BeTrue();
        ok["serverName"]!.GetValue<string>().Should().Be("navidrome");
        ok["version"]!.GetValue<string>().Should().Be("0.54.5");
        ok["unmatchedLibraries"]!.AsArray().Should().BeEmpty();

        var (status, plainBody) = await api.PostAsync($"{Endpoint}/navidrome/test", new { url = "http://nd:4533", username = "wondarr", password = Password });
        status.Should().Be(HttpStatusCode.OK);
        ((JsonObject)plainBody!)["ok"]!.GetValue<bool>().Should().BeFalse();
        ((JsonObject)plainBody)["error"]!.GetValue<string>().Should().Contain("admin");

        api.AssertNoSecret(Password);
    }

    [Fact]
    public async Task A_null_element_in_paths_is_ignored_on_a_save_and_on_a_test()
    {
        var jellyfin = Substitute.For<IJellyfinClient>();
        jellyfin.GetServerInfoAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new JellyfinServerInfo("Home", "10.10.7"));
        jellyfin.GetVirtualFoldersAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<JellyfinVirtualFolder>>([]);

        using var factory = Factory(jellyfin, Substitute.For<INavidromeClient>());
        using var api = new Session(factory);
        var libraryId = await api.FirstLibraryIdAsync();

        var body = $$"""{"url":"http://jf:8096","apiKey":"{{Key}}","paths":[null,{"libraryId":{{libraryId}},"path":"/media/music"},null]}""";

        var (saved, savedBody) = await api.SendRawAsync(HttpMethod.Put, $"{Endpoint}/jellyfin", body);
        saved.Should().Be(HttpStatusCode.OK);
        ((JsonObject)savedBody!)["paths"]!.AsArray().Should().ContainSingle();

        var (tested, _) = await api.SendRawAsync(HttpMethod.Post, $"{Endpoint}/jellyfin/test", body);
        tested.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_callers_in_the_full_container_get_the_fan_out_notifier()
    {
        using var factory = Factory(Substitute.For<IJellyfinClient>(), Substitute.For<INavidromeClient>());
        using var api = new Session(factory);
        await api.GetAsync(Endpoint);

        using var scope = factory.Services.CreateScope();
        var provider = scope.ServiceProvider;

        provider.GetRequiredService<ILibraryScanNotifier>().Should().BeOfType<LibraryScanNotifier>();

        foreach (var caller in new object[]
                 {
                     provider.GetRequiredService<Wondarr.Core.Songs.ISongRefiler>(),
                     provider.GetRequiredService<Wondarr.Core.Media.IFileConverter>(),
                 })
        {
            var field = caller.GetType()
                .GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .Single(candidate => candidate.FieldType == typeof(ILibraryScanNotifier));

            field.GetValue(caller).Should().BeOfType<LibraryScanNotifier>(caller.GetType().Name);
        }
    }

    [Fact]
    public async Task A_new_install_has_no_autopulse_connection()
    {
        using var factory = AutopulseFactory(Substitute.For<IAutopulseClient>());
        using var api = new Session(factory);

        var (_, body) = await api.GetAsync(Endpoint);

        var autopulse = (JsonObject)((JsonObject)body!)["autopulse"]!;
        autopulse["configured"]!.GetValue<bool>().Should().BeFalse();
        autopulse["password"].Should().BeNull();
        autopulse["paths"]!.AsArray().Should().BeEmpty();
    }

    [Fact]
    public async Task Autopulse_round_trips_with_a_masked_password_and_is_deleted_on_its_own()
    {
        using var factory = AutopulseFactory(Substitute.For<IAutopulseClient>());
        using var api = new Session(factory);
        var libraryId = await api.FirstLibraryIdAsync();

        var (saved, savedBody) = await api.PutAsync(
            $"{Endpoint}/autopulse",
            new
            {
                url = "http://AutoPulse:2875/",
                username = "admin",
                password = AutopulsePassword,
                trigger = "wondarr",
                paths = new[] { new { libraryId, path = "/media/music" } },
            });

        saved.Should().Be(HttpStatusCode.OK);
        var autopulse = (JsonObject)savedBody!;
        autopulse["configured"]!.GetValue<bool>().Should().BeTrue();
        autopulse["url"]!.GetValue<string>().Should().Be("http://autopulse:2875");
        autopulse["username"]!.GetValue<string>().Should().Be("admin");
        autopulse["password"]!.GetValue<string>().Should().Be(Mask);
        autopulse["trigger"]!.GetValue<string>().Should().Be("wondarr");
        autopulse["paths"]![0]!["path"]!.GetValue<string>().Should().Be("/media/music");

        var (_, readBody) = await api.GetAsync(Endpoint);
        ((JsonObject)readBody!)["autopulse"]!.ToJsonString().Should().Be(autopulse.ToJsonString());

        var (kept, _) = await api.PutAsync(
            $"{Endpoint}/autopulse",
            new { url = "http://autopulse:2875", username = "admin", password = Mask, trigger = "wondarr" });
        kept.Should().Be(HttpStatusCode.OK);

        var context = await factory.Services.CreateScope().ServiceProvider
            .GetRequiredService<IMediaServerConnectionService>()
            .GetAutopulseContextAsync(CancellationToken.None);
        context!.Connection.Password.Should().Be(AutopulsePassword);

        (await api.DeleteAsync($"{Endpoint}/autopulse")).Status.Should().Be(HttpStatusCode.NoContent);
        (await api.DeleteAsync($"{Endpoint}/autopulse")).Status.Should().Be(HttpStatusCode.NoContent);

        var (_, afterBody) = await api.GetAsync(Endpoint);
        ((JsonObject)afterBody!)["autopulse"]!["configured"]!.GetValue<bool>().Should().BeFalse();

        api.AssertNoSecret(AutopulsePassword);
    }

    [Fact]
    public async Task A_bad_autopulse_field_is_a_validation_problem_on_that_field()
    {
        using var factory = AutopulseFactory(Substitute.For<IAutopulseClient>());
        using var api = new Session(factory);

        var (badUrl, urlBody) = await api.PutAsync($"{Endpoint}/autopulse", new { url = "ftp://ap", username = "admin", password = AutopulsePassword });
        var (badTrigger, triggerBody) = await api.PutAsync(
            $"{Endpoint}/autopulse",
            new { url = "http://ap:2875", username = "admin", password = AutopulsePassword, trigger = "has space" });
        var (badTest, testBody) = await api.PostAsync(
            $"{Endpoint}/autopulse/test",
            new { url = "http://ap:2875", username = "admin", password = AutopulsePassword, trigger = "a/b" });
        var (noMaskStored, maskBody) = await api.PutAsync(
            $"{Endpoint}/autopulse",
            new { url = "http://ap:2875", username = "admin", password = Mask });

        badUrl.Should().Be(HttpStatusCode.BadRequest);
        ((JsonObject)urlBody!)["errors"]!["url"].Should().NotBeNull();
        badTrigger.Should().Be(HttpStatusCode.BadRequest);
        ((JsonObject)triggerBody!)["errors"]!["trigger"].Should().NotBeNull();
        badTest.Should().Be(HttpStatusCode.BadRequest);
        ((JsonObject)testBody!)["errors"]!["trigger"].Should().NotBeNull();
        noMaskStored.Should().Be(HttpStatusCode.BadRequest);
        ((JsonObject)maskBody!)["errors"]!["password"].Should().NotBeNull();
        api.AssertNoSecret(AutopulsePassword);
    }

    [Fact]
    public async Task The_autopulse_mask_for_another_address_must_be_entered_again_on_a_save_and_on_a_test()
    {
        using var factory = AutopulseFactory(Substitute.For<IAutopulseClient>());
        using var api = new Session(factory);

        await api.PutAsync($"{Endpoint}/autopulse", new { url = "http://ap:2875", username = "admin", password = AutopulsePassword });

        var (save, saveBody) = await api.PutAsync($"{Endpoint}/autopulse", new { url = "http://elsewhere:2875", username = "admin", password = Mask });
        var (test, testBody) = await api.PostAsync($"{Endpoint}/autopulse/test", new { url = "http://elsewhere:2875", username = "admin", password = Mask });

        save.Should().Be(HttpStatusCode.BadRequest);
        ((JsonObject)saveBody!)["errors"]!["password"].Should().NotBeNull();
        test.Should().Be(HttpStatusCode.BadRequest);
        ((JsonObject)testBody!)["errors"]!["password"].Should().NotBeNull();
        api.AssertNoSecret(AutopulsePassword);
    }

    [Fact]
    public async Task Testing_autopulse_is_ok_or_a_result_with_HTTP_200_and_never_a_scan()
    {
        var client = Substitute.For<IAutopulseClient>();
        client.CheckAsync(Arg.Any<AutopulseConnection>(), Arg.Any<CancellationToken>())
            .Returns(
                Task.CompletedTask,
                Task.FromException(new MediaServerException("autopulse has no trigger named wondarr")),
                Task.FromException(new MediaServerUnauthorizedException("refused")));

        using var factory = AutopulseFactory(client);
        using var api = new Session(factory);
        var body = new { url = "http://ap:2875", username = "admin", password = AutopulsePassword, trigger = "wondarr" };

        var (okStatus, ok) = await api.PostAsync($"{Endpoint}/autopulse/test", body);
        var (missingStatus, missing) = await api.PostAsync($"{Endpoint}/autopulse/test", body);
        var (refusedStatus, refused) = await api.PostAsync($"{Endpoint}/autopulse/test", body);

        okStatus.Should().Be(HttpStatusCode.OK);
        ((JsonObject)ok!)["ok"]!.GetValue<bool>().Should().BeTrue();
        ((JsonObject)ok)["unmatchedLibraries"]!.AsArray().Should().BeEmpty();
        missingStatus.Should().Be(HttpStatusCode.OK);
        ((JsonObject)missing!)["ok"]!.GetValue<bool>().Should().BeFalse();
        ((JsonObject)missing)["error"]!.GetValue<string>().Should().Be("autopulse has no trigger named wondarr");
        refusedStatus.Should().Be(HttpStatusCode.OK);
        ((JsonObject)refused!)["error"]!.GetValue<string>().Should().Be("autopulse refused the username or password");

        await client.DidNotReceiveWithAnyArgs().NotifyUpdatedAsync(default!, default!, default);
        api.AssertNoSecret(AutopulsePassword);
    }

    [Fact]
    public async Task The_autopulse_endpoints_need_the_API_key()
    {
        using var factory = AutopulseFactory(Substitute.For<IAutopulseClient>());
        using var api = new Session(factory, authenticated: false);

        (await api.PutAsync($"{Endpoint}/autopulse", new { url = "http://ap:2875" })).Status.Should().Be(HttpStatusCode.Unauthorized);
        (await api.DeleteAsync($"{Endpoint}/autopulse")).Status.Should().Be(HttpStatusCode.Unauthorized);
        (await api.PostAsync($"{Endpoint}/autopulse/test", new { url = "http://ap:2875" })).Status.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_endpoints_need_the_API_key()
    {
        using var factory = Factory(Substitute.For<IJellyfinClient>(), Substitute.For<INavidromeClient>());
        using var api = new Session(factory, authenticated: false);

        var (status, _) = await api.GetAsync(Endpoint);

        status.Should().Be(HttpStatusCode.Unauthorized);
    }

    private static WondarrAppFactory Factory(IJellyfinClient jellyfin, INavidromeClient navidrome) =>
        new(configureServices: services =>
        {
            services.RemoveAll<IJellyfinClient>();
            services.RemoveAll<INavidromeClient>();
            services.AddSingleton(jellyfin);
            services.AddSingleton(navidrome);
        });

    private static WondarrAppFactory AutopulseFactory(IAutopulseClient autopulse) =>
        new(configureServices: services =>
        {
            services.RemoveAll<IAutopulseClient>();
            services.AddSingleton(autopulse);
        });

    private sealed class Session : IDisposable
    {
        private readonly HttpClient _client;

        public Session(WondarrAppFactory factory, bool authenticated = true)
        {
            _client = factory.CreateClient();

            if (authenticated)
            {
                _client.DefaultRequestHeaders.Add("X-Api-Key", factory.ApiKey);
            }
        }

        public List<string> Bodies { get; } = [];

        public Task<(HttpStatusCode Status, JsonNode? Body)> GetAsync(string path) =>
            SendAsync(HttpMethod.Get, path, json: null);

        public Task<(HttpStatusCode Status, JsonNode? Body)> DeleteAsync(string path) =>
            SendAsync(HttpMethod.Delete, path, json: null);

        public Task<(HttpStatusCode Status, JsonNode? Body)> PutAsync(string path, object body) =>
            SendAsync(HttpMethod.Put, path, JsonSerializer.Serialize(body));

        public Task<(HttpStatusCode Status, JsonNode? Body)> PostAsync(string path, object body) =>
            SendAsync(HttpMethod.Post, path, JsonSerializer.Serialize(body));

        public Task<(HttpStatusCode Status, JsonNode? Body)> SendRawAsync(HttpMethod method, string path, string json) =>
            SendAsync(method, path, json);

        public async Task<long> FirstLibraryIdAsync()
        {
            var (_, body) = await GetAsync("/api/v1/library");

            return body!.AsArray()[0]!["id"]!.GetValue<long>();
        }

        /// <summary>Asserts that none of the responses so far contains any of <paramref name="secrets"/>.</summary>
        public void AssertNoSecret(params string[] secrets)
        {
            Bodies.Should().NotBeEmpty("the test has to have seen at least one response");

            foreach (var body in Bodies)
            {
                foreach (var secret in secrets)
                {
                    body.Should().NotContain(secret, "a key or password must never leave the server");
                }
            }
        }

        public void Dispose() => _client.Dispose();

        private async Task<(HttpStatusCode Status, JsonNode? Body)> SendAsync(HttpMethod method, string path, string? json)
        {
            using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));

            if (json is not null)
            {
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            using var response = await _client.SendAsync(request);
            var raw = await response.Content.ReadAsStringAsync();

            Bodies.Add(raw);

            return (response.StatusCode, raw.Length == 0 ? null : JsonNode.Parse(raw));
        }
    }
}
