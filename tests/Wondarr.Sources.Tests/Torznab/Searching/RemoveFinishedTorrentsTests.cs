using System.Net;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Wondarr.Core.Domain;
using Wondarr.Core.DownloadClients;
using Wondarr.Core.Jobs;
using Wondarr.Core.Organizer;
using Wondarr.Core.Persistence;
using Wondarr.Core.Sources;
using Wondarr.Sources.Tests.Torznab.Clients;
using Wondarr.Sources.Torznab.Clients;
using Wondarr.Sources.Torznab.Searching;
using Xunit;

namespace Wondarr.Sources.Tests.Torznab.Searching;

/// <summary>
/// The <c>RemoveFinishedTorrents</c> task over the real qBittorrent client and a fake qBittorrent, with a
/// SQLite file for the queue and the rows of the torrents Wondarr added. It deletes data, so most of
/// these are about what it must keep.
/// </summary>
public sealed class RemoveFinishedTorrentsTests : IDisposable
{
    private const string Hash = QBittorrentHarness.InfoHash;
    private const string OtherHash = "89abcdef0123456789abcdef0123456789abcdef";
    private const string Song = "Discovery/03 - Digital Love.flac";
    private const string DeletePath = "/api/v2/torrents/delete";
    private const string InfoPath = "/api/v2/torrents/info";

    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTime Added = Now.UtcDateTime.AddDays(-3);

    private readonly string _root = Directory.CreateTempSubdirectory("wondarr-finished-").FullName;
    private readonly FakeTimeProvider _time = new(Now);
    private readonly QBittorrentHarness _qbittorrent = new();
    private readonly LevelLogger _log = new();
    private readonly ImportOptions _options = new() { RemoveFinishedTorrents = true };
    private readonly DownloadClient _client = QBittorrentHarness.Row();
    private readonly ServiceProvider _services;
    private long _songs;

    public RemoveFinishedTorrentsTests()
    {
        var clients = Substitute.For<IDownloadClientService>();
        clients.GetAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(call => call.Arg<long>() == _client.Id ? _client : null);

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_time);
        services.AddSingleton(clients);

        // Foreign keys off: the queue items here have no song or candidate.
        services.AddDbContext<WondarrDbContext>(builder => builder
            .UseSqlite($"Data Source={Path.Combine(_root, "wondarr.db")};Foreign Keys=False")
            .UseSnakeCaseNamingConvention());
        _services = services.BuildServiceProvider();

        using var scope = _services.CreateScope();
        new DatabaseMigrator(scope.ServiceProvider.GetRequiredService<WondarrDbContext>(), NullLogger<DatabaseMigrator>.Instance)
            .MigrateAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    public static TheoryData<string> GoalsReached => [.. Goals.Keys];

    /// <summary>The share limits a stopped torrent may have reached, as qBittorrent reports them.</summary>
    private static Dictionary<string, Action<QbittorrentFake, FakeTorrent>> Goals => new()
    {
        ["its own ratio"] = (_, torrent) => Set(torrent, ("ratio_limit", 2.0), ("ratio", 2.01)),
        ["its own seeding time"] = (_, torrent) => Set(torrent, ("seeding_time_limit", 60), ("seeding_time", 3600)),
        ["its own inactive seeding time"] = (_, torrent) =>
            Set(torrent, ("inactive_seeding_time_limit", 30), ("time_active", 7200 - 5), ("last_activity", Unix(Added) + 5400)),
        ["the global ratio"] = (_, torrent) => Set(torrent, ("ratio_limit", -2), ("max_ratio", 1.0), ("ratio", 1.0)),
        ["the global seeding time"] = (_, torrent) => Set(torrent, ("seeding_time_limit", -2), ("max_seeding_time", 10), ("seeding_time", 601)),
        ["the global ratio of the preferences"] = (fake, torrent) =>
        {
            Set(torrent, ("ratio_limit", -2), ("ratio", 1.5));
            fake.Preferences["max_ratio_enabled"] = true;
            fake.Preferences["max_ratio"] = 1.5;
        },
        ["the global seeding time of the preferences"] = (fake, torrent) =>
        {
            Set(torrent, ("seeding_time_limit", -2), ("seeding_time", 601));
            fake.Preferences["max_seeding_time_enabled"] = true;
            fake.Preferences["max_seeding_time"] = 10;
        },
        ["the global inactive seeding time of the preferences"] = (fake, torrent) =>
        {
            Set(torrent, ("inactive_seeding_time_limit", -2), ("time_active", 7200), ("last_activity", Unix(Added) + 5400));
            fake.Preferences["max_inactive_seeding_time_enabled"] = true;
            fake.Preferences["max_inactive_seeding_time"] = 30;
        },
        ["one of two, when any is enough"] = (fake, torrent) =>
        {
            Set(torrent, ("share_limits_mode", "Default"), ("ratio_limit", 2.0), ("ratio", 2.0), ("seeding_time_limit", 600), ("seeding_time", 60));
            fake.Preferences["share_limits_mode"] = "MatchAny";
        },
        ["both, when all are needed"] = (_, torrent) =>
            Set(torrent, ("share_limits_mode", "MatchAll"), ("ratio_limit", 2.0), ("ratio", 2.0), ("seeding_time_limit", 1), ("seeding_time", 60)),
    };

    public static TheoryData<string> GoalsNotReached => [.. ShortOfGoal.Keys];

    /// <summary>Finished torrents that are stopped, but not because of a goal.</summary>
    private static Dictionary<string, Action<QbittorrentFake, FakeTorrent>> ShortOfGoal => new()
    {
        ["below its own ratio and time"] = (_, torrent) =>
            Set(torrent, ("ratio_limit", 2.0), ("ratio", 1.9), ("seeding_time_limit", 60), ("seeding_time", 3599)),
        ["below the global ratio"] = (_, torrent) => Set(torrent, ("ratio_limit", -2), ("max_ratio", 2.0), ("ratio", 1.0)),
        ["below the global ratio of the preferences"] = (fake, torrent) =>
        {
            Set(torrent, ("ratio_limit", -2), ("ratio", 1.4));
            fake.Preferences["max_ratio_enabled"] = true;
            fake.Preferences["max_ratio"] = 1.5;
        },
        ["no goal on the torrent, though the preferences have one"] = (fake, torrent) =>
        {
            Set(torrent, ("ratio_limit", -1), ("ratio", 9.0), ("seeding_time_limit", -1), ("seeding_time", 999_999), ("inactive_seeding_time_limit", -1));
            fake.Preferences["max_ratio_enabled"] = true;
            fake.Preferences["max_ratio"] = 1.0;
        },
        ["no goal anywhere"] = (fake, torrent) =>
        {
            Set(torrent, ("ratio_limit", -2), ("ratio", 9.0), ("seeding_time_limit", -2), ("seeding_time", 999_999), ("inactive_seeding_time_limit", -2));
            fake.Preferences["max_ratio_enabled"] = false;
            fake.Preferences["max_ratio"] = -1;
        },
        ["the client reports no limits"] = (_, torrent) => Set(torrent, ("ratio", 9.0), ("seeding_time", 999_999)),

        // Stopped by hand after 10 idle minutes of a 30 minute goal, two days ago: idle since, but not seeding.
        ["idle only since it was stopped"] = (_, torrent) =>
            Set(torrent, ("inactive_seeding_time_limit", 30), ("time_active", 6000), ("last_activity", Unix(Added) + 5400)),
        ["one of two, when all are needed"] = (_, torrent) =>
            Set(torrent, ("share_limits_mode", "MatchAll"), ("ratio_limit", 2.0), ("ratio", 2.0), ("seeding_time_limit", 600), ("seeding_time", 60)),
        ["one of two, when a category needs all"] = (fake, torrent) =>
        {
            Set(torrent, ("share_limits_mode", "Default"), ("ratio_limit", 2.0), ("ratio", 2.0), ("seeding_time_limit", 600), ("seeding_time", 60));
            fake.Preferences["share_limits_mode"] = "MatchAny";
            fake.Categories["wondarr"] = string.Empty;
            fake.CategoryFields["wondarr"] = new() { ["share_limits_mode"] = "MatchAll" };
        },
    };

    [Fact]
    public async Task The_setting_is_off_by_default_and_off_it_removes_nothing_and_asks_the_client_nothing()
    {
        new ImportOptions().RemoveFinishedTorrents.Should().BeFalse();
        _options.RemoveFinishedTorrents = false;
        Finished();
        await RecordAsync();

        await RunAsync();

        _qbittorrent.Fake.Requests.Should().BeEmpty();
        _qbittorrent.Fake.Torrents.Should().ContainKey(Hash);
        (await RowsAsync()).Should().ContainSingle();
    }

    [Theory]
    [MemberData(nameof(GoalsReached))]
    public async Task A_finished_torrent_the_client_stopped_at_its_goal_is_removed_with_its_data(string goal)
    {
        var torrent = Finished(withGoal: false);
        Goals[goal](_qbittorrent.Fake, torrent);
        await RecordAsync();
        await SeedItemAsync(QueueItemState.Imported);

        await RunAsync();

        Deletions().Should().Equal((Hash, true));
        (await RowsAsync()).Should().BeEmpty();
        _log.Lines.Should().ContainSingle(line => line.Level == LogLevel.Information)
            .Which.Text.Should().Contain("Some Release").And.Contain(Hash).And.Contain("finished seeding");
    }

    [Theory]
    [InlineData("pausedUP", true)]
    [InlineData("stoppedUP", true)]
    [InlineData("uploading", false)]
    [InlineData("stalledUP", false)]
    [InlineData("queuedUP", false)]
    [InlineData("forcedUP", false)]
    [InlineData("checkingUP", false)]
    [InlineData("checkingResumeData", false)]
    [InlineData("moving", false)]
    [InlineData("somethingNew", false)]
    public async Task Only_a_stopped_torrent_is_removed_once_it_is_past_its_goal(string state, bool removed)
    {
        Finished().State = state;
        await RecordAsync();

        await RunAsync();

        Deletions().Should().HaveCount(removed ? 1 : 0);
        (await RowsAsync()).Should().HaveCount(removed ? 0 : 1);
    }

    [Theory]
    [MemberData(nameof(GoalsNotReached))]
    public async Task A_torrent_stopped_short_of_its_goal_or_without_one_is_kept(string why)
    {
        var torrent = Finished(withGoal: false);
        ShortOfGoal[why](_qbittorrent.Fake, torrent);
        await RecordAsync();
        await SeedItemAsync(QueueItemState.Imported);

        await RunAsync();

        await ShouldBeKeptAsync();
    }

    [Fact]
    public async Task A_torrent_wondarr_did_not_add_is_kept()
    {
        Finished();
        await SeedItemAsync(QueueItemState.Imported, added: false);

        await RunAsync();

        Deletions().Should().BeEmpty();
        _qbittorrent.Fake.Torrents.Should().ContainKey(Hash);
    }

    [Theory]
    [InlineData(true, 60)]
    [InlineData(false, 60)]

    // Older than Wondarr's add: the client did not list the user's torrent when Wondarr looked.
    [InlineData(false, -60)]
    public async Task A_torrent_the_user_added_again_or_before_is_kept_and_no_longer_wondarrs(bool clientTimeWasSeen, int minutes)
    {
        Set(Finished(), ("added_on", Unix(Added.AddMinutes(minutes))));
        await RecordAsync(clientAddedAt: clientTimeWasSeen ? Added : null);

        await RunAsync();
        await RunAsync();

        Deletions().Should().BeEmpty();
        _qbittorrent.Fake.Torrents.Should().ContainKey(Hash);
        (await RowsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_torrent_without_an_added_time_is_kept()
    {
        Finished().Fields.Remove("added_on");
        await RecordAsync();

        await RunAsync();

        await ShouldBeKeptAsync();
    }

    [Fact]
    public async Task The_clients_added_time_is_written_down_the_first_time_it_is_seen()
    {
        Finished().State = "stalledUP";
        await RecordAsync(clientAddedAt: null);

        await RunAsync();

        (await RowsAsync()).Should().ContainSingle().Which.ClientAddedAt.Should().Be(Added);
    }

    [Fact]
    public async Task A_torrent_that_is_gone_from_the_client_loses_its_row()
    {
        await RecordAsync();

        await RunAsync();

        Deletions().Should().BeEmpty();
        (await RowsAsync()).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(UnfinishedStates))]
    public async Task A_torrent_another_queue_item_uses_is_kept_whatever_unfinished_state_the_item_is_in(QueueItemState state)
    {
        Finished();
        await RecordAsync();
        await SeedItemAsync(QueueItemState.Imported);
        var item = await SeedItemAsync(state, hash: Hash.ToUpperInvariant());

        await RunAsync();

        await ShouldBeKeptAsync();

        await SetStateAsync(item, QueueItemState.Imported);
        await RunAsync();

        Deletions().Should().ContainSingle();
    }

    /// <summary>Every state but the three final ones, so that a new one is covered the day it is added.</summary>
    public static TheoryData<QueueItemState> UnfinishedStates =>
        [.. Enum.GetValues<QueueItemState>().Except([QueueItemState.Imported, QueueItemState.Failed, QueueItemState.Cancelled])];

    [Fact]
    public async Task Nothing_is_removed_while_a_grab_has_not_said_which_torrent_it_uses()
    {
        Finished();
        await RecordAsync();
        var item = await SeedItemAsync(QueueItemState.Queued, handle: null);

        await RunAsync();

        await ShouldBeKeptAsync();

        await SetStateAsync(item, QueueItemState.Failed);
        await RunAsync();

        Deletions().Should().ContainSingle();
    }

    [Fact]
    public async Task Another_items_torrent_does_not_hold_it()
    {
        Finished();
        await RecordAsync();
        await SeedItemAsync(QueueItemState.Downloading, hash: OtherHash);

        await RunAsync();

        Deletions().Should().ContainSingle();
    }

    [Theory]
    [InlineData(QueueItemState.Downloading)]
    [InlineData(QueueItemState.Imported)]
    public async Task A_given_up_torrent_another_client_row_uses_is_kept(QueueItemState state)
    {
        // Two rows can point at one qBittorrent: the first grab failed, the second reuses its torrent.
        Partial("downloading");
        await RecordAsync();
        await SeedItemAsync(QueueItemState.Failed);
        await SeedItemAsync(state, clientId: _client.Id + 1);

        await RunAsync();

        await ShouldBeKeptAsync();
    }

    [Fact]
    public async Task A_torrent_grabbed_in_the_last_ten_minutes_is_kept()
    {
        Finished();
        await RecordAsync(lastGrabbedAt: Now.UtcDateTime.AddMinutes(-10));

        await RunAsync();

        await ShouldBeKeptAsync();

        _time.Advance(TimeSpan.FromSeconds(1));
        await RunAsync();

        Deletions().Should().ContainSingle();
    }

    [Theory]
    [InlineData("checkingDL")]
    [InlineData("checkingUP")]
    [InlineData("checkingResumeData")]
    [InlineData("allocating")]
    [InlineData("moving")]
    [InlineData("somethingNew")]
    public async Task A_given_up_torrent_the_client_is_working_on_or_cannot_name_the_state_of_is_kept(string state)
    {
        Partial(state);
        await RecordAsync();
        await SeedItemAsync(QueueItemState.Failed);

        await RunAsync();

        await ShouldBeKeptAsync();
    }

    [Fact]
    public async Task An_unreachable_client_keeps_its_torrents_and_the_next_run_removes_them()
    {
        Finished();
        Finished(OtherHash);
        await RecordAsync();
        await RecordAsync(OtherHash);
        _qbittorrent.Fake.OnRequest = _ => throw new HttpRequestException("connection refused");

        await RunAsync();

        (await RowsAsync()).Should().HaveCount(2);
        _qbittorrent.Fake.Torrents.Should().HaveCount(2);
        _log.Lines.Should().ContainSingle(line => line.Level == LogLevel.Warning, "one line says it for all its torrents");

        _qbittorrent.Fake.OnRequest = null;
        await RunAsync();

        _qbittorrent.Fake.Torrents.Should().BeEmpty();
        (await RowsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(DeletePath)]
    [InlineData(InfoPath)]
    public async Task A_torrent_that_fails_is_logged_tried_again_and_never_stops_the_others(string failing)
    {
        Finished();
        Finished(OtherHash);
        await RecordAsync();
        await RecordAsync(OtherHash);
        _qbittorrent.Fake.OnRequest = request =>
        {
            if (request.Path == failing && (request.Query + request.BodyText).Contains(Hash, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("broken");
            }
        };

        await RunAsync();

        _qbittorrent.Fake.Torrents.Keys.Should().Equal(Hash);
        (await RowsAsync()).Should().ContainSingle().Which.InfoHash.Should().Be(Hash);
        _log.Lines.Should().ContainSingle(line => line.Level == LogLevel.Warning).Which.Text.Should().Contain(Hash);

        _qbittorrent.Fake.OnRequest = null;
        await RunAsync();

        _qbittorrent.Fake.Torrents.Should().BeEmpty();
    }

    [Theory]
    [InlineData("stoppedDL", QueueItemState.Failed, 1)]
    [InlineData("downloading", QueueItemState.Failed, 1)]
    [InlineData("stalledDL", QueueItemState.Cancelled, 1)]
    [InlineData("queuedDL", QueueItemState.Cancelled, 0)]

    // With every file switched off by the cancel, qBittorrent counts the torrent as finished.
    [InlineData("stoppedUP", QueueItemState.Cancelled, 0)]
    [InlineData("stalledUP", QueueItemState.Cancelled, 0)]
    public async Task A_given_up_torrent_with_partial_data_is_removed_without_a_goal(string state, QueueItemState ended, int priority)
    {
        Partial(state).Files[0].Priority = priority;
        await RecordAsync();
        await SeedItemAsync(ended);

        await RunAsync();

        Deletions().Should().Equal((Hash, true));
        (await RowsAsync()).Should().BeEmpty();
        _log.Lines.Should().Contain(line => line.Level == LogLevel.Information && line.Text.Contains("given up", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_given_up_torrent_whose_items_were_cleared_from_the_queue_is_removed()
    {
        Partial("stalledDL");
        await RecordAsync();

        await RunAsync();

        Deletions().Should().ContainSingle();
    }

    [Theory]
    [InlineData("metaDL", false)]
    [InlineData("stoppedDL", false)]

    // qBittorrent 4.x does not report the field; while it is fetching, the state says it.
    [InlineData("metaDL", null)]
    [InlineData("forcedMetaDL", null)]
    public async Task A_given_up_magnet_that_never_found_its_metadata_is_removed_without_deleting_files(string state, bool? hasMetadata)
    {
        Magnet(Hash, state, hasMetadata);

        // Another torrent does not hold it: there are no files to share.
        _qbittorrent.Fake.AddTorrent(OtherHash, "stalledUP").ContentPath = string.Empty;
        await RecordAsync();
        await SeedItemAsync(QueueItemState.Failed);

        await RunAsync();

        Deletions().Should().Equal((Hash, false));
        (await RowsAsync()).Should().BeEmpty();
        _qbittorrent.Fake.Torrents.Keys.Should().Equal(OtherHash);
    }

    [Theory]

    // 4.x, stopped: an empty file list is all there is to go by, and it is not certain.
    [InlineData("pausedDL", null)]

    // The client contradicts itself.
    [InlineData("metaDL", true)]
    public async Task A_given_up_magnet_whose_metadata_is_not_certain_to_be_missing_is_kept(string state, bool? hasMetadata)
    {
        Magnet(Hash, state, hasMetadata);
        await RecordAsync();
        await SeedItemAsync(QueueItemState.Failed);

        await RunAsync();

        await ShouldBeKeptAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_magnet_that_has_its_metadata_by_the_last_check_follows_the_normal_rules(bool shared)
    {
        var torrent = Magnet(Hash, "metaDL", hasMetadata: false);
        await RecordAsync();
        await SeedItemAsync(QueueItemState.Failed);

        if (shared)
        {
            _qbittorrent.Fake.AddTorrent(OtherHash, "stalledUP").ContentPath = "/downloads/Discovery";
        }

        var lookups = 0;
        _qbittorrent.Fake.OnRequest = request =>
        {
            if (request.Path == InfoPath && request.Query.Length > 0 && ++lookups == 2)
            {
                torrent.State = "downloading";
                torrent.HasMetadata = true;
                torrent.ContentPath = "/downloads/Discovery";
                torrent.Files.Add(new FakeTorrentFile(0, Song, 30) { Progress = 0.1 });
            }
        };

        await RunAsync();

        if (shared)
        {
            await ShouldBeKeptAsync();
            ShouldSayItMayShare();
        }
        else
        {
            Deletions().Should().Equal((Hash, true));
        }
    }

    [Theory]
    [InlineData("metaDL", false)]
    [InlineData("stoppedDL", false)]
    [InlineData("metaDL", null)]
    [InlineData("forcedMetaDL", null)]
    public async Task Somebody_elses_magnet_without_metadata_does_not_hold_a_finished_torrent(string state, bool? hasMetadata)
    {
        Finished();
        Magnet(OtherHash, state, hasMetadata);
        await RecordAsync();

        await RunAsync();

        Deletions().Should().Equal((Hash, true));
        _qbittorrent.Fake.Torrents.Keys.Should().Equal(OtherHash);
    }

    [Theory]
    [InlineData("pausedDL", null)]
    [InlineData("stoppedDL", true)]
    [InlineData("metaDL", true)]
    public async Task Another_torrent_without_a_content_path_holds_it_unless_its_metadata_is_certainly_missing(string state, bool? hasMetadata)
    {
        Finished();
        Magnet(OtherHash, state, hasMetadata);
        await RecordAsync();

        await RunAsync();

        await ShouldBeKeptAsync();
        ShouldSayItMayShare();
    }

    [Theory]
    [InlineData("/downloads/Discovery", "/downloads/Discovery")]
    [InlineData("/downloads/Discovery", "/downloads/Discovery/")]
    [InlineData("/downloads/Discovery", "/downloads/Discovery/03 - Digital Love.flac")]
    [InlineData("/downloads/Discovery/03 - Digital Love.flac", "/downloads/Discovery")]
    [InlineData("/downloads/Discovery", "/downloads")]
    [InlineData("D:\\downloads\\Discovery", "D:/downloads/Discovery/Disc 1")]
    [InlineData("D:\\downloads\\Discovery", "d:\\Downloads\\discovery")]
    [InlineData("/downloads/Discovery", "/downloads/x/../Discovery")]
    [InlineData("/downloads/Discovery", "")]
    [InlineData("/downloads/Discovery", null)]
    [InlineData("", "/downloads/Elsewhere")]
    public async Task A_torrent_that_may_share_its_files_is_kept_until_the_other_one_is_gone(string own, string? other)
    {
        var torrent = Finished();
        torrent.ContentPath = own;
        _qbittorrent.Fake.AddTorrent(OtherHash, "stalledUP").ContentPath = other!;
        await RecordAsync();
        await SeedItemAsync(QueueItemState.Imported);

        await RunAsync();

        await ShouldBeKeptAsync();
        _qbittorrent.Fake.Torrents.Should().ContainKey(OtherHash);
        ShouldSayItMayShare();

        _qbittorrent.Fake.Torrents.Remove(OtherHash);
        torrent.ContentPath = own.Length == 0 ? "/downloads/Discovery" : own;
        await RunAsync();

        Deletions().Should().Equal((Hash, true));
    }

    [Theory]
    [InlineData("/downloads/Discovery", "/downloads/Discovery 2")]
    [InlineData("/a/b", "/a/bc")]
    [InlineData("/a/bc", "/a/b")]
    [InlineData("/downloads/Discovery", "/downloads/Homework")]
    [InlineData("/downloads/Discovery", "/archive/Discovery")]
    public async Task A_torrent_beside_ours_or_in_another_folder_does_not_hold_it(string own, string other)
    {
        Finished().ContentPath = own;
        _qbittorrent.Fake.AddTorrent(OtherHash, "stalledUP").ContentPath = other;
        await RecordAsync();

        await RunAsync();

        Deletions().Should().Equal((Hash, true));
        _qbittorrent.Fake.Torrents.Keys.Should().Equal(OtherHash);
    }

    [Theory]
    [InlineData("stalledDL")]
    [InlineData("error")]
    public async Task A_given_up_torrent_that_shares_its_files_is_kept_until_the_other_one_is_gone(string state)
    {
        var torrent = Partial(state);
        _qbittorrent.Fake.AddTorrent(OtherHash, "stalledUP").ContentPath = torrent.ContentPath;
        await RecordAsync();
        await SeedItemAsync(QueueItemState.Failed);

        await RunAsync();

        await ShouldBeKeptAsync();
        ShouldSayItMayShare();

        _qbittorrent.Fake.Torrents.Remove(OtherHash);
        await RunAsync();

        Deletions().Should().Equal((Hash, true));
    }

    [Fact]
    public async Task The_paths_are_compared_as_the_client_reports_them_not_as_they_are_mapped()
    {
        // Both of the client's folders are mapped to one here, but they are two folders where the files are.
        _client.Settings = """
            {"host":"127.0.0.1","port":8080,"username":"admin","password":"fixture-password-1234",
             "remotePathMappings":[{"key":"/one","value":"/data"},{"key":"/two","value":"/data"}]}
            """;
        Finished().ContentPath = "/one/Discovery";
        _qbittorrent.Fake.AddTorrent(OtherHash, "stalledUP").ContentPath = "/two/Discovery";
        await RecordAsync();

        await RunAsync();

        Deletions().Should().ContainSingle();
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("{}")]

    // A list that lacks the torrent itself is not the whole list.
    [InlineData("[]")]

    // The request itself fails.
    [InlineData(null)]
    public async Task A_torrent_is_kept_while_the_clients_list_cannot_be_read_and_removed_once_it_can(string? answer)
    {
        Finished();
        await RecordAsync();
        _qbittorrent.Fake.ListAnswer = answer;
        _qbittorrent.Fake.OnRequest = answer is not null ? null : request =>
        {
            if (request.Path == InfoPath && request.Query.Length == 0)
            {
                throw new HttpRequestException("connection reset");
            }
        };

        await RunAsync();

        await ShouldBeKeptAsync();
        _qbittorrent.Fake.Requests.Should().Contain(request => request.Path == InfoPath && request.Query.Length == 0);

        _qbittorrent.Fake.ListAnswer = null;
        _qbittorrent.Fake.OnRequest = null;
        await RunAsync();

        Deletions().Should().ContainSingle();
    }

    [Fact]
    public async Task A_client_that_cannot_say_whether_files_are_shared_keeps_its_torrents()
    {
        ITorrentClient client = new SilentTorrents();

        (await client.MayShareFilesAsync(_client, Hash, CancellationToken.None)).Should().BeTrue();
        (await client.HasStoppedAtSeedGoalAsync(_client, Hash, CancellationToken.None)).Should().BeFalse();
    }

    [Theory]
    [InlineData(1)]

    // Removed from the queue after it had finished: the cancel switched the file off, the data is whole.
    [InlineData(0)]
    public async Task A_given_up_torrent_that_did_complete_waits_for_its_goal(int priority)
    {
        var torrent = Finished(withGoal: false);
        torrent.Files[0].Priority = priority;
        torrent.State = "stalledUP";
        Set(torrent, ("ratio_limit", 1.0), ("ratio", 0.2));
        await RecordAsync();
        await SeedItemAsync(QueueItemState.Failed);

        await RunAsync();

        await ShouldBeKeptAsync();

        torrent.State = "stoppedUP";
        await RunAsync();

        await ShouldBeKeptAsync();

        Set(torrent, ("ratio", 1.0));
        await RunAsync();

        Deletions().Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_partial_torrent_a_song_was_imported_from_is_kept_even_when_its_item_was_cleared(bool cleared)
    {
        var torrent = Partial("stalledDL");
        torrent.Files.Add(new FakeTorrentFile(1, "Discovery/01 - One More Time.flac", 30) { Progress = 1 });
        await RecordAsync(imported: cleared);

        if (!cleared)
        {
            await SeedItemAsync(QueueItemState.Imported);
        }

        await SeedItemAsync(QueueItemState.Failed);

        await RunAsync();

        await ShouldBeKeptAsync();
    }

    [Theory]
    [InlineData("stalledDL")]
    [InlineData("error")]
    public async Task A_given_up_torrent_is_removed_when_the_import_was_from_an_earlier_add_of_it(string state)
    {
        Partial(state);
        await RecordAsync();
        await SeedItemAsync(QueueItemState.Imported, finishedAt: Added.AddDays(-1));
        await SeedItemAsync(QueueItemState.Cancelled);

        await RunAsync();

        Deletions().Should().Equal((Hash, true));
        (await RowsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(60)]
    [InlineData(null)]
    public async Task A_given_up_torrent_is_kept_when_the_import_was_or_may_have_been_from_this_add_of_it(int? minutesAfterTheAdd)
    {
        Partial("stalledDL");
        await RecordAsync();
        await SeedItemAsync(QueueItemState.Imported, finishedAt: minutesAfterTheAdd is { } minutes ? Added.AddMinutes(minutes) : null);
        await SeedItemAsync(QueueItemState.Cancelled);

        await RunAsync();

        await ShouldBeKeptAsync();
    }

    [Fact]
    public async Task A_given_up_torrent_with_one_song_finished_is_kept()
    {
        var torrent = Partial("stalledDL");
        torrent.Files.Add(new FakeTorrentFile(1, "Discovery/01 - One More Time.flac", 30) { Progress = 1 });
        await RecordAsync();
        await SeedItemAsync(QueueItemState.Failed);

        await RunAsync();

        await ShouldBeKeptAsync();
    }

    [Fact]
    public async Task A_torrent_whose_files_the_client_does_not_list_is_kept()
    {
        Partial("stalledDL").Files.Clear();
        await RecordAsync();
        await SeedItemAsync(QueueItemState.Failed);

        await RunAsync();

        await ShouldBeKeptAsync();
    }

    [Fact]
    public async Task A_given_up_torrent_in_an_error_state_is_removed_without_a_goal()
    {
        Partial("error");
        await RecordAsync();
        await SeedItemAsync(QueueItemState.Failed);

        await RunAsync();

        Deletions().Should().Equal((Hash, true));
    }

    [Theory]
    [InlineData("error", 1)]
    [InlineData("missingFiles", 1)]
    [InlineData("missingFiles", 0)]
    public async Task A_torrent_in_an_error_state_is_kept_when_a_wanted_file_was_or_may_have_been_finished(string state, double progress)
    {
        Partial(state).Files[0].Progress = progress;
        await RecordAsync();
        await SeedItemAsync(QueueItemState.Failed);

        await RunAsync();

        await ShouldBeKeptAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task A_torrent_in_an_error_state_is_kept_when_a_song_was_or_may_have_been_imported(bool? imported)
    {
        Partial("error");
        await RecordAsync(imported: imported);
        await SeedItemAsync(QueueItemState.Failed);

        await RunAsync();

        await ShouldBeKeptAsync();
    }

    [Fact]
    public async Task The_torrents_of_a_disabled_client_are_kept()
    {
        Finished();
        await RecordAsync();
        _client.Enabled = false;

        await RunAsync();

        await ShouldBeKeptAsync();
        _qbittorrent.Fake.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Switching_the_setting_off_during_a_run_stops_it()
    {
        Finished();
        await RecordAsync();
        _qbittorrent.Fake.OnRequest = request =>
        {
            if (request.Path == InfoPath)
            {
                _options.RemoveFinishedTorrents = false;
            }
        };

        await RunAsync();

        await ShouldBeKeptAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_imported_file_survives_its_torrents_data(bool hardLink)
    {
        var disk = new DiskOperations();
        var data = Path.Combine(_root, "torrents", "03 - Digital Love.flac");
        var staged = Path.Combine(_root, "staging", "03 - Digital Love.flac");
        var library = Path.Combine(_root, "library", "Digital Love.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(data)!);
        Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
        Directory.CreateDirectory(Path.GetDirectoryName(library)!);
        await File.WriteAllTextAsync(data, "flac bytes");

        if (hardLink)
        {
            disk.TryCreateHardLink(data, staged).Should().BeTrue();
        }
        else
        {
            disk.CopyFile(data, staged);
        }

        disk.MoveFile(staged, library);

        Finished();
        await RecordAsync();
        await SeedItemAsync(QueueItemState.Imported);
        _qbittorrent.Fake.OnRequest = request =>
        {
            if (request.Path == DeletePath)
            {
                File.Delete(data);
            }
        };

        await RunAsync();

        File.Exists(data).Should().BeFalse();
        (await File.ReadAllTextAsync(library)).Should().Be("flac bytes");
    }

    [Fact]
    public void The_task_runs_every_fifteen_minutes()
    {
        new TorrentScheduledTasks().Tasks.Should().Equal(new ScheduledTaskDefinition("RemoveFinishedTorrents", TimeSpan.FromMinutes(15)));
    }

    public void Dispose()
    {
        _services.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private static long Unix(DateTime time) => new DateTimeOffset(time, TimeSpan.Zero).ToUnixTimeSeconds();

    private static void Set(FakeTorrent torrent, params (string Name, object Value)[] fields)
    {
        foreach (var (name, value) in fields)
        {
            torrent.Fields[name] = value;
        }
    }

    /// <summary>A torrent whose one wanted file is whole, stopped by the client; past a ratio goal of its own by default.</summary>
    private FakeTorrent Finished(string hash = Hash, bool withGoal = true)
    {
        var torrent = _qbittorrent.Fake.AddTorrent(hash, "stoppedUP");
        torrent.HasMetadata = true;
        torrent.Progress = 1;
        torrent.Files.Add(new FakeTorrentFile(0, Song, 30) { Progress = 1 });
        torrent.Files.Add(new FakeTorrentFile(9, "Discovery/04 - Harder.flac", 30) { Priority = 0, Progress = 0.1 });
        torrent.ContentPath = $"/downloads/{hash[..4]} Discovery";
        Set(torrent, ("added_on", Unix(Added)));

        if (withGoal)
        {
            Set(torrent, ("ratio_limit", 1.0), ("ratio", 1.2));
        }

        return torrent;
    }

    /// <summary>A torrent with no files listed and the empty content path qBittorrent reports until it knows them.</summary>
    private FakeTorrent Magnet(string hash, string state, bool? hasMetadata)
    {
        var torrent = _qbittorrent.Fake.AddTorrent(hash, state);
        torrent.HasMetadata = hasMetadata;
        torrent.ContentPath = string.Empty;
        Set(torrent, ("added_on", Unix(Added)));

        return torrent;
    }

    /// <summary>A torrent with part of its one wanted file.</summary>
    private FakeTorrent Partial(string state)
    {
        var torrent = _qbittorrent.Fake.AddTorrent(Hash, state);
        torrent.HasMetadata = true;
        torrent.Progress = 0.4;
        torrent.Files.Add(new FakeTorrentFile(0, Song, 30) { Progress = 0.4 });

        // A cover shares its pieces with the song beside it, so it can be whole though nobody wanted it.
        torrent.Files.Add(new FakeTorrentFile(8, "Discovery/cover.jpg", 1) { Priority = 0, Progress = 1 });
        Set(torrent, ("added_on", Unix(Added)));

        return torrent;
    }

    private List<(string Hash, bool WithData)> Deletions() =>
        [.. _qbittorrent.Fake.Requests.Where(request => request.Path == DeletePath).Select(request => (request.Form["hashes"], request.Form["deleteFiles"] == "true"))];

    private async Task ShouldBeKeptAsync()
    {
        Deletions().Should().BeEmpty();
        _qbittorrent.Fake.Torrents.Should().ContainKey(Hash);
        (await RowsAsync()).Should().ContainSingle();
    }

    private void ShouldSayItMayShare() =>
        _log.Lines.Should().ContainSingle(line => line.Level == LogLevel.Debug).Which.Text.Should().Contain(Hash).And.Contain("same files");

    private async Task RunAsync()
    {
        var options = Substitute.For<IOptionsMonitor<ImportOptions>>();
        options.CurrentValue.Returns(_options);
        var scopes = _services.GetRequiredService<IServiceScopeFactory>();
        using var added = new AddedTorrentStore(scopes, _time, NullLogger.Instance);
        var handler = new RemoveFinishedTorrentsCommandHandler(scopes, _qbittorrent.Client, added, options, _time, _log);

        await handler.ExecuteAsync(new CommandContext(1, null, CommandTrigger.Scheduled, _ => Task.CompletedTask), CancellationToken.None);
    }

    private async Task RecordAsync(string hash = Hash, DateTime? lastGrabbedAt = null, DateTime? clientAddedAt = null, bool? imported = false)
    {
        using var scope = _services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<WondarrDbContext>();
        database.AddedTorrents.Add(new AddedTorrent
        {
            DownloadClientId = _client.Id,
            InfoHash = hash,
            AddedAt = Added,
            LastGrabbedAt = lastGrabbedAt ?? Added,
            ClientAddedAt = clientAddedAt,
            Imported = imported,
        });
        await database.SaveChangesAsync();
    }

    private async Task<List<AddedTorrent>> RowsAsync()
    {
        using var scope = _services.CreateScope();

        return await scope.ServiceProvider.GetRequiredService<WondarrDbContext>().AddedTorrents.AsNoTracking().ToListAsync();
    }

    private Task<long> SeedItemAsync(QueueItemState state, string hash = Hash, long? clientId = null, bool added = true, DateTime? finishedAt = null) =>
        SeedItemAsync(state, new ContainerGrab(clientId ?? _client.Id, 1, "guid", hash, null, Song, "staging", null, added).Serialize(), finishedAt);

    private async Task<long> SeedItemAsync(QueueItemState state, string? handle, DateTime? finishedAt = null)
    {
        using var scope = _services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<WondarrDbContext>();
        var item = new QueueItem
        {
            SongId = ++_songs,
            CandidateId = 1,
            SearchRunId = 1,
            SourceType = SourceTypes.Torznab,
            Handle = handle,
            Destination = "wondarr/one",
            State = state,
            FinishedAt = finishedAt,
        };
        database.QueueItems.Add(item);
        await database.SaveChangesAsync();

        return item.Id;
    }

    private async Task SetStateAsync(long id, QueueItemState state)
    {
        using var scope = _services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<WondarrDbContext>().QueueItems
            .Where(item => item.Id == id)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.State, state));
    }

    private sealed class SilentTorrents : ITorrentClient
    {
        public Task AddAsync(DownloadClient client, TorrentAddRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<TorrentInfo?> GetAsync(DownloadClient client, string infoHash, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<TorrentFileInfo>> GetFilesAsync(DownloadClient client, string infoHash, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task SetFilePriorityAsync(DownloadClient client, string infoHash, IReadOnlyCollection<int> fileIndexes, int priority, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task StartAsync(DownloadClient client, string infoHash, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task StopAsync(DownloadClient client, string infoHash, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task RemoveAsync(DownloadClient client, string infoHash, bool deleteFiles, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class LevelLogger : ILogger<RemoveFinishedTorrentsCommandHandler>
    {
        public List<(LogLevel Level, string Text)> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add((logLevel, formatter(state, exception)));
    }
}
