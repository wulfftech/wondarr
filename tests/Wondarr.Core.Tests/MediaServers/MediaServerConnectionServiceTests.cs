using Wondarr.Core.MediaServers;
using Wondarr.Core.Notifications;
using FluentAssertions;
using NSubstitute;
using Xunit;

namespace Wondarr.Core.Tests.MediaServers;

public sealed class MediaServerConnectionServiceTests : IDisposable
{
    private const string Key = "jellyfin-key-0123456789";
    private const string Password = "navidrome-pass-9876543210";
    private const string Mask = NotificationSecrets.Mask;

    private readonly MediaServerHarness _harness = new();

    public void Dispose() => _harness.Dispose();

    [Fact]
    public async Task Nothing_is_configured_on_a_new_install()
    {
        var service = _harness.CreateService();

        (await service.GetJellyfinAsync(CancellationToken.None)).Should().Be(
            new JellyfinState(false, null, null, []));
        (await service.GetNavidromeAsync(CancellationToken.None)).Should().Be(
            new NavidromeState(false, null, null, null));
        (await service.GetAutopulseAsync(CancellationToken.None)).Should().Be(
            new AutopulseState(false, null, null, null, null, []));
        (await service.GetJellyfinContextAsync(CancellationToken.None)).Should().BeNull();
        (await service.GetNavidromeContextAsync(CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Jellyfin_is_saved_as_one_json_object_under_media_servers_and_read_back_masked()
    {
        var library = await _harness.SeedLibraryAsync("Music", "/data/music");

        var saved = await _harness.CreateService().SaveJellyfinAsync(
            new JellyfinInput("http://Jellyfin.Local:8096/", Key, [new LibraryPathMapping(library, "/media/music")]),
            CancellationToken.None);

        saved.Should().BeEquivalentTo(new JellyfinState(
            true,
            "http://jellyfin.local:8096",
            Mask,
            [new LibraryPathMapping(library, "/media/music")]));

        var raw = await _harness.ReadRawSettingsAsync();
        raw.Should().Contain("\"jellyfin\"").And.Contain(Key, "the key is stored, only the API hides it");

        var read = await _harness.CreateService().GetJellyfinAsync(CancellationToken.None);
        read.Should().BeEquivalentTo(saved);
        read.ApiKey.Should().Be(Mask);

        var context = await _harness.CreateService().GetJellyfinContextAsync(CancellationToken.None);
        context!.ApiKey.Should().Be(Key);
        context.Server.Should().Be(new Uri("http://jellyfin.local:8096"));
        context.Paths.Should().Equal(new Dictionary<long, string> { [library] = "/media/music" });
    }

    [Fact]
    public async Task Navidrome_is_saved_beside_Jellyfin_and_each_is_removed_on_its_own()
    {
        var service = _harness.CreateService();

        await service.SaveJellyfinAsync(new JellyfinInput("http://jf:8096", Key, null), CancellationToken.None);
        var saved = await service.SaveNavidromeAsync(
            new NavidromeInput("https://nd.example/music/", " wondarr ", Password),
            CancellationToken.None);

        saved.Should().Be(new NavidromeState(true, "https://nd.example/music", "wondarr", Mask));

        (await _harness.ReadSettingsAsync())!.Jellyfin.Should().NotBeNull();

        await _harness.CreateService().RemoveJellyfinAsync(CancellationToken.None);
        (await _harness.ReadSettingsAsync())!.Navidrome!.Password.Should().Be(Password);
        (await _harness.CreateService().GetJellyfinAsync(CancellationToken.None)).Configured.Should().BeFalse();

        await _harness.CreateService().RemoveNavidromeAsync(CancellationToken.None);
        (await _harness.ReadRawSettingsAsync()).Should().BeNull("the row goes when nothing is left in it");
    }

    [Fact]
    public async Task Removing_what_is_not_there_is_fine()
    {
        var service = _harness.CreateService();

        await service.RemoveJellyfinAsync(CancellationToken.None);
        await service.RemoveNavidromeAsync(CancellationToken.None);
    }

    [Fact]
    public async Task The_masked_key_keeps_the_stored_one_for_the_same_address()
    {
        var service = _harness.CreateService();
        await service.SaveJellyfinAsync(new JellyfinInput("http://jf:8096", Key, null), CancellationToken.None);

        // Another spelling of the same target, and a path: still the same server.
        var kept = await _harness.CreateService().SaveJellyfinAsync(
            new JellyfinInput("HTTP://JF:8096/jellyfin/", Mask, null),
            CancellationToken.None);

        kept.ApiKey.Should().Be(Mask);
        (await _harness.ReadSettingsAsync())!.Jellyfin!.ApiKey.Should().Be(Key);
        (await _harness.ReadSettingsAsync())!.Jellyfin!.Url.Should().Be("http://jf:8096/jellyfin");
    }

    [Fact]
    public async Task The_masked_key_for_another_address_must_be_entered_again()
    {
        await _harness.CreateService().SaveJellyfinAsync(new JellyfinInput("http://jf:8096", Key, null), CancellationToken.None);

        var act = () => _harness.CreateService().SaveJellyfinAsync(
            new JellyfinInput("http://elsewhere:8096", Mask, null),
            CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<SecretReentryException>()).Which;
        thrown.Field.Should().Be("apiKey");
        thrown.Message.Should().NotContain(Key);
        (await _harness.ReadSettingsAsync())!.Jellyfin!.Url.Should().Be("http://jf:8096", "nothing was saved");

        // A different port is a different target too.
        var port = () => _harness.CreateService().SaveJellyfinAsync(
            new JellyfinInput("http://jf:9999", Mask, null),
            CancellationToken.None);

        await port.Should().ThrowAsync<SecretReentryException>();

        // And a new key for the new address is fine.
        await _harness.CreateService().SaveJellyfinAsync(
            new JellyfinInput("http://elsewhere:8096", "another-key-0123456789", null),
            CancellationToken.None);
    }

    [Fact]
    public async Task The_masked_password_follows_the_same_rule()
    {
        await _harness.CreateService().SaveNavidromeAsync(
            new NavidromeInput("http://nd:4533", "wondarr", Password),
            CancellationToken.None);

        await _harness.CreateService().SaveNavidromeAsync(
            new NavidromeInput("http://nd:4533/", "renamed", Mask),
            CancellationToken.None);
        (await _harness.ReadSettingsAsync())!.Navidrome!.Password.Should().Be(Password);

        var act = () => _harness.CreateService().SaveNavidromeAsync(
            new NavidromeInput("https://nd:4533", "wondarr", Mask),
            CancellationToken.None);

        (await act.Should().ThrowAsync<SecretReentryException>()).Which.Field.Should().Be("password");
    }

    [Fact]
    public async Task A_test_with_the_mask_follows_the_same_rule_and_never_asks_the_server()
    {
        await _harness.CreateService().SaveJellyfinAsync(new JellyfinInput("http://jf:8096", Key, null), CancellationToken.None);
        await _harness.CreateService().SaveNavidromeAsync(
            new NavidromeInput("http://nd:4533", "wondarr", Password),
            CancellationToken.None);

        await ((Func<Task>)(() => _harness.CreateService().TestJellyfinAsync(
                new JellyfinInput("http://other:8096", Mask, null),
                CancellationToken.None)))
            .Should().ThrowAsync<SecretReentryException>();

        await ((Func<Task>)(() => _harness.CreateService().TestNavidromeAsync(
                new NavidromeInput("http://other:4533", "wondarr", Mask),
                CancellationToken.None)))
            .Should().ThrowAsync<SecretReentryException>();

        _harness.Jellyfin.ReceivedCalls().Should().BeEmpty();
        _harness.Navidrome.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task The_mask_with_nothing_stored_is_not_a_key()
    {
        var jellyfin = () => _harness.CreateService().SaveJellyfinAsync(
            new JellyfinInput("http://jf:8096", Mask, null),
            CancellationToken.None);
        var navidrome = () => _harness.CreateService().SaveNavidromeAsync(
            new NavidromeInput("http://nd:4533", "wondarr", Mask),
            CancellationToken.None);

        (await jellyfin.Should().ThrowAsync<NotificationValidationException>()).Which.Field.Should().Be("apiKey");
        (await navidrome.Should().ThrowAsync<NotificationValidationException>()).Which.Field.Should().Be("password");
        (await _harness.ReadRawSettingsAsync()).Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("jellyfin.local")]
    [InlineData("ftp://jellyfin.local")]
    [InlineData("/relative/path")]
    [InlineData("http://user:pass@jellyfin.local:8096")]
    [InlineData("http://jellyfin.local:8096?api_key=abc")]
    [InlineData("http://jellyfin.local:8096/#frag")]
    [InlineData("http://jellyfin.local:8096/jf?x=1")]
    public async Task An_address_that_is_not_absolute_http_without_user_info_query_or_fragment_is_refused(string? url)
    {
        var jellyfin = () => _harness.CreateService().SaveJellyfinAsync(new JellyfinInput(url, Key, null), CancellationToken.None);
        var navidrome = () => _harness.CreateService().SaveNavidromeAsync(new NavidromeInput(url, "wondarr", Password), CancellationToken.None);

        (await jellyfin.Should().ThrowAsync<NotificationValidationException>()).Which.Field.Should().Be("url");
        (await navidrome.Should().ThrowAsync<NotificationValidationException>()).Which.Field.Should().Be("url");
    }

    [Fact]
    public async Task A_required_field_that_is_missing_is_refused_on_its_own_field()
    {
        var noKey = () => _harness.CreateService().SaveJellyfinAsync(new JellyfinInput("http://jf", "", null), CancellationToken.None);
        var quote = () => _harness.CreateService().SaveJellyfinAsync(new JellyfinInput("http://jf", "ab\"cd", null), CancellationToken.None);
        var noUser = () => _harness.CreateService().SaveNavidromeAsync(new NavidromeInput("http://nd", " ", Password), CancellationToken.None);
        var noPassword = () => _harness.CreateService().SaveNavidromeAsync(new NavidromeInput("http://nd", "u", null), CancellationToken.None);

        (await noKey.Should().ThrowAsync<NotificationValidationException>()).Which.Field.Should().Be("apiKey");
        (await quote.Should().ThrowAsync<NotificationValidationException>()).Which.Field.Should().Be("apiKey");
        (await noUser.Should().ThrowAsync<NotificationValidationException>()).Which.Field.Should().Be("username");
        (await noPassword.Should().ThrowAsync<NotificationValidationException>()).Which.Field.Should().Be("password");
    }

    [Fact]
    public async Task Saving_does_not_need_the_server_to_be_up()
    {
        await _harness.CreateService().SaveJellyfinAsync(new JellyfinInput("http://down:8096", Key, null), CancellationToken.None);
        await _harness.CreateService().SaveNavidromeAsync(new NavidromeInput("http://down:4533", "u", Password), CancellationToken.None);

        _harness.Jellyfin.ReceivedCalls().Should().BeEmpty();
        _harness.Navidrome.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Secrets_are_registered_with_the_redactor_on_save_and_on_load()
    {
        await _harness.CreateService().SaveJellyfinAsync(new JellyfinInput("http://jf", Key, null), CancellationToken.None);
        await _harness.CreateService().SaveNavidromeAsync(new NavidromeInput("http://nd", "u", Password), CancellationToken.None);

        _harness.Secrets.Redact($"key {Key} and {Password}").Should().NotContain(Key).And.NotContain(Password);

        // A fresh registry stands for a restart: reading the settings registers them again.
        var restarted = new Wondarr.Core.Logging.SecretRegistry();
        var service = new MediaServerConnectionService(
            new Wondarr.Core.Persistence.SettingsRepository(_harness.Database.CreateContext(_harness.Time)),
            _harness.Database.CreateContext(_harness.Time),
            _harness.Jellyfin,
            _harness.Navidrome,
            _harness.Autopulse,
            restarted,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<MediaServerConnectionService>.Instance);

        await service.GetJellyfinAsync(CancellationToken.None);

        restarted.Redact($"key {Key} and {Password}").Should().NotContain(Key).And.NotContain(Password);
    }

    [Fact]
    public async Task A_removed_library_leaves_no_broken_state_and_unknown_ids_are_ignored()
    {
        var kept = await _harness.SeedLibraryAsync("Music", "/data/music");
        var gone = await _harness.SeedLibraryAsync("Audiobooks", "/data/books");

        await _harness.CreateService().SaveJellyfinAsync(
            new JellyfinInput(
                "http://jf:8096",
                Key,
                [
                    new LibraryPathMapping(kept, "/media/music"),
                    new LibraryPathMapping(gone, "/media/books"),
                    new LibraryPathMapping(987654, "/media/never-existed"),
                    new LibraryPathMapping(kept, " /media/music2 "),
                ]),
            CancellationToken.None);

        (await _harness.ReadSettingsAsync())!.Jellyfin!.Paths.Should().Equal(
            new LibraryPathMapping(kept, "/media/music2"),
            new LibraryPathMapping(gone, "/media/books"));

        await _harness.RemoveLibraryAsync(gone);

        var state = await _harness.CreateService().GetJellyfinAsync(CancellationToken.None);
        state.Paths.Should().Equal(new LibraryPathMapping(kept, "/media/music2"));

        // The stored mapping for the missing library is still handed to the scan task, which ignores ids it cannot find.
        var context = await _harness.CreateService().GetJellyfinContextAsync(CancellationToken.None);
        context!.Paths.Keys.Should().Contain(kept);

        // Saving again with the mask drops the stale id and keeps working.
        await _harness.CreateService().SaveJellyfinAsync(
            new JellyfinInput("http://jf:8096", Mask, [new LibraryPathMapping(kept, "/media/music2")]),
            CancellationToken.None);
        (await _harness.ReadSettingsAsync())!.Jellyfin!.Paths.Should().ContainSingle();
    }

    [Fact]
    public async Task Concurrent_saves_of_the_two_servers_keep_both()
    {
        for (var round = 0; round < 15; round++)
        {
            await _harness.CreateService().RemoveJellyfinAsync(CancellationToken.None);
            await _harness.CreateService().RemoveNavidromeAsync(CancellationToken.None);

            var jellyfin = _harness.CreateService();
            var navidrome = _harness.CreateService();

            await Task.WhenAll(
                Task.Run(() => jellyfin.SaveJellyfinAsync(new JellyfinInput("http://jf:8096", Key, null), CancellationToken.None)),
                Task.Run(() => navidrome.SaveNavidromeAsync(new NavidromeInput("http://nd:4533", "u", Password), CancellationToken.None)));

            var stored = await _harness.ReadSettingsAsync();
            stored!.Jellyfin.Should().NotBeNull($"round {round}");
            stored.Navidrome.Should().NotBeNull($"round {round}");
        }
    }

    [Fact]
    public async Task A_library_with_a_blank_root_is_skipped_by_the_Jellyfin_test()
    {
        var blank = await _harness.SeedLibraryAsync("Blank", "");
        var real = await _harness.SeedLibraryAsync("Music", "/data/music");

        _harness.Jellyfin.GetServerInfoAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new JellyfinServerInfo("Home", "10.10.7"));
        _harness.Jellyfin.GetVirtualFoldersAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<JellyfinVirtualFolder>>([]);

        var result = await _harness.CreateService().TestJellyfinAsync(new JellyfinInput("http://jf", Key, null), CancellationToken.None);

        result.Ok.Should().BeTrue();
        result.UnmatchedLibraries.Select(library => library.LibraryId).Should().Contain(real).And.NotContain(blank);
    }

    [Fact]
    public async Task A_blank_library_path_means_the_same_path_and_is_not_stored()
    {
        var library = await _harness.SeedLibraryAsync("Music", "/data/music");

        var saved = await _harness.CreateService().SaveJellyfinAsync(
            new JellyfinInput("http://jf", Key, [new LibraryPathMapping(library, "  ")]),
            CancellationToken.None);

        saved.Paths.Should().BeEmpty();
    }

    [Fact]
    public async Task Testing_Jellyfin_reports_the_server_and_the_libraries_no_Jellyfin_folder_contains()
    {
        var inside = await _harness.SeedLibraryAsync("Music", "/data/music");
        var mapped = await _harness.SeedLibraryAsync("Lossless", "/data/lossless");
        var outside = await _harness.SeedLibraryAsync("Books", "/data/books");
        var sibling = await _harness.SeedLibraryAsync("Music2", "/media/music2");

        _harness.Jellyfin.GetServerInfoAsync(Arg.Any<Uri>(), Key, Arg.Any<CancellationToken>())
            .Returns(new JellyfinServerInfo("Home", "10.10.7"));
        _harness.Jellyfin.GetVirtualFoldersAsync(Arg.Any<Uri>(), Key, Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<JellyfinVirtualFolder>>([
                new JellyfinVirtualFolder("Music", "music", ["/data/music", "/media/music"], "1"),
            ]);

        var result = await _harness.CreateService().TestJellyfinAsync(
            new JellyfinInput(
                "http://jf:8096",
                Key,
                [new LibraryPathMapping(mapped, "/media/music/lossless")]),
            CancellationToken.None);

        result.Ok.Should().BeTrue();
        result.ServerName.Should().Be("Home");
        result.Version.Should().Be("10.10.7");
        result.Error.Should().BeNull();
        result.UnmatchedLibraries.Select(library => library.LibraryId).Should().BeEquivalentTo(
            [outside, sibling],
            "/data/music is inside /data/music, /media/music/lossless inside /media/music, /media/music2 is not inside /media/music");
        result.UnmatchedLibraries.Single(library => library.LibraryId == sibling).Path.Should().Be("/media/music2");
        result.UnmatchedLibraries.Should().NotContain(library => library.LibraryId == inside);
    }

    [Fact]
    public async Task Testing_Jellyfin_uses_the_stored_key_for_the_mask_and_registers_a_new_one()
    {
        await _harness.CreateService().SaveJellyfinAsync(new JellyfinInput("http://jf:8096", Key, null), CancellationToken.None);
        _harness.Jellyfin.GetServerInfoAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new JellyfinServerInfo("Home", "10.10.7"));
        _harness.Jellyfin.GetVirtualFoldersAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<JellyfinVirtualFolder>>([]);

        await _harness.CreateService().TestJellyfinAsync(new JellyfinInput("http://jf:8096", Mask, null), CancellationToken.None);
        await _harness.Jellyfin.Received(1).GetServerInfoAsync(Arg.Any<Uri>(), Key, Arg.Any<CancellationToken>());

        const string typed = "typed-key-abcdef123456";
        await _harness.CreateService().TestJellyfinAsync(new JellyfinInput("http://other:8096", typed, null), CancellationToken.None);
        await _harness.Jellyfin.Received(1).GetServerInfoAsync(Arg.Any<Uri>(), typed, Arg.Any<CancellationToken>());
        _harness.Secrets.Redact(typed).Should().NotContain(typed);

        (await _harness.ReadSettingsAsync())!.Jellyfin!.Url.Should().Be("http://jf:8096", "a test saves nothing");
    }

    [Fact]
    public async Task Testing_Jellyfin_reports_every_failure_as_a_result()
    {
        _harness.Jellyfin.GetServerInfoAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<JellyfinServerInfo>>(_ => throw new MediaServerUnauthorizedException($"refused {Key}"));

        var rejected = await _harness.CreateService().TestJellyfinAsync(new JellyfinInput("http://jf", Key, null), CancellationToken.None);

        rejected.Ok.Should().BeFalse();
        rejected.Error.Should().Be("Jellyfin rejected the API key").And.NotContain(Key);
        rejected.UnmatchedLibraries.Should().BeEmpty();

        _harness.Jellyfin.GetServerInfoAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<JellyfinServerInfo>>(_ => throw new MediaServerException("The Jellyfin server could not be reached: refused"));

        var down = await _harness.CreateService().TestJellyfinAsync(new JellyfinInput("http://jf", Key, null), CancellationToken.None);

        down.Ok.Should().BeFalse();
        down.Error.Should().Contain("could not be reached");
    }

    [Fact]
    public async Task Testing_Jellyfin_with_a_key_that_is_not_an_admins_says_so()
    {
        _harness.Jellyfin.GetServerInfoAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new JellyfinServerInfo("Home", "10.10.7"));
        _harness.Jellyfin.GetVirtualFoldersAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<JellyfinVirtualFolder>>>(_ => throw new MediaServerUnauthorizedException("403"));

        var result = await _harness.CreateService().TestJellyfinAsync(new JellyfinInput("http://jf", Key, null), CancellationToken.None);

        result.Ok.Should().BeFalse();
        result.ServerName.Should().Be("Home");
        result.Error.Should().Contain("administrator");
    }

    [Fact]
    public async Task Testing_Navidrome_needs_an_admin_user()
    {
        _harness.Navidrome.PingAsync(Arg.Any<NavidromeCredentials>(), Arg.Any<CancellationToken>())
            .Returns(new NavidromeServerInfo("navidrome", "0.54.5"));
        _harness.Navidrome.GetUserAsync(Arg.Any<NavidromeCredentials>(), Arg.Any<CancellationToken>())
            .Returns(new NavidromeUserInfo("wondarr", AdminRole: true), new NavidromeUserInfo("wondarr", AdminRole: false));

        var admin = await _harness.CreateService().TestNavidromeAsync(
            new NavidromeInput("http://nd:4533", "wondarr", Password),
            CancellationToken.None);

        admin.Should().Be(new MediaServerTestResult(true, "navidrome", "0.54.5", null, []));

        var plain = await _harness.CreateService().TestNavidromeAsync(
            new NavidromeInput("http://nd:4533", "wondarr", Password),
            CancellationToken.None);

        plain.Ok.Should().BeFalse();
        plain.Error.Should().Be("The user must be an admin");
        plain.UnmatchedLibraries.Should().BeEmpty();

        await _harness.Navidrome.Received().PingAsync(
            Arg.Is<NavidromeCredentials>(credentials => credentials.Password == Password && credentials.Username == "wondarr"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Testing_Navidrome_reports_a_refusal_and_a_failure_as_results()
    {
        _harness.Navidrome.PingAsync(Arg.Any<NavidromeCredentials>(), Arg.Any<CancellationToken>())
            .Returns<Task<NavidromeServerInfo>>(_ => throw new MediaServerUnauthorizedException("The Navidrome server refused the user name or password for ping (error 40)."));

        var refused = await _harness.CreateService().TestNavidromeAsync(
            new NavidromeInput("http://nd", "wondarr", Password),
            CancellationToken.None);

        refused.Ok.Should().BeFalse();
        refused.Error.Should().Contain("user name or password").And.NotContain(Password);

        _harness.Navidrome.PingAsync(Arg.Any<NavidromeCredentials>(), Arg.Any<CancellationToken>())
            .Returns<Task<NavidromeServerInfo>>(_ => throw new MediaServerException("The Navidrome server did not answer within 15 seconds."));

        var slow = await _harness.CreateService().TestNavidromeAsync(
            new NavidromeInput("http://nd", "wondarr", Password),
            CancellationToken.None);

        slow.Ok.Should().BeFalse();
        slow.Error.Should().Contain("did not answer");
    }
}
