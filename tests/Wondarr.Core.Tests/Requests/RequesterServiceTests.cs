using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Wondarr.Core.Configuration;
using Wondarr.Core.Domain;
using Wondarr.Core.HealthCheck;
using Wondarr.Core.Logging;
using Wondarr.Core.Persistence;
using Wondarr.Core.Plex;
using Wondarr.Core.Requests;
using Wondarr.Core.Tests.Persistence;
using Xunit;
using static Wondarr.Core.Tests.Requests.RequestTestData;

namespace Wondarr.Core.Tests.Requests;

/// <summary>Who gets in, what a session is worth, and what the settings refuse.</summary>
public sealed class RequesterServiceTests : IDisposable
{
    private const string PlexToken = "requester-plex-token";
    private const string ServerAccess = "requester-server-token";
    private const string Machine = "machine-1";

    private static readonly CancellationToken Token = CancellationToken.None;

    private readonly SqliteTestDatabase _database = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
    private readonly IPlexTvClient _tv = Substitute.For<IPlexTvClient>();
    private readonly IPlexConnectionService _plex = Substitute.For<IPlexConnectionService>();
    private readonly IPlexServerClient _server = Substitute.For<IPlexServerClient>();
    private readonly SecretRegistry _secrets = new();

    public RequesterServiceTests()
    {
        Connection(Machine);
        _tv.CheckPinAsync(1, "client", Token).Returns(new PlexPinStatus(false, PlexToken));
        _tv.GetAccountAsync(PlexToken, "client", Token).Returns(new PlexAccount(1001, "User 1"));
        Servers("another", Machine);
    }

    public void Dispose() => _database.Dispose();

    [Fact]
    public async Task A_first_sign_in_lets_a_person_in_with_the_defaults_and_keeps_no_token()
    {
        await using var context = await OpenAsync();
        await new SettingsRepository(context).SetAsync(
            RequestSettingsService.SettingKey,
            new RequestSettings { Enabled = true, NewRequesterWeeklySongLimit = 7 },
            Token);

        var result = await Service(context).CompleteSignInAsync(1, Token);

        result.Status.Should().Be(RequesterSignInStatus.SignedIn);
        var saved = await context.Requesters.AsNoTracking().SingleAsync();
        (saved.ExternalId, saved.Name, saved.Approval, saved.WeeklySongLimit, saved.Enabled)
            .Should().Be(("1001", "User 1", RequestApproval.Ask, 7, true));
        await _server.Received(1).GetSectionsAsync(new Uri("http://plex.test:32400"), ServerAccess, Token);
        (await _database.ReadStringsAsync("select group_concat(value) from setting")).Should().NotContain(value => value.Contains(PlexToken));
        await _plex.DidNotReceiveWithAnyArgs().CompleteSignInAsync(default, default);
    }

    [Fact]
    public async Task Signing_in_again_updates_the_name_and_keeps_the_owners_settings()
    {
        await using var context = await OpenAsync();
        await AddRequesterAsync(context, limit: 3, approval: RequestApproval.Auto);
        _tv.GetAccountAsync(PlexToken, "client", Token).Returns(new PlexAccount(1001, "Renamed"));

        await Service(context).CompleteSignInAsync(1, Token);

        var saved = await context.Requesters.AsNoTracking().SingleAsync();
        (saved.Name, saved.WeeklySongLimit, saved.Approval).Should().Be(("Renamed", 3, RequestApproval.Auto));
    }

    [Fact]
    public async Task An_account_without_the_selected_server_is_refused_and_not_stored()
    {
        await using var context = await OpenAsync();
        Servers("another");

        (await Service(context).CompleteSignInAsync(1, Token)).Status.Should().Be(RequesterSignInStatus.Refused);

        (await context.Requesters.CountAsync()).Should().Be(0);
        await _server.DidNotReceiveWithAnyArgs().GetSectionsAsync(default!, default!, default);
        await _tv.DidNotReceiveWithAnyArgs().GetAccountAsync(default!, default!, default);
    }

    [Fact]
    public async Task An_account_the_server_itself_turns_away_is_refused_whatever_plex_tv_lists()
    {
        await using var context = await OpenAsync();
        _server.GetSectionsAsync(default!, default!, default).ReturnsForAnyArgs(
            Task.FromException<IReadOnlyList<PlexSection>>(new PlexUnauthorizedException("refused")));

        (await Service(context).CompleteSignInAsync(1, Token)).Status.Should().Be(RequesterSignInStatus.Refused);

        (await context.Requesters.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_listed_server_without_a_token_for_the_account_is_not_enough()
    {
        await using var context = await OpenAsync();
        _tv.GetServersAsync(PlexToken, "client", Token).Returns([new PlexServer("Server", Machine, false, null, null, [])]);

        (await Service(context).CompleteSignInAsync(1, Token)).Status.Should().Be(RequesterSignInStatus.Refused);
        await _server.DidNotReceiveWithAnyArgs().GetSectionsAsync(default!, default!, default);
    }

    [Fact]
    public async Task The_tokens_are_kept_out_of_the_log_while_they_are_used_and_forgotten_afterwards()
    {
        await using var context = await OpenAsync();
        var during = string.Empty;
        _server.GetSectionsAsync(default!, default!, default).ReturnsForAnyArgs(_ =>
        {
            during = _secrets.Redact($"{PlexToken} {ServerAccess}");

            return Task.FromResult<IReadOnlyList<PlexSection>>([]);
        });

        await Service(context).CompleteSignInAsync(1, Token);

        during.Should().Be("(removed) (removed)");
        _secrets.Redact($"a {PlexToken} b {ServerAccess}").Should().Be($"a {PlexToken} b {ServerAccess}");
    }

    [Fact]
    public async Task With_no_server_selected_nobody_gets_in()
    {
        await using var context = await OpenAsync();
        Connection(null);

        (await Service(context).CompleteSignInAsync(1, Token)).Status.Should().Be(RequesterSignInStatus.Refused);
    }

    [Fact]
    public async Task Somebody_whose_access_is_off_is_refused()
    {
        await using var context = await OpenAsync();
        await AddRequesterAsync(context, enabled: false);

        var result = await Service(context).CompleteSignInAsync(1, Token);

        (result.Status, result.Requester).Should().Be((RequesterSignInStatus.Refused, null));
    }

    [Theory]
    [InlineData(false, RequesterSignInStatus.Pending)]
    [InlineData(true, RequesterSignInStatus.Expired)]
    public async Task A_code_that_is_not_approved_lets_nobody_in(bool expired, RequesterSignInStatus expected)
    {
        await using var context = await OpenAsync();
        _tv.CheckPinAsync(1, "client", Token).Returns(new PlexPinStatus(expired, null));

        (await Service(context).CompleteSignInAsync(1, Token)).Status.Should().Be(expected);
    }

    [Fact]
    public async Task A_session_needs_the_right_stamp_and_ends_for_good_when_access_is_turned_off()
    {
        await using var context = await OpenAsync();
        var requester = await AddRequesterAsync(context);
        var stamp = requester.SessionStamp;
        var service = Service(context);

        (await service.FindSessionAsync(requester.Id, stamp, Token)).Should().NotBeNull();
        (await service.FindSessionAsync(requester.Id, "other", Token)).Should().BeNull();
        (await service.FindSessionAsync(requester.Id, null, Token)).Should().BeNull();
        (await service.FindSessionAsync(requester.Id + 1, stamp, Token)).Should().BeNull();

        await service.UpdateAsync(requester.Id, RequestApproval.Ask, 20, enabled: false, Token);
        (await service.FindSessionAsync(requester.Id, stamp, Token)).Should().BeNull();

        await service.UpdateAsync(requester.Id, RequestApproval.Ask, 20, enabled: true, Token);
        (await service.FindSessionAsync(requester.Id, stamp, Token)).Should().BeNull("the old session must not come back");
    }

    [Fact]
    public async Task A_change_leaves_what_it_does_not_name_alone()
    {
        await using var context = await OpenAsync();
        var requester = await AddRequesterAsync(context, limit: 5);
        var service = Service(context);

        await service.UpdateAsync(requester.Id, RequestApproval.Auto, null, null, Token);
        await service.UpdateAsync(requester.Id, null, 9, null, Token);

        var saved = await context.Requesters.AsNoTracking().SingleAsync();
        (saved.Approval, saved.WeeklySongLimit, saved.Enabled).Should().Be((RequestApproval.Auto, 9, true));
    }

    [Fact]
    public async Task The_list_counts_each_persons_week()
    {
        await using var context = await OpenAsync();
        var requester = await AddRequesterAsync(context);
        await AddRequesterAsync(context, "1002");
        context.MusicRequests.AddRange(Made(requester, 4), Made(requester, 5, MusicRequestState.Declined));
        await context.SaveChangesAsync();

        var list = await Service(context).ListAsync(Token);

        list.Select(view => (view.Requester.Name, view.SongsThisWeek)).Should().Equal(("User 1001", 4), ("User 1002", 0));
    }

    [Fact]
    public async Task An_approval_that_is_only_a_number_is_refused()
    {
        await using var context = await OpenAsync();
        var requester = await AddRequesterAsync(context);

        var update = () => Service(context).UpdateAsync(requester.Id, (RequestApproval)7, null, null, Token);

        (await update.Should().ThrowAsync<RequestSettingsException>()).Which.Field.Should().Be("approval");
        await RefusedAsync(context, new RequestSettings { NewRequesterApproval = (RequestApproval)7 }, "newRequesterApproval");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(501)]
    public async Task A_limit_out_of_range_is_refused(int limit)
    {
        await using var context = await OpenAsync();
        var requester = await AddRequesterAsync(context);

        var update = () => Service(context).UpdateAsync(requester.Id, RequestApproval.Ask, limit, true, Token);
        var settings = () => Settings(context).UpdateAsync(new RequestSettings { NewRequesterWeeklySongLimit = limit }, Token);

        (await update.Should().ThrowAsync<RequestSettingsException>()).Which.Field.Should().Be("weeklySongLimit");
        (await settings.Should().ThrowAsync<RequestSettingsException>()).Which.Field.Should().Be("newRequesterWeeklySongLimit");
    }

    [Fact]
    public async Task The_page_cannot_be_turned_on_without_a_plex_server_or_with_a_profile_or_library_that_is_gone()
    {
        await using var context = await OpenAsync();

        await RefusedAsync(context, new RequestSettings { QualityProfileId = 999 }, "qualityProfileId");
        await RefusedAsync(context, new RequestSettings { LibraryId = 999 }, "libraryId");

        await RefusedAsync(context, new RequestSettings { Enabled = true }, "enabled");
        (await Settings(context).GetAsync(Token)).Enabled.Should().BeFalse();

        await new SettingsRepository(context).SetAsync(
            PlexConnectionService.SettingKey, new PlexConnectionSettings { MachineIdentifier = Machine }, Token);
        (await Settings(context).UpdateAsync(new RequestSettings { Enabled = true }, Token)).Enabled.Should().BeTrue();
    }

    [Theory]
    [InlineData(true, AuthenticationMethod.Forms, AuthenticationRequired.DisabledForLocalAddresses, HealthCheckResult.Warning)]
    [InlineData(true, AuthenticationMethod.None, AuthenticationRequired.Enabled, HealthCheckResult.Warning)]
    [InlineData(true, AuthenticationMethod.Forms, AuthenticationRequired.Enabled, HealthCheckResult.Ok)]
    [InlineData(true, AuthenticationMethod.External, AuthenticationRequired.DisabledForLocalAddresses, HealthCheckResult.Ok)]
    [InlineData(false, AuthenticationMethod.None, AuthenticationRequired.DisabledForLocalAddresses, HealthCheckResult.Ok)]
    public async Task Health_warns_only_while_the_page_is_on_and_the_main_app_is_open(
        bool enabled, AuthenticationMethod auth, AuthenticationRequired required, HealthCheckResult expected)
    {
        var settings = Substitute.For<IRequestSettingsService>();
        settings.GetAsync(Token).Returns(new RequestSettings { Enabled = enabled });
        var server = Substitute.For<IOptionsMonitor<ServerOptions>>();
        server.CurrentValue.Returns(new ServerOptions { Auth = auth, AuthRequired = required });

        (await new RequestPageAccessHealthCheck(settings, server).CheckAsync(Token)).Type.Should().Be(expected);
    }

    [Fact]
    public async Task A_user_of_the_app_gets_one_requester_with_the_defaults_whose_name_follows_theirs()
    {
        await using var context = await OpenAsync();
        await new SettingsRepository(context).SetAsync(
            RequestSettingsService.SettingKey,
            new RequestSettings { NewRequesterWeeklySongLimit = 7, NewRequesterApproval = RequestApproval.Auto },
            Token);
        await AddRequesterAsync(context, "1");
        var service = Service(context);

        var first = await service.ForAccountAsync(1, "alex", Token);
        await service.UpdateAsync(first.Id, null, 3, null, Token);
        var again = await service.ForAccountAsync(1, "sam", Token);
        await service.ForAccountAsync(1, string.Empty, Token);

        again.Id.Should().Be(first.Id);
        var saved = await context.Requesters.AsNoTracking().SingleAsync(row => row.Provider == Requester.AccountProvider);
        (saved.ExternalId, saved.Name, saved.Approval, saved.WeeklySongLimit)
            .Should().Be(("1", "sam", RequestApproval.Auto, 3));
        (await context.Requesters.CountAsync()).Should().Be(2, "the Plex requester with the same number is somebody else");
    }

    [Fact]
    public async Task Two_tabs_making_a_users_first_requester_end_up_with_one()
    {
        await using var context = await OpenAsync();
        await using var other = _database.CreateContext(_time);
        var settings = Substitute.For<IRequestSettingsService>();

        // The other tab stores its row between this one's look and its insert.
        settings.GetAsync(Token).ReturnsForAnyArgs(async _ =>
        {
            await Service(other).ForAccountAsync(5, "alex", Token);

            return new RequestSettings();
        });

        var requester = await new RequesterService(context, _tv, _plex, _server, settings, _secrets, _time)
            .ForAccountAsync(5, "alex", Token);

        requester.Id.Should().Be((await context.Requesters.AsNoTracking().SingleAsync()).Id);
    }

    [Fact]
    public async Task Settings_saved_before_users_could_request_let_them()
    {
        await using var context = await OpenAsync();
        context.Settings.Add(new Setting { Key = RequestSettingsService.SettingKey, Value = """{"enabled":false}""" });
        await context.SaveChangesAsync();

        (await Settings(context).GetAsync(Token)).UsersMayRequest.Should().BeTrue();
    }

    private static async Task RefusedAsync(WondarrDbContext context, RequestSettings settings, string field)
    {
        var act = () => Settings(context).UpdateAsync(settings, Token);

        (await act.Should().ThrowAsync<RequestSettingsException>()).Which.Field.Should().Be(field);
    }

    private static MusicRequest Made(Requester requester, int songs, MusicRequestState state = MusicRequestState.Requested) =>
        new() { RequesterId = requester.Id, Source = "deezer", SourceId = "1", Title = "T", SongCount = songs, State = state };

    private void Connection(string? machine) =>
        _plex.GetStateAsync(Token).ReturnsForAnyArgs(new PlexConnectionState(true, "http://plex.test:32400", null, machine, "client"));

    private void Servers(params string[] machines) =>
        _tv.GetServersAsync(PlexToken, "client", Token).Returns(
            machines.Select(machine => new PlexServer("Server", machine, false, ServerAccess, null, [])).ToList());

    private RequesterService Service(WondarrDbContext context) =>
        new(context, _tv, _plex, _server, Settings(context), _secrets, _time);

    private static RequestSettingsService Settings(WondarrDbContext context) =>
        new(new SettingsRepository(context), context);

    private async Task<WondarrDbContext> OpenAsync()
    {
        await _database.MigrateAsync(_time);

        return _database.CreateContext(_time);
    }
}
