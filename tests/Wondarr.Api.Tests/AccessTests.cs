using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Wondarr.Api.Authentication;
using Wondarr.Api.Commands;
using Wondarr.Api.SignalR;
using Wondarr.Core.Domain;
using Wondarr.Core.Importing;
using Wondarr.Core.Jobs;
using Wondarr.Core.Messaging;
using Xunit;
using static Wondarr.Api.Tests.UserSession;

namespace Wondarr.Api.Tests;

/// <summary>
/// The three access levels (ADR-0017): which one each route takes, and that nobody gets past it. The levels are
/// written down in <c>EndpointAccess.txt</c>, so a new route, or a change of level, has to be put there by hand.
/// </summary>
public sealed partial class AccessTests : IAsyncLifetime
{
    private WondarrAppFactory _factory = null!;

    public async Task InitializeAsync() => _factory = await CreateFactoryAsync();

    public Task DisposeAsync()
    {
        _factory.Dispose();

        return Task.CompletedTask;
    }

    [Fact]
    public async Task Every_route_takes_the_level_that_is_written_down()
    {
        var written = (await File.ReadAllLinesAsync(Path.Combine(AppContext.BaseDirectory, "EndpointAccess.txt")))
            .Where(line => line.Length > 0 && line[0] != '#')
            .Select(line => string.Join(' ', line.Split(' ', StringSplitOptions.RemoveEmptyEntries)))
            .ToList();
        var actual = Routes()
            .Select(route => $"{route.Method} {route.Path} {route.Needed?.ToString().ToLowerInvariant() ?? "open"}")
            .ToList();

        written.Should().OnlyHaveUniqueItems();
        string.Join('\n', actual.Except(written)).Should().BeEmpty("a new route, or a new level, goes into EndpointAccess.txt");
        string.Join('\n', written.Except(actual)).Should().BeEmpty("a route that is gone goes out of EndpointAccess.txt");
    }

    [Theory]
    [InlineData("read")]
    [InlineData("manage")]
    public async Task Nobody_gets_past_their_level(string access)
    {
        var level = Enum.Parse<AccessLevel>(access, ignoreCase: true);
        await _factory.AddUserAsync("somebody", access);
        using var browser = await _factory.SignedInAsync("somebody");
        var above = Routes().Where(route => route.Needed > level).ToList();
        above.Count.Should().BeGreaterThan(80);

        foreach (var route in above)
        {
            // An action that takes a body is only matched by a request that has one of its kind.
            using var request = new HttpRequestMessage(new HttpMethod(route.Method), UserSession.Uri(Fill(route.Path)))
            {
                Content = route.Method == "GET" ? null
                    : route.Path.EndsWith("/upload", StringComparison.Ordinal) ? new MultipartFormDataContent { { new StringContent("x"), "file", "x.zip" } }
                    : JsonContent.Create(new { }),
            };
            using var response = await browser.SendAsync(request);

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{route.Method} {route.Path}");
            response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        }

        foreach (var path in new[] { "/api/v1/song", "/api/v1/artist", "/api/v1/library", "/api/v1/tag", "/api/v1/customfilter", "/api/v1/qualityprofile", "/api/v1/auth/user" })
        {
            (await browser.StatusAsync(path)).Should().Be(HttpStatusCode.OK, path);
        }

        (await browser.StatusAsync("/api/v1/queue")).Should().Be(level == AccessLevel.Manage ? HttpStatusCode.OK : HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task The_key_opens_everything_also_beside_the_cookie_of_somebody_who_may_read()
    {
        await _factory.AddUserAsync("bob", "read");
        using var bob = await _factory.SignedInAsync("bob");
        (await bob.StatusAsync("/api/v1/user")).Should().Be(HttpStatusCode.Forbidden);

        bob.DefaultRequestHeaders.Add("X-Api-Key", _factory.ApiKey);

        (await bob.StatusAsync("/api/v1/user")).Should().Be(HttpStatusCode.OK);
        (await bob.StatusAsync("/api/v1/system/backup")).Should().Be(HttpStatusCode.OK);
        bob.DefaultRequestHeaders.Remove("X-Api-Key");
        bob.DefaultRequestHeaders.Add("X-Api-Key", "wrong");
        (await bob.StatusAsync("/api/v1/user")).Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Where_the_home_network_skips_the_login_a_session_still_counts_as_that_user()
    {
        using var factory = new WondarrAppFactory(TestConfiguration.Of(("Server:AuthRequired", "DisabledForLocalAddresses")));

        // Made as if the rule had been stricter then.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var accounts = scope.ServiceProvider.GetRequiredService<Wondarr.Core.Authentication.IAccountService>();
            await accounts.TryCreateFirstAsync(AdminName, UserSession.Password, CancellationToken.None);
            await accounts.CreateAsync("bob", AccessLevel.Read, UserSession.Password, CancellationToken.None);
        }

        using var local = factory.CreateClient("192.168.1.20");
        local.DefaultRequestHeaders.Add(WebSessionAuthenticationHandler.HeaderName, factory.Services.GetRequiredService<WebClientTokens>().Create());
        (await local.WhoAsync()).Should().Be(" admin none key");
        (await local.StatusAsync("/api/v1/system/status")).Should().Be(HttpStatusCode.OK);

        await local.LoginAsync("bob", UserSession.Password);

        (await local.WhoAsync()).Should().Be("bob read local no key");
        (await local.StatusAsync("/api/v1/system/status")).Should().Be(HttpStatusCode.Forbidden);
        using var add = await local.PostAsJsonAsync(UserSession.Uri("/api/v1/song"), new { });
        add.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_command_takes_the_level_its_name_says()
    {
        await _factory.AddUserAsync("maria", "manage");
        using var maria = await _factory.SignedInAsync("maria");
        using var key = _factory.WithKey();
        CommandAccess.LevelOf("SomethingNew").Should().Be(AccessLevel.Admin);

        foreach (var name in new[] { "Backup", "backup", "CompactLibrary", "Housekeeping", "UpdateYtDlp", "ApplyReplayGain", "MissingSearch", "SomethingNew" })
        {
            using var refused = await maria.PostAsJsonAsync(UserSession.Uri("/api/v1/command"), new { name });
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, name);
        }

        // Converting is for Manage, song by song.
        foreach (var path in new[] { "/api/v1/command", "/api/v1/song/convert", "/api/v1/song/convert/preview" })
        {
            using var whole = await maria.PostAsJsonAsync(UserSession.Uri(path), new { name = "ConvertFiles", LibraryId = 1 });
            whole.StatusCode.Should().Be(HttpStatusCode.Forbidden, path);
        }

        using var made = await key.PostAsJsonAsync(UserSession.Uri("/api/v1/command"), new { name = "Heartbeat" });
        var heartbeat = (await made.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
        using var search = await maria.PostAsJsonAsync(UserSession.Uri("/api/v1/command"), new { name = "SongSearch", songId = 12345 });
        search.StatusCode.Should().Be(HttpStatusCode.Created);

        (await maria.StatusAsync($"/api/v1/command/{heartbeat}")).Should().Be(HttpStatusCode.Forbidden);
        using var cancel = await maria.DeleteAsync(UserSession.Uri($"/api/v1/command/{heartbeat}"));
        cancel.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var listed = await maria.GetFromJsonAsync<JsonElement>(UserSession.Uri("/api/v1/command"));
        listed.EnumerateArray().Select(command => command.GetProperty("name").GetString()).Should().Equal("SongSearch");
    }

    [Fact]
    public async Task Nobody_below_admin_gets_a_token_for_a_download()
    {
        await _factory.AddUserAsync("maria", "manage");
        using var maria = await _factory.SignedInAsync("maria");

        foreach (var path in new[] { "/api/v1/log/file/wondarr-1.json", "/api/v1/system/backup/1/download" })
        {
            using var refused = await maria.PostAsJsonAsync(UserSession.Uri("/api/v1/system/download-token"), new { path });
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        using var admin = await _factory.SignedInAsync(AdminName);
        using var allowed = await admin.PostAsJsonAsync(UserSession.Uri("/api/v1/system/download-token"), new { path = "/api/v1/log/file/wondarr-1.json" });
        allowed.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("read", "song")]
    [InlineData("manage", "queue,command SongSearch,song")]
    [InlineData("admin", "queue,health,command Backup,command SongSearch,song")]
    public async Task The_event_stream_carries_what_the_level_may_read(string access, string expected)
    {
        await _factory.AddUserAsync("somebody", access);
        using var browser = await _factory.SignedInAsync("somebody");
        using var minted = await browser.PostAsync(UserSession.Uri("/api/v1/system/event-token"), null);
        var token = await minted.Content.ReadFromJsonAsync<JsonElement>();
        token.GetProperty("expiresInSeconds").GetInt32().Should().Be(900);

        await using var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(_factory.Server.BaseAddress, "signalr/events"), options =>
            {
                options.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
                options.AccessTokenProvider = () => Task.FromResult(token.GetProperty("token").GetString());
            })
            .Build();
        var received = new List<string>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<SignalRMessage>("ReceiveMessage", message =>
        {
            var command = message.Name == SignalRMessageNames.Command
                ? " " + ((JsonElement)message.Body.Resource!).GetProperty("name").GetString()
                : string.Empty;

            lock (received)
            {
                received.Add(message.Name + command);
            }

            // Messages arrive in order, so once the last one is here the others would be too.
            if (message.Name == SignalRMessageNames.Song)
            {
                done.TrySetResult();
            }
        });
        await connection.StartAsync();

        var events = _factory.Services.GetRequiredService<IEventAggregator>();
        await events.PublishAsync(new QueueItemChangedEvent(7, 42, QueueItemState.Downloading));
        await events.PublishAsync(new Wondarr.Core.HealthCheck.HealthCheckCompletedEvent([]));
        await events.PublishAsync(new CommandUpdatedEvent(new CommandRecord { Id = 1, Name = "Backup" }));
        await events.PublishAsync(new CommandUpdatedEvent(new CommandRecord { Id = 2, Name = "SongSearch" }));
        await events.PublishAsync(new SongImportedEvent(42, 1, false));
        await done.Task.WaitAsync(TimeSpan.FromSeconds(30));

        received.Should().Equal(expected.Split(','));
    }

    [GeneratedRegex(@"\{(?<name>[^}:]+)(:(?<type>[^}]+))?\}")]
    private static partial Regex Parameter();

    private static string Fill(string path) => Parameter().Replace(path, match => match.Groups["type"].Value switch
    {
        "guid" => Guid.Empty.ToString(),
        _ => 1.ToString(CultureInfo.InvariantCulture),
    });

    private List<(string Method, string Path, AccessLevel? Needed)> Routes() =>
    [
        .. _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .SelectMany(endpoint => (endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["ANY"])
                .Select(method => (method, "/" + endpoint.RoutePattern.RawText!.TrimStart('/'), AccessMiddleware.Needed(endpoint)))),
    ];
}
