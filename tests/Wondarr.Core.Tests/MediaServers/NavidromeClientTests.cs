using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using Wondarr.Core.MediaServers;
using Wondarr.Core.Tests.Plex;
using FluentAssertions;
using Xunit;

namespace Wondarr.Core.Tests.MediaServers;

public class NavidromeClientTests
{
    private const string Password = "p4ss/w0rd & more+";

    private static readonly NavidromeCredentials Credentials =
        new(new Uri("http://navidrome.example:4533/"), "wondarr", Password);

    [Fact]
    public async Task A_call_is_a_form_POST_that_carries_a_salted_token_and_never_the_password()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Json("navidrome", "ping.json"));

        await CreateClient(handler).PingAsync(Credentials, CancellationToken.None);

        var request = handler.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Post);
        request.Uri.AbsoluteUri.Should().Be("http://navidrome.example:4533/rest/ping");
        request.Uri.Query.Should().BeEmpty("nothing about the login belongs in a URL");
        request.ContentType.Should().Be("application/x-www-form-urlencoded");
        request.Authorization.Should().BeNull();

        var form = HttpUtility.ParseQueryString(request.Body);
        form["u"].Should().Be("wondarr");
        form["v"].Should().Be("1.16.1");
        form["c"].Should().Be("wondarr");
        form["f"].Should().Be("json");
        form["s"].Should().MatchRegex("^[0-9a-f]{12,}$");
        form["t"].Should().Be(Md5(Password + form["s"]));
        form["t"].Should().MatchRegex("^[0-9a-f]{32}$");

        request.Body.Should().NotContain(Password).And.NotContain(Uri.EscapeDataString(Password));
        form["p"].Should().BeNull();
    }

    [Fact]
    public async Task Every_request_gets_a_new_salt()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Json("navidrome", "ping.json"));
        var client = CreateClient(handler);

        for (var index = 0; index < 5; index++)
        {
            await client.PingAsync(Credentials, CancellationToken.None);
        }

        var salts = handler.Requests.Select(request => HttpUtility.ParseQueryString(request.Body)["s"]).ToList();
        salts.Distinct().Should().HaveCount(5);
    }

    [Fact]
    public async Task A_reverse_proxy_path_is_kept()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Json("navidrome", "ping.json"));

        await CreateClient(handler).PingAsync(
            Credentials with { Server = new Uri("https://home.example/music") },
            CancellationToken.None);

        handler.Requests.Single().Uri.AbsoluteUri.Should().Be("https://home.example/music/rest/ping");
    }

    [Fact]
    public async Task Ping_reads_the_type_and_version()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Json("navidrome", "ping.json"));

        var info = await CreateClient(handler).PingAsync(Credentials, CancellationToken.None);

        info.Type.Should().Be("navidrome");
        info.ServerVersion.Should().Be("0.54.5 (abcdef0)");
    }

    [Theory]
    [InlineData("get-user-admin.json", true)]
    [InlineData("get-user-not-admin.json", false)]
    public async Task GetUser_asks_for_the_same_user_and_reads_the_admin_role(string fixture, bool admin)
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Json("navidrome", fixture));

        var user = await CreateClient(handler).GetUserAsync(Credentials, CancellationToken.None);

        user.AdminRole.Should().Be(admin);
        user.Username.Should().Be("wondarr");

        var request = handler.Requests.Single();
        request.Uri.AbsoluteUri.Should().Be("http://navidrome.example:4533/rest/getUser");
        HttpUtility.ParseQueryString(request.Body)["username"].Should().Be("wondarr");
    }

    [Theory]
    [InlineData("scan-status-idle.json", false)]
    [InlineData("scan-status-scanning.json", true)]
    public async Task GetScanStatus_reads_whether_a_scan_is_running(string fixture, bool scanning)
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Json("navidrome", fixture));

        var status = await CreateClient(handler).GetScanStatusAsync(Credentials, CancellationToken.None);

        status.Scanning.Should().Be(scanning);
        handler.Requests.Single().Uri.AbsoluteUri.Should().Be("http://navidrome.example:4533/rest/getScanStatus");
    }

    [Fact]
    public async Task StartScan_asks_for_a_quick_scan_with_no_target_and_no_fullScan()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Json("navidrome", "start-scan.json"));

        await CreateClient(handler).StartScanAsync(Credentials, CancellationToken.None);

        var request = handler.Requests.Single();
        request.Uri.AbsoluteUri.Should().Be("http://navidrome.example:4533/rest/startScan");

        var form = HttpUtility.ParseQueryString(request.Body);
        form.AllKeys.Should().BeEquivalentTo("u", "t", "s", "v", "c", "f");
    }

    [Fact]
    public async Task A_wrong_password_with_HTTP_200_is_unauthorised()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Json("navidrome", "error-wrong-password.json"));

        var act = () => CreateClient(handler).PingAsync(Credentials, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<MediaServerUnauthorizedException>()).Which;
        thrown.Message.Should().Contain("user name or password").And.Contain("40");
        AssertNoSecrets(thrown, handler);
    }

    [Theory]
    [InlineData(40)]
    [InlineData(41)]
    [InlineData(43)]
    [InlineData(44)]
    public async Task The_bad_credential_codes_are_unauthorised(int code)
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Body(Envelope(code)));

        var act = () => CreateClient(handler).GetScanStatusAsync(Credentials, CancellationToken.None);

        await act.Should().ThrowAsync<MediaServerUnauthorizedException>();
    }

    [Fact]
    public async Task Code_50_says_the_user_must_be_an_admin()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Json("navidrome", "error-not-admin.json"));

        var act = () => CreateClient(handler).StartScanAsync(Credentials, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<MediaServerUnauthorizedException>()).Which;
        thrown.Message.Should().Contain("must be an admin");
        thrown.Message.Should().NotContain("not authorized for the given operation", "the server's own words are response content");
    }

    [Fact]
    public async Task An_error_envelope_on_a_4xx_or_5xx_is_still_read()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Body(Envelope(40), HttpStatusCode.Unauthorized));

        var act = () => CreateClient(handler).PingAsync(Credentials, CancellationToken.None);

        (await act.Should().ThrowAsync<MediaServerUnauthorizedException>()).Which.Message.Should().Contain("40");

        var serverError = new RecordingHandler(_ => MediaServerFixtures.Body(Envelope(0), HttpStatusCode.InternalServerError));

        var other = () => CreateClient(serverError).PingAsync(Credentials, CancellationToken.None);

        (await other.Should().ThrowAsync<MediaServerException>()).Which.Should().NotBeOfType<MediaServerUnauthorizedException>();
    }

    [Fact]
    public async Task Any_other_failed_code_is_a_failure_and_a_401_without_an_envelope_is_unauthorised()
    {
        var failed = new RecordingHandler(_ => MediaServerFixtures.Body(Envelope(70)));

        var act = () => CreateClient(failed).PingAsync(Credentials, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<MediaServerException>()).Which;
        thrown.Should().NotBeOfType<MediaServerUnauthorizedException>();
        thrown.Message.Should().Contain("70");

        var proxy = new RecordingHandler(_ => MediaServerFixtures.Body("denied", HttpStatusCode.Unauthorized));

        await ((Func<Task>)(() => CreateClient(proxy).PingAsync(Credentials, CancellationToken.None)))
            .Should().ThrowAsync<MediaServerUnauthorizedException>();

        var down = new RecordingHandler(_ => MediaServerFixtures.Body("<html>", HttpStatusCode.BadGateway));

        (await ((Func<Task>)(() => CreateClient(down).PingAsync(Credentials, CancellationToken.None)))
            .Should().ThrowAsync<MediaServerException>()).Which.Message.Should().Contain("502").And.NotContain("<html>");
    }

    [Fact]
    public async Task An_unreadable_answer_with_200_is_a_failure()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Body("<html>login</html>"));

        var act = () => CreateClient(handler).PingAsync(Credentials, CancellationToken.None);

        (await act.Should().ThrowAsync<MediaServerException>()).Which.Message.Should().Contain("unreadable");
    }

    [Fact]
    public async Task A_getUser_answer_with_no_user_is_unreadable()
    {
        var handler = new RecordingHandler(_ => MediaServerFixtures.Json("navidrome", "ping.json"));

        var act = () => CreateClient(handler).GetUserAsync(Credentials, CancellationToken.None);

        await act.Should().ThrowAsync<MediaServerException>();
    }

    [Fact]
    public async Task A_response_over_a_megabyte_is_refused()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new UnknownLengthContent(new string('x', MediaServerHttp.MaxResponseBytes + 1)),
        });

        var act = () => CreateClient(handler).PingAsync(Credentials, CancellationToken.None);

        await act.Should().ThrowAsync<MediaServerException>();
    }

    [Fact]
    public async Task A_slow_server_and_an_unreachable_one_fail_without_the_password()
    {
        var slow = new NavidromeClient(new StubHttpClientFactory(new SlowHttpMessageHandler(), TimeSpan.FromMilliseconds(100)));

        var act = () => slow.StartScanAsync(Credentials, CancellationToken.None);

        (await act.Should().ThrowAsync<MediaServerException>()).Which.Message.Should().Contain("did not answer");

        var down = new RecordingHandler(_ => throw new HttpRequestException("Connection refused"));

        var unreachable = () => CreateClient(down).StartScanAsync(Credentials, CancellationToken.None);

        (await unreachable.Should().ThrowAsync<MediaServerException>()).Which.Message.Should().NotContain(Password);
    }

    [Fact]
    public async Task A_body_that_stalls_after_the_headers_times_out()
    {
        var client = new NavidromeClient(new StubHttpClientFactory(new StalledBodyHandler(), TimeSpan.FromMilliseconds(300)));

        var act = () => client.StartScanAsync(Credentials, CancellationToken.None);

        (await act.Should().ThrowAsync<MediaServerException>()).Which.Message.Should().Contain("did not answer");
    }

    private static void AssertNoSecrets(Exception exception, RecordingHandler handler)
    {
        var salt = HttpUtility.ParseQueryString(handler.Requests.Single().Body)["s"]!;

        exception.Message.Should().NotContain(Password).And.NotContain(salt);
        Regex.IsMatch(exception.Message, "[0-9a-f]{32}").Should().BeFalse("the token is not repeated");
    }

    private static string Envelope(int code) =>
        "{\"subsonic-response\":{\"status\":\"failed\",\"version\":\"1.16.1\",\"error\":{\"code\":" + code + ",\"message\":\"leaked server words\"}}}";

    private static string Md5(string text) =>
#pragma warning disable CA5351 // Verifying the Subsonic token, which is defined as an MD5.
        Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(text)));
#pragma warning restore CA5351

    private static NavidromeClient CreateClient(HttpMessageHandler handler) => new(new StubHttpClientFactory(handler));
}
