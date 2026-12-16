using System.Net;
using System.Text;
using Wondarr.Core.MediaServers;
using Wondarr.Core.Tests.Plex;
using FluentAssertions;
using Xunit;

namespace Wondarr.Core.Tests.MediaServers;

public class AutopulseClientTests
{
    private const string Password = "ap-pass-0123456789";

    private static readonly Uri Server = new("http://autopulse:2875/");

    private static readonly AutopulseConnection Connection = new(Server, "admin", Password, "wondarr");

    [Fact]
    public async Task A_scan_is_a_GET_on_the_trigger_with_the_escaped_path_and_basic_auth()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Body("{}"));

        await CreateClient(handler).NotifyUpdatedAsync(
            Connection with { Trigger = "my trigger/1" },
            "/media/music/Artist & Co/Album #1?",
            CancellationToken.None);

        var request = handler.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Get);
        request.Uri.AbsolutePath.Should().Be("/triggers/my%20trigger%2F1");
        request.Uri.Query.Should().Be("?path=%2Fmedia%2Fmusic%2FArtist%20%26%20Co%2FAlbum%20%231%3F");
        request.Authorization.Should().Be("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"admin:{Password}")));
        request.Uri.AbsoluteUri.Should().NotContain(Password);
        request.Body.Should().BeEmpty();
    }

    [Fact]
    public async Task A_windows_path_is_escaped_whole()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Body("{}"));

        await CreateClient(handler).NotifyUpdatedAsync(Connection, @"D:\Music\Artist\Album", CancellationToken.None);

        handler.Requests.Single().Uri.Query.Should().Be("?path=D%3A%5CMusic%5CArtist%5CAlbum");
    }

    [Fact]
    public async Task Without_a_user_name_no_authorization_header_is_sent()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Body("{}"));

        await CreateClient(handler).NotifyUpdatedAsync(
            Connection with { Username = string.Empty, Password = string.Empty },
            "/media/music",
            CancellationToken.None);

        handler.Requests.Single().Authorization.Should().BeNull();
        handler.Requests.Single().Headers.Keys.Should().NotContain("Authorization");
    }

    [Fact]
    public async Task A_user_with_an_empty_password_still_sends_basic_auth()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Body("{}"));

        await CreateClient(handler).NotifyUpdatedAsync(Connection with { Password = string.Empty }, "/m", CancellationToken.None);

        handler.Requests.Single().Authorization.Should().Be("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:")));
    }

    [Fact]
    public async Task A_reverse_proxy_path_is_kept()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Body("{}"));

        await CreateClient(handler).NotifyUpdatedAsync(
            Connection with { Server = new Uri("https://home.example/autopulse") },
            "/m",
            CancellationToken.None);

        handler.Requests.Single().Uri.AbsolutePath.Should().Be("/autopulse/triggers/wondarr");
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.NoContent)]
    public async Task The_scan_is_done_on_200_and_on_204(HttpStatusCode status)
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Empty(status));

        var act = () => CreateClient(handler).NotifyUpdatedAsync(Connection, "/m", CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A_refused_login_is_an_unauthorized_failure_without_the_password(HttpStatusCode status)
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Body("\"Authentication required\"", status));

        var act = () => CreateClient(handler).NotifyUpdatedAsync(Connection, "/m", CancellationToken.None);

        (await act.Should().ThrowAsync<MediaServerUnauthorizedException>()).Which.Message
            .Should().NotContain(Password).And.NotContain("Authentication required");
    }

    [Fact]
    public async Task An_unknown_trigger_names_the_trigger()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Body("Trigger not found", HttpStatusCode.NotFound));

        var act = () => CreateClient(handler).NotifyUpdatedAsync(Connection, "/m", CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<MediaServerException>()).Which;
        thrown.Should().NotBeOfType<MediaServerUnauthorizedException>();
        thrown.Message.Should().Be("autopulse has no trigger named wondarr");
    }

    [Fact]
    public async Task Any_other_failure_carries_the_status_and_no_body()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Body("secret-detail", HttpStatusCode.InternalServerError));

        var act = () => CreateClient(handler).NotifyUpdatedAsync(Connection, "/m", CancellationToken.None);

        (await act.Should().ThrowAsync<MediaServerException>()).Which.Message
            .Should().Contain("500").And.NotContain("secret-detail").And.NotContain(Password);
    }

    [Fact]
    public async Task A_server_that_cannot_be_reached_is_a_failure()
    {
        var handler = new RecordingHandler(_ => throw new HttpRequestException("refused"));

        var act = () => CreateClient(handler).NotifyUpdatedAsync(Connection, "/m", CancellationToken.None);

        (await act.Should().ThrowAsync<MediaServerException>()).Which.Message
            .Should().StartWith("autopulse could not be reached").And.NotContain(Password);
    }

    [Fact]
    public async Task A_server_that_does_not_answer_in_time_is_a_failure()
    {
        var client = new AutopulseClient(new StubHttpClientFactory(new SlowHttpMessageHandler(), TimeSpan.FromMilliseconds(100)));

        var act = () => client.NotifyUpdatedAsync(Connection, "/m", CancellationToken.None);

        (await act.Should().ThrowAsync<MediaServerException>()).Which.Message.Should().Contain("did not answer");
    }

    [Fact]
    public async Task A_blank_path_is_refused_before_anything_is_sent()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Body("{}"));

        var act = () => CreateClient(handler).NotifyUpdatedAsync(Connection, " ", CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task The_check_posts_an_empty_object_so_no_scan_is_queued()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Body("Invalid request", HttpStatusCode.BadRequest));

        await CreateClient(handler).CheckAsync(Connection, CancellationToken.None);

        var request = handler.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Post);
        request.Uri.AbsoluteUri.Should().Be("http://autopulse:2875/triggers/wondarr");
        request.Uri.Query.Should().BeEmpty("no path, so no event can be queued");
        request.Body.Should().Be("{}");
        request.Authorization.Should().StartWith("Basic ");
    }

    [Fact]
    public async Task The_check_reports_an_unknown_trigger_and_a_refused_login()
    {
        var missing = new RecordingHandler(_ => MediaServerFixtures.Body("Trigger not found", HttpStatusCode.NotFound));
        var refused = new RecordingHandler(_ => MediaServerFixtures.Body("\"Authentication required\"", HttpStatusCode.Unauthorized));

        var notFound = () => CreateClient(missing).CheckAsync(Connection, CancellationToken.None);
        var unauthorized = () => CreateClient(refused).CheckAsync(Connection, CancellationToken.None);

        (await notFound.Should().ThrowAsync<MediaServerException>()).Which.Message
            .Should().Be("autopulse has no trigger named wondarr");
        await unauthorized.Should().ThrowAsync<MediaServerUnauthorizedException>();
    }

    [Fact]
    public async Task The_check_reports_any_other_status()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Body("Unable to parse request", HttpStatusCode.InternalServerError));

        var act = () => CreateClient(handler).CheckAsync(Connection, CancellationToken.None);

        (await act.Should().ThrowAsync<MediaServerException>()).Which.Message.Should().Contain("500");
    }

    private static AutopulseClient CreateClient(HttpMessageHandler handler) => new(new StubHttpClientFactory(handler));
}
