using Wondarr.Core.MediaServers;
using Wondarr.Core.Notifications;
using FluentAssertions;
using NSubstitute;
using Xunit;

namespace Wondarr.Core.Tests.MediaServers;

public sealed class AutopulseConnectionTests : IDisposable
{
    private const string Password = "autopulse-pass-9876543210";
    private const string Mask = NotificationSecrets.Mask;

    private readonly MediaServerHarness _harness = new();

    public void Dispose() => _harness.Dispose();

    [Fact]
    public async Task Nothing_is_configured_on_a_new_install()
    {
        var service = _harness.CreateService();

        (await service.GetAutopulseAsync(CancellationToken.None)).Should().Be(
            new AutopulseState(false, null, null, null, null, []));
        (await service.GetAutopulseContextAsync(CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task It_is_saved_in_the_media_servers_setting_beside_the_others_and_read_back_masked()
    {
        var library = await _harness.SeedLibraryAsync("Music", "/data/music");
        var service = _harness.CreateService();

        await service.SaveJellyfinAsync(new JellyfinInput("http://jf:8096", "jellyfin-key-0123456789", null), CancellationToken.None);

        var saved = await service.SaveAutopulseAsync(
            new AutopulseInput("http://AutoPulse:2875/", " admin ", Password, " wondarr ", [new LibraryPathMapping(library, "/media/music")]),
            CancellationToken.None);

        saved.Should().BeEquivalentTo(new AutopulseState(
            true,
            "http://autopulse:2875",
            "admin",
            Mask,
            "wondarr",
            [new LibraryPathMapping(library, "/media/music")]));

        var raw = await _harness.ReadRawSettingsAsync();
        raw.Should().Contain("\"autopulse\"").And.Contain("\"jellyfin\"").And.Contain(Password, "the password is stored, only the API hides it");

        var read = await _harness.CreateService().GetAutopulseAsync(CancellationToken.None);
        read.Should().BeEquivalentTo(saved);

        var context = await _harness.CreateService().GetAutopulseContextAsync(CancellationToken.None);
        context!.Connection.Should().Be(new AutopulseConnection(new Uri("http://autopulse:2875"), "admin", Password, "wondarr"));
        context.Paths.Should().Equal(new Dictionary<long, string> { [library] = "/media/music" });
    }

    [Fact]
    public async Task A_blank_trigger_is_the_default_and_no_login_means_no_password()
    {
        var saved = await _harness.CreateService().SaveAutopulseAsync(
            new AutopulseInput("http://ap:2875", string.Empty, Password, null, null),
            CancellationToken.None);

        saved.Should().BeEquivalentTo(new AutopulseState(true, "http://ap:2875", string.Empty, null, "wondarr", []));
        (await _harness.ReadRawSettingsAsync()).Should().NotContain(Password);

        var context = await _harness.CreateService().GetAutopulseContextAsync(CancellationToken.None);
        context!.Connection.Username.Should().BeEmpty();
        context.Connection.Password.Should().BeEmpty();
    }

    [Fact]
    public async Task A_user_may_have_an_empty_password()
    {
        var saved = await _harness.CreateService().SaveAutopulseAsync(
            new AutopulseInput("http://ap:2875", "admin", string.Empty, "wondarr", null),
            CancellationToken.None);

        saved.Password.Should().BeNull();
        (await _harness.CreateService().GetAutopulseContextAsync(CancellationToken.None))!.Connection.Password.Should().BeEmpty();
    }

    [Fact]
    public async Task The_masked_password_keeps_the_stored_one_while_the_address_is_the_same()
    {
        await _harness.CreateService().SaveAutopulseAsync(
            new AutopulseInput("http://ap:2875", "admin", Password, "wondarr", null),
            CancellationToken.None);

        var kept = await _harness.CreateService().SaveAutopulseAsync(
            new AutopulseInput("HTTP://AP:2875/autopulse/", "admin", Mask, "other", null),
            CancellationToken.None);

        kept.Password.Should().Be(Mask);
        var stored = (await _harness.ReadSettingsAsync())!.Autopulse!;
        stored.Password.Should().Be(Password);
        stored.Trigger.Should().Be("other");
    }

    [Fact]
    public async Task The_masked_password_for_another_address_must_be_entered_again()
    {
        await _harness.CreateService().SaveAutopulseAsync(
            new AutopulseInput("http://ap:2875", "admin", Password, "wondarr", null),
            CancellationToken.None);

        var save = () => _harness.CreateService().SaveAutopulseAsync(
            new AutopulseInput("http://elsewhere:2875", "admin", Mask, "wondarr", null),
            CancellationToken.None);
        var test = () => _harness.CreateService().TestAutopulseAsync(
            new AutopulseInput("http://ap:9999", "admin", Mask, "wondarr", null),
            CancellationToken.None);

        var thrown = (await save.Should().ThrowAsync<SecretReentryException>()).Which;
        thrown.Field.Should().Be("password");
        thrown.Message.Should().NotContain(Password);
        await test.Should().ThrowAsync<SecretReentryException>();
        (await _harness.ReadSettingsAsync())!.Autopulse!.Url.Should().Be("http://ap:2875", "nothing was saved");
        _harness.Autopulse.ReceivedCalls().Should().BeEmpty();

        await _harness.CreateService().SaveAutopulseAsync(
            new AutopulseInput("http://elsewhere:2875", "admin", "another-pass-0123456789", "wondarr", null),
            CancellationToken.None);
    }

    [Fact]
    public async Task The_mask_with_nothing_stored_is_not_a_password()
    {
        var act = () => _harness.CreateService().SaveAutopulseAsync(
            new AutopulseInput("http://ap:2875", "admin", Mask, "wondarr", null),
            CancellationToken.None);

        (await act.Should().ThrowAsync<NotificationValidationException>()).Which.Field.Should().Be("password");
        (await _harness.ReadRawSettingsAsync()).Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("autopulse")]
    [InlineData("ftp://autopulse")]
    [InlineData("http://user:pass@autopulse:2875")]
    [InlineData("http://autopulse:2875?x=1")]
    public async Task An_address_that_is_not_absolute_http_is_refused(string? url)
    {
        var act = () => _harness.CreateService().SaveAutopulseAsync(
            new AutopulseInput(url, "admin", Password, "wondarr", null),
            CancellationToken.None);

        (await act.Should().ThrowAsync<NotificationValidationException>()).Which.Field.Should().Be("url");
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("a/b")]
    [InlineData("a?b")]
    [InlineData("Ünï")]
    [InlineData("a.b")]
    public async Task A_trigger_name_outside_letters_digits_dash_and_underscore_is_refused(string trigger)
    {
        var act = () => _harness.CreateService().SaveAutopulseAsync(
            new AutopulseInput("http://ap:2875", "admin", Password, trigger, null),
            CancellationToken.None);

        (await act.Should().ThrowAsync<NotificationValidationException>()).Which.Field.Should().Be("trigger");
        (await _harness.ReadRawSettingsAsync()).Should().BeNull();
    }

    [Theory]
    [InlineData("wondarr")]
    [InlineData("My_Trigger-2")]
    public async Task A_trigger_name_of_letters_digits_dash_and_underscore_is_kept(string trigger)
    {
        var saved = await _harness.CreateService().SaveAutopulseAsync(
            new AutopulseInput("http://ap:2875", "admin", Password, trigger, null),
            CancellationToken.None);

        saved.Trigger.Should().Be(trigger);
    }

    [Fact]
    public async Task A_user_name_with_a_colon_is_refused()
    {
        var act = () => _harness.CreateService().SaveAutopulseAsync(
            new AutopulseInput("http://ap:2875", "ad:min", Password, "wondarr", null),
            CancellationToken.None);

        (await act.Should().ThrowAsync<NotificationValidationException>()).Which.Field.Should().Be("username");
    }

    [Fact]
    public async Task Blank_and_unknown_library_paths_are_not_stored_and_a_removed_library_drops_its_mapping()
    {
        var kept = await _harness.SeedLibraryAsync("Music", "/data/music");
        var blank = await _harness.SeedLibraryAsync("Other", "/data/other");
        var removed = await _harness.SeedLibraryAsync("Gone", "/data/gone");

        var saved = await _harness.CreateService().SaveAutopulseAsync(
            new AutopulseInput(
                "http://ap:2875",
                "admin",
                Password,
                "wondarr",
                [
                    new LibraryPathMapping(kept, " /media/music "),
                    new LibraryPathMapping(blank, "  "),
                    new LibraryPathMapping(9999, "/nowhere"),
                    new LibraryPathMapping(removed, "/media/gone"),
                ]),
            CancellationToken.None);

        saved.Paths.Should().BeEquivalentTo([new LibraryPathMapping(kept, "/media/music"), new LibraryPathMapping(removed, "/media/gone")]);

        await _harness.RemoveLibraryAsync(removed);

        (await _harness.CreateService().GetAutopulseAsync(CancellationToken.None)).Paths
            .Should().Equal(new LibraryPathMapping(kept, "/media/music"));
    }

    [Fact]
    public async Task A_path_with_a_control_character_is_refused()
    {
        var library = await _harness.SeedLibraryAsync("Music", "/data/music");

        var act = () => _harness.CreateService().SaveAutopulseAsync(
            new AutopulseInput("http://ap:2875", "admin", Password, "wondarr", [new LibraryPathMapping(library, "/media\nmusic")]),
            CancellationToken.None);

        (await act.Should().ThrowAsync<NotificationValidationException>()).Which.Field.Should().Be("paths");
    }

    [Fact]
    public async Task Removing_autopulse_leaves_the_others_and_the_row_goes_when_nothing_is_left()
    {
        var service = _harness.CreateService();

        await service.SaveNavidromeAsync(new NavidromeInput("http://nd:4533", "wondarr", "navidrome-pass-9876543210"), CancellationToken.None);
        await service.SaveAutopulseAsync(new AutopulseInput("http://ap:2875", "admin", Password, "wondarr", null), CancellationToken.None);

        await _harness.CreateService().RemoveAutopulseAsync(CancellationToken.None);

        var stored = await _harness.ReadSettingsAsync();
        stored!.Autopulse.Should().BeNull();
        stored.Navidrome.Should().NotBeNull();

        await _harness.CreateService().RemoveNavidromeAsync(CancellationToken.None);
        (await _harness.ReadRawSettingsAsync()).Should().BeNull();

        await _harness.CreateService().RemoveAutopulseAsync(CancellationToken.None);
    }

    [Fact]
    public async Task The_password_is_registered_with_the_redactor_on_save_and_on_load()
    {
        await _harness.CreateService().SaveAutopulseAsync(
            new AutopulseInput("http://ap:2875", "admin", Password, "wondarr", null),
            CancellationToken.None);

        _harness.Secrets.Redact($"x {Password} y").Should().NotContain(Password);
    }

    [Fact]
    public async Task Testing_reports_ok_and_checks_with_the_password_the_request_carries()
    {
        var result = await _harness.CreateService().TestAutopulseAsync(
            new AutopulseInput("http://ap:2875/", "admin", Password, "wondarr", null),
            CancellationToken.None);

        result.Should().Be(new MediaServerTestResult(true, null, null, null, []));
        await _harness.Autopulse.Received(1).CheckAsync(
            Arg.Is<AutopulseConnection>(connection =>
                connection.Server == new Uri("http://ap:2875")
                && connection.Username == "admin"
                && connection.Password == Password
                && connection.Trigger == "wondarr"),
            Arg.Any<CancellationToken>());
        await _harness.Autopulse.DidNotReceiveWithAnyArgs().NotifyUpdatedAsync(default!, default!, default);
        (await _harness.ReadRawSettingsAsync()).Should().BeNull("a test saves nothing");
    }

    [Fact]
    public async Task Testing_uses_the_stored_password_for_the_mask()
    {
        await _harness.CreateService().SaveAutopulseAsync(
            new AutopulseInput("http://ap:2875", "admin", Password, "wondarr", null),
            CancellationToken.None);

        await _harness.CreateService().TestAutopulseAsync(
            new AutopulseInput("http://ap:2875", "admin", Mask, "wondarr", null),
            CancellationToken.None);

        await _harness.Autopulse.Received(1).CheckAsync(
            Arg.Is<AutopulseConnection>(connection => connection.Password == Password),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Testing_reports_every_failure_as_a_result_without_the_password()
    {
        _harness.Autopulse.CheckAsync(Arg.Any<AutopulseConnection>(), Arg.Any<CancellationToken>())
            .Returns(
                _ => Task.FromException(new MediaServerUnauthorizedException($"autopulse refused POST /triggers/wondarr with 401 {Password}")),
                _ => Task.FromException(new MediaServerException("autopulse has no trigger named wondarr")),
                _ => Task.FromException(new MediaServerException("autopulse could not be reached: refused")),
                _ => Task.FromException(new MediaServerException("autopulse answered 500 for POST /triggers/wondarr.")));

        var input = new AutopulseInput("http://ap:2875", "admin", Password, "wondarr", null);

        var refused = await _harness.CreateService().TestAutopulseAsync(input, CancellationToken.None);
        var missing = await _harness.CreateService().TestAutopulseAsync(input, CancellationToken.None);
        var down = await _harness.CreateService().TestAutopulseAsync(input, CancellationToken.None);
        var status = await _harness.CreateService().TestAutopulseAsync(input, CancellationToken.None);

        refused.Should().Be(new MediaServerTestResult(false, null, null, "autopulse refused the username or password", []));
        missing.Error.Should().Be("autopulse has no trigger named wondarr");
        down.Error.Should().StartWith("autopulse could not be reached");
        status.Error.Should().Contain("500");
        new[] { refused, missing, down, status }.Should().OnlyContain(result => !result.Ok && !result.Error!.Contains(Password));
    }

    [Fact]
    public async Task Saving_does_not_need_autopulse_to_be_up()
    {
        await _harness.CreateService().SaveAutopulseAsync(
            new AutopulseInput("http://ap:2875", "admin", Password, "wondarr", null),
            CancellationToken.None);

        _harness.Autopulse.ReceivedCalls().Should().BeEmpty();
    }
}
