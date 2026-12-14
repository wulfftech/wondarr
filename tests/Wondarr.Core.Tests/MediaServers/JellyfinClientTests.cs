using System.Net;
using System.Text.Json;
using Wondarr.Core.MediaServers;
using Wondarr.Core.Tests.Plex;
using FluentAssertions;
using Xunit;

namespace Wondarr.Core.Tests.MediaServers;

public class JellyfinClientTests
{
    private const string Key = "jf-api-key-0123456789abcdef";

    private static readonly Uri Server = new("https://jellyfin.example:8920/");

    [Fact]
    public async Task NotifyUpdated_posts_every_folder_in_one_call_with_the_key_only_in_the_header()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Empty(HttpStatusCode.NoContent));

        await CreateClient(handler).NotifyUpdatedAsync(
            Server,
            Key,
            ["/media/music/Artist/Album One", "/media/music/Artist/Album Two"],
            CancellationToken.None);

        var request = handler.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Post);
        request.Uri.AbsoluteUri.Should().Be("https://jellyfin.example:8920/Library/Media/Updated");
        request.Uri.Query.Should().BeEmpty("a key in a query string lands in proxy logs");
        request.Authorization.Should().Be($"MediaBrowser Token=\"{Key}\"");
        request.Headers.Keys.Should().NotContain(name => name.StartsWith("X-Emby", StringComparison.OrdinalIgnoreCase));
        request.ContentType.Should().Be("application/json");
        request.Body.Should().NotContain(Key);

        using var body = JsonDocument.Parse(request.Body);
        var updates = body.RootElement.GetProperty("Updates").EnumerateArray().ToList();
        updates.Select(update => update.GetProperty("Path").GetString()).Should().Equal(
            "/media/music/Artist/Album One",
            "/media/music/Artist/Album Two");
        updates.Should().OnlyContain(update => update.GetProperty("UpdateType").GetString() == "Modified");
    }

    [Fact]
    public async Task A_reverse_proxy_path_is_kept()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Empty(HttpStatusCode.NoContent));

        await CreateClient(handler).NotifyUpdatedAsync(
            new Uri("https://home.example/jellyfin"),
            Key,
            ["/media/music"],
            CancellationToken.None);

        handler.Requests.Single().Uri.AbsoluteUri.Should().Be("https://home.example/jellyfin/Library/Media/Updated");
    }

    [Fact]
    public async Task GetServerInfo_reads_the_name_and_version_and_asks_for_it_with_GET()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Json("jellyfin", "system-info.json"));

        var info = await CreateClient(handler).GetServerInfoAsync(Server, Key, CancellationToken.None);

        info.ServerName.Should().Be("Home Jellyfin");
        info.Version.Should().Be("10.10.7");
        handler.Requests.Single().Method.Should().Be(HttpMethod.Get);
        handler.Requests.Single().Uri.AbsoluteUri.Should().Be("https://jellyfin.example:8920/System/Info");
        handler.Requests.Single().Authorization.Should().Be($"MediaBrowser Token=\"{Key}\"");
    }

    [Fact]
    public async Task GetVirtualFolders_reads_names_types_locations_and_ids()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Json("jellyfin", "virtual-folders.json"));

        var folders = await CreateClient(handler).GetVirtualFoldersAsync(Server, Key, CancellationToken.None);

        folders.Should().HaveCount(3);
        folders[0].Should().BeEquivalentTo(new JellyfinVirtualFolder(
            "Music",
            "music",
            ["/media/music"],
            "a1b2c3d4e5f60718293a4b5c6d7e8f90"));
        folders[1].Locations.Should().Equal("/media/films", "/media/films-4k");
        folders[2].CollectionType.Should().BeNull("a mixed library has no collection type");
        folders[2].Locations.Should().BeEmpty();
        handler.Requests.Single().Uri.AbsoluteUri.Should().Be("https://jellyfin.example:8920/Library/VirtualFolders");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A_401_or_403_is_unauthorised_and_names_no_key(HttpStatusCode status)
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Body("{\"detail\":\"" + Key + "\"}", status));

        var act = () => CreateClient(handler).GetServerInfoAsync(Server, Key, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<MediaServerUnauthorizedException>()).Which;
        thrown.Message.Should().NotContain(Key).And.Contain("/System/Info").And.Contain(((int)status).ToString());
    }

    [Fact]
    public async Task A_server_error_is_a_failure_that_does_not_carry_the_body()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Body("secret body " + Key, HttpStatusCode.InternalServerError));

        var act = () => CreateClient(handler).NotifyUpdatedAsync(Server, Key, ["/media/music"], CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<MediaServerException>()).Which;
        thrown.Should().NotBeOfType<MediaServerUnauthorizedException>();
        thrown.Message.Should().Contain("500").And.NotContain(Key).And.NotContain("secret body");
    }

    [Fact]
    public async Task An_answer_that_is_not_JSON_is_an_unreadable_failure()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Body("<html>proxy error</html>"));

        var act = () => CreateClient(handler).GetServerInfoAsync(Server, Key, CancellationToken.None);

        (await act.Should().ThrowAsync<MediaServerException>()).Which.Message
            .Should().Contain("unreadable").And.NotContain("proxy error");
    }

    [Fact]
    public async Task A_virtual_folder_list_that_is_not_an_array_is_unreadable()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Body("{}"));

        var act = () => CreateClient(handler).GetVirtualFoldersAsync(Server, Key, CancellationToken.None);

        await act.Should().ThrowAsync<MediaServerException>();
    }

    [Fact]
    public async Task A_response_over_a_megabyte_is_refused_whether_or_not_its_length_is_declared()
    {
        var huge = "[" + new string(' ', MediaServerHttp.MaxResponseBytes + 10) + "]";

        var declared = new RecordingHandler(_ => MediaServerFixtures.Body(huge));
        var undeclared = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new UnknownLengthContent(huge) });

        foreach (var handler in new[] { declared, undeclared })
        {
            var act = () => CreateClient(handler).GetVirtualFoldersAsync(Server, Key, CancellationToken.None);

            (await act.Should().ThrowAsync<MediaServerException>()).Which.Message.Should().Contain("1 MB");
        }
    }

    [Fact]
    public async Task A_server_that_does_not_answer_in_time_is_a_failure()
    {
        var client = new JellyfinClient(new StubHttpClientFactory(new SlowHttpMessageHandler(), TimeSpan.FromMilliseconds(100)));

        var act = () => client.GetServerInfoAsync(Server, Key, CancellationToken.None);

        (await act.Should().ThrowAsync<MediaServerException>()).Which.Message.Should().Contain("did not answer");
    }

    [Fact]
    public async Task A_body_that_stalls_after_the_headers_times_out_like_a_slow_server()
    {
        var client = new JellyfinClient(new StubHttpClientFactory(new StalledBodyHandler(), TimeSpan.FromMilliseconds(300)));

        var act = () => client.GetServerInfoAsync(Server, Key, CancellationToken.None);

        (await act.Should().ThrowAsync<MediaServerException>()).Which.Message.Should().Contain("did not answer");
    }

    [Fact]
    public async Task A_caller_cancelling_during_a_stalled_body_still_cancels()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var client = new JellyfinClient(new StubHttpClientFactory(new StalledBodyHandler(), TimeSpan.FromSeconds(30)));

        var act = () => client.GetServerInfoAsync(Server, Key, cancel.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task An_unreachable_server_is_a_failure_that_names_no_key()
    {
        var handler = new RecordingHandler(_ => throw new HttpRequestException("Connection refused"));

        var act = () => CreateClient(handler).GetServerInfoAsync(Server, Key, CancellationToken.None);

        (await act.Should().ThrowAsync<MediaServerException>()).Which.Message
            .Should().Contain("could not be reached").And.NotContain(Key);
    }

    [Fact]
    public async Task A_cancelled_call_stays_a_cancellation()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var client = new JellyfinClient(new StubHttpClientFactory(new SlowHttpMessageHandler()));

        var act = () => client.GetServerInfoAsync(Server, Key, cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private static JellyfinClient CreateClient(HttpMessageHandler handler) => new(new StubHttpClientFactory(handler));
}
