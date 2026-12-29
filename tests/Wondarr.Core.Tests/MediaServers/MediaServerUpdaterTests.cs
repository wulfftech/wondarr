using Wondarr.Core.Domain;
using Wondarr.Core.Importing;
using Wondarr.Core.MediaServers;
using Wondarr.Core.Persistence;
using Wondarr.Core.Tests.Persistence;
using Wondarr.Testing;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Wondarr.Core.Tests.MediaServers;

public sealed class MediaServerUpdaterTests : IAsyncDisposable
{
    private const string JellyfinKey = "jf-key-0123456789";

    // Wondarr's own paths are the host's (the folder comes from Path.GetDirectoryName of a file path);
    // Jellyfin keeps the library somewhere else, which is what the path map translates.
    private static readonly string MusicRoot = Path.Combine(Path.GetTempPath(), "wondarr-ms-tests", "music");

    private readonly TrackingTimeProvider _time = new(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
    private readonly SqliteTestDatabase _database = new();
    private readonly IJellyfinClient _jellyfin = Substitute.For<IJellyfinClient>();
    private readonly INavidromeClient _navidrome = Substitute.For<INavidromeClient>();
    private readonly IAutopulseClient _autopulse = Substitute.For<IAutopulseClient>();
    private readonly IMediaServerConnectionService _connection = Substitute.For<IMediaServerConnectionService>();
    private readonly CapturingLogger _logger = new();
    private readonly ServiceProvider _provider;
    private readonly MediaServerUpdater _updater;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Dictionary<long, string> _jellyfinPaths = [];
    private readonly Dictionary<long, string> _autopulsePaths = [];
    private readonly NavidromeCredentials _credentials = new(new Uri("http://nd:4533"), "wondarr", "nd-pass-0123456789");

    private bool _jellyfinConnected = true;
    private bool _navidromeConnected = true;
    private bool _autopulseConnected;

    public MediaServerUpdaterTests()
    {
        _database.MigrateAsync(_time).GetAwaiter().GetResult();

        _connection.GetJellyfinContextAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            Task.FromResult<JellyfinContext?>(_jellyfinConnected
                ? new JellyfinContext(new Uri("http://jf:8096"), JellyfinKey, new Dictionary<long, string>(_jellyfinPaths))
                : null));
        _connection.GetNavidromeContextAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            Task.FromResult<NavidromeCredentials?>(_navidromeConnected ? _credentials : null));

        _connection.GetAutopulseContextAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            Task.FromResult<AutopulseContext?>(_autopulseConnected
                ? new AutopulseContext(
                    new AutopulseConnection(new Uri("http://ap:2875"), "admin", "ap-pass-0123456789", "wondarr"),
                    new Dictionary<long, string>(_autopulsePaths))
                : null));

        _navidrome.GetScanStatusAsync(Arg.Any<NavidromeCredentials>(), Arg.Any<CancellationToken>())
            .Returns(new NavidromeScanStatus(Scanning: false));

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_time);
        services.AddDbContext<WondarrDbContext>(builder => builder
            .UseSqlite($"Data Source={_database.FilePath}")
            .UseSnakeCaseNamingConvention());
        services.AddScoped(_ => _jellyfin);
        services.AddScoped(_ => _navidrome);
        services.AddScoped(_ => _autopulse);
        services.AddScoped(_ => _connection);

        _provider = services.BuildServiceProvider();

        _updater = new MediaServerUpdater(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _time,
            _logger);
    }

    [Fact]
    public async Task An_import_scans_both_servers_once_the_library_is_quiet()
    {
        var library = await SeedLibraryAsync("Music", MusicRoot);
        _jellyfinPaths[library] = "/media/music";
        var fileId = await SeedFileAsync(library, Path.Combine(MusicRoot, "Daft Punk", "Discovery", "01 - One More Time.flac"));

        await _updater.StartAsync(_stopping.Token);
        await _updater.HandleAsync(new SongImportedEvent(1, fileId, Upgraded: false), CancellationToken.None);

        await AdvanceAsync(MediaServerUpdater.QuietPeriod - TimeSpan.FromSeconds(1));
        JellyfinCalls().Should().BeEmpty("the library has not been quiet for long enough");
        NavidromeScans().Should().Be(0);
        _updater.IsPending(MediaServerKind.Jellyfin).Should().BeTrue();

        await AdvanceUntilAsync(() => JellyfinCalls().Count == 1 && NavidromeScans() == 1, "both scans after the quiet period");

        JellyfinCalls().Single().Should().Equal("/media/music/Daft Punk/Discovery");
        await _jellyfin.Received(1).NotifyUpdatedAsync(
            new Uri("http://jf:8096"),
            JellyfinKey,
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<CancellationToken>());
        _updater.IsPending(MediaServerKind.Jellyfin).Should().BeFalse();
        _updater.IsPending(MediaServerKind.Navidrome).Should().BeFalse();
    }

    [Fact]
    public async Task A_burst_is_one_call_to_Jellyfin_carrying_every_folder_and_one_scan_of_Navidrome()
    {
        var library = await SeedLibraryAsync("Music", MusicRoot);
        var first = await SeedFileAsync(library, Path.Combine(MusicRoot, "A", "One", "01.flac"));
        var second = await SeedFileAsync(library, Path.Combine(MusicRoot, "A", "One", "02.flac"));
        var third = await SeedFileAsync(library, Path.Combine(MusicRoot, "B", "Two", "01.flac"));

        await _updater.StartAsync(_stopping.Token);

        foreach (var id in new[] { first, second, third })
        {
            await _updater.HandleAsync(new SongImportedEvent(id, id, Upgraded: false), CancellationToken.None);
            await AdvanceAsync(TimeSpan.FromSeconds(2));
        }

        _updater.RequestFolder(library, Path.Combine(MusicRoot, "C", "Three"));

        await AdvanceUntilAsync(() => BothIdle() && JellyfinCalls().Count > 0, "the one scan after the last request");

        JellyfinCalls().Should().ContainSingle();
        JellyfinCalls()[0].Should().BeEquivalentTo(
        [
            Path.Combine(MusicRoot, "A", "One"),
            Path.Combine(MusicRoot, "B", "Two"),
            Path.Combine(MusicRoot, "C", "Three"),
        ]);
        NavidromeScans().Should().Be(1);
    }

    [Fact]
    public async Task Requests_that_keep_arriving_are_still_sent_by_MaxDelay()
    {
        var library = await SeedLibraryAsync("Music", MusicRoot);
        var fileId = await SeedFileAsync(library, Path.Combine(MusicRoot, "A", "One", "01.flac"));

        await _updater.StartAsync(_stopping.Token);

        for (var elapsed = TimeSpan.Zero;
             elapsed < MediaServerUpdater.MaxDelay + TimeSpan.FromSeconds(5);
             elapsed += TimeSpan.FromSeconds(5))
        {
            await _updater.HandleAsync(new SongImportedEvent(1, fileId, Upgraded: false), CancellationToken.None);
            await AdvanceAsync(TimeSpan.FromSeconds(5));
        }

        await EventuallyAsync(() => JellyfinCalls().Count > 0 && NavidromeScans() > 0, "the scan MaxDelay forces");

        JellyfinCalls().Should().ContainSingle("the first pending request goes out no later than MaxDelay");
    }

    [Fact]
    public async Task More_than_twenty_five_folders_in_one_library_send_its_root_once()
    {
        var library = await SeedLibraryAsync("Music", MusicRoot);
        _jellyfinPaths[library] = "/media/music";

        await _updater.StartAsync(_stopping.Token);

        for (var index = 0; index <= MediaServerUpdater.MaxFoldersPerLibrary; index++)
        {
            _updater.RequestFolder(library, Path.Combine(MusicRoot, "Artist", $"Album {index}"));
        }

        await AdvanceUntilAsync(() => JellyfinCalls().Count == 1, "the single root call");

        JellyfinCalls().Single().Should().Equal("/media/music");
    }

    [Fact]
    public async Task Exactly_twenty_five_folders_are_sent_one_by_one()
    {
        var library = await SeedLibraryAsync("Music", MusicRoot);

        await _updater.StartAsync(_stopping.Token);

        for (var index = 0; index < MediaServerUpdater.MaxFoldersPerLibrary; index++)
        {
            _updater.RequestFolder(library, Path.Combine(MusicRoot, "Artist", $"Album {index}"));
        }

        await AdvanceUntilAsync(() => JellyfinCalls().Count == 1, "the call");

        JellyfinCalls().Single().Should().HaveCount(MediaServerUpdater.MaxFoldersPerLibrary);
    }

    [Fact]
    public async Task A_folder_that_was_deleted_is_sent_too_and_each_library_is_mapped_on_its_own()
    {
        var music = await SeedLibraryAsync("Music", MusicRoot);
        var booksRoot = Path.Combine(Path.GetTempPath(), "wondarr-ms-tests", "books");
        var books = await SeedLibraryAsync("Books", booksRoot);
        _jellyfinPaths[music] = "/media/music";

        await _updater.StartAsync(_stopping.Token);

        // Nothing is on disk or in the database for either folder: the file was just deleted.
        _updater.RequestFolder(music, Path.Combine(MusicRoot, "Gone", "Album"));
        _updater.RequestFolder(books, Path.Combine(booksRoot, "Author", "Title"));

        await AdvanceUntilAsync(() => JellyfinCalls().Count == 1, "the call");

        JellyfinCalls().Single().Should().BeEquivalentTo(
        [
            "/media/music/Gone/Album",
            Path.Combine(booksRoot, "Author", "Title"),
        ]);
    }

    [Fact]
    public async Task A_library_that_no_longer_exists_is_ignored_without_a_failure()
    {
        await _updater.StartAsync(_stopping.Token);
        _updater.RequestFolder(424242, "/gone/folder");

        await AdvanceUntilAsync(BothIdle, "the request to be handled");
        await AdvanceAsync(MediaServerUpdater.RetryDelay * 2);

        JellyfinCalls().Should().BeEmpty();
        _updater.GetLastError(MediaServerKind.Jellyfin).Should().BeNull();
    }

    [Fact]
    public async Task Nothing_is_sent_and_nothing_is_wrong_when_no_server_is_connected()
    {
        _jellyfinConnected = false;
        _navidromeConnected = false;

        var library = await SeedLibraryAsync("Music", MusicRoot);

        await _updater.StartAsync(_stopping.Token);
        _updater.RequestFolder(library, Path.Combine(MusicRoot, "A", "One"));

        await AdvanceUntilAsync(BothIdle, "the batch to be dropped");
        await AdvanceAsync(MediaServerUpdater.RetryDelay * 2);

        JellyfinCalls().Should().BeEmpty();
        NavidromeScans().Should().Be(0);
        await _navidrome.DidNotReceiveWithAnyArgs().GetScanStatusAsync(default!, default);
        _updater.GetLastError(MediaServerKind.Jellyfin).Should().BeNull();
        _updater.GetLastError(MediaServerKind.Navidrome).Should().BeNull();
    }

    [Fact]
    public async Task One_server_being_down_neither_repeats_nor_delays_the_other()
    {
        var library = await SeedLibraryAsync("Music", MusicRoot);
        var attempts = new RefCounter();

        _jellyfin.NotifyUpdatedAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                attempts.Next();

                return Task.FromException(new MediaServerException("The Jellyfin server could not be reached: refused"));
            });

        await _updater.StartAsync(_stopping.Token);
        var start = _time.GetUtcNow();
        _updater.RequestFolder(library, Path.Combine(MusicRoot, "A", "One"));

        // Navidrome goes out on the quiet period, whatever Jellyfin does.
        await AdvanceUntilAsync(() => NavidromeScans() == 1, "Navidrome's scan");
        (_time.GetUtcNow() - start).Should().BeLessThan(
            MediaServerUpdater.QuietPeriod + TimeSpan.FromSeconds(3),
            "Jellyfin's failing and retrying must not delay Navidrome");
        attempts.Value.Should().BeLessThanOrEqualTo(1);

        await AdvanceUntilAsync(() => attempts.Value == MediaServerUpdater.MaxAttempts, "Jellyfin's third attempt");
        await AdvanceAsync(MediaServerUpdater.RetryDelay * 3);

        attempts.Value.Should().Be(MediaServerUpdater.MaxAttempts, "three attempts in a row, then the batch is dropped");
        NavidromeScans().Should().Be(1, "Jellyfin's retries never rescan Navidrome");
        _updater.IsPending(MediaServerKind.Jellyfin).Should().BeFalse();
        _updater.GetLastError(MediaServerKind.Jellyfin).Should().Contain("could not be reached");
        _updater.GetLastError(MediaServerKind.Navidrome).Should().BeNull();
    }

    [Fact]
    public async Task A_Jellyfin_call_that_never_returns_does_not_hold_Navidrome_back()
    {
        var library = await SeedLibraryAsync("Music", MusicRoot);
        var hang = new TaskCompletionSource();

        _jellyfin.NotifyUpdatedAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ => hang.Task);

        await _updater.StartAsync(_stopping.Token);
        var start = _time.GetUtcNow();
        _updater.RequestFolder(library, Path.Combine(MusicRoot, "A", "One"));

        await AdvanceUntilAsync(() => JellyfinCalls().Count == 1 && NavidromeScans() == 1, "both servers to be asked");
        (_time.GetUtcNow() - start).Should().BeLessThan(MediaServerUpdater.QuietPeriod + TimeSpan.FromSeconds(3));

        // A second import while Jellyfin is still stuck is scanned by Navidrome on schedule too.
        _updater.RequestFolder(library, Path.Combine(MusicRoot, "B", "Two"));
        await AdvanceUntilAsync(() => NavidromeScans() == 2, "Navidrome's second scan");

        hang.SetResult();
    }

    [Fact]
    public async Task A_request_arriving_while_a_send_is_in_flight_gets_its_own_scan()
    {
        var library = await SeedLibraryAsync("Music", MusicRoot);
        var release = new TaskCompletionSource();

        _jellyfin.NotifyUpdatedAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ => release.Task);
        _navidrome.StartScanAsync(Arg.Any<NavidromeCredentials>(), Arg.Any<CancellationToken>())
            .Returns(_ => release.Task);

        await _updater.StartAsync(_stopping.Token);
        _updater.RequestFolder(library, Path.Combine(MusicRoot, "A", "One"));

        await AdvanceUntilAsync(() => JellyfinCalls().Count == 1 && NavidromeScans() == 1, "both sends to be in flight");

        // Imported while the first sends are blocked.
        _updater.RequestFolder(library, Path.Combine(MusicRoot, "B", "Two"));
        release.SetResult();

        await AdvanceUntilAsync(() => JellyfinCalls().Count == 2 && NavidromeScans() == 2, "a second scan of each");

        JellyfinCalls()[0].Should().Equal(Path.Combine(MusicRoot, "A", "One"));
        JellyfinCalls()[1].Should().Equal(Path.Combine(MusicRoot, "B", "Two"));
    }

    [Fact]
    public async Task A_library_with_a_blank_root_is_skipped_without_a_failure()
    {
        var blank = await SeedLibraryAsync("Blank", "");

        await _updater.StartAsync(_stopping.Token);
        _updater.RequestFolder(blank, "/somewhere/else");

        await AdvanceUntilAsync(BothIdle, "the request to be handled");
        await AdvanceAsync(MediaServerUpdater.RetryDelay * 2);

        JellyfinCalls().Should().BeEmpty();
        _updater.GetLastError(MediaServerKind.Jellyfin).Should().BeNull();
    }

    [Fact]
    public async Task A_failure_that_is_not_a_media_server_s_stores_a_fixed_text_and_logs_the_exception()
    {
        var library = await SeedLibraryAsync("Music", MusicRoot);

        _jellyfin.NotifyUpdatedAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new InvalidOperationException("Data Source=/secret/path.db;Password=hunter2")));

        await _updater.StartAsync(_stopping.Token);
        _updater.RequestFolder(library, Path.Combine(MusicRoot, "A", "One"));

        await AdvanceUntilAsync(() => JellyfinCalls().Count == 1, "the call");
        await EventuallyAsync(() => _updater.GetLastError(MediaServerKind.Jellyfin) is not null, "the failure to be recorded");

        _updater.GetLastError(MediaServerKind.Jellyfin).Should().Be(MediaServerUpdater.UnexpectedFailure);
        _logger.Lines().Should().Contain(line => line.Level == LogLevel.Warning && line.Message.Contains("failed unexpectedly", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failed_request_is_retried_after_RetryDelay_and_a_success_clears_the_error()
    {
        var library = await SeedLibraryAsync("Music", MusicRoot);
        var attempts = new RefCounter();

        _jellyfin.NotifyUpdatedAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ => attempts.Next() == 1
                ? Task.FromException(new MediaServerException("Jellyfin is not answering"))
                : Task.CompletedTask);

        await _updater.StartAsync(_stopping.Token);
        _updater.RequestFolder(library, Path.Combine(MusicRoot, "A", "One"));

        await AdvanceUntilAsync(() => attempts.Value == 1, "the first attempt");
        await EventuallyAsync(
            () => _updater.GetLastError(MediaServerKind.Jellyfin) is not null && _updater.IsPending(MediaServerKind.Jellyfin),
            "the failure to be recorded and queued for a retry");

        await AdvanceAsync(MediaServerUpdater.RetryDelay - TimeSpan.FromSeconds(5));
        attempts.Value.Should().Be(1, "the retry waits RetryDelay");

        await AdvanceUntilAsync(() => attempts.Value == 2, "the retry");
        await EventuallyAsync(() => _updater.GetLastError(MediaServerKind.Jellyfin) is null, "the success to clear the error");

        _updater.IsPending(MediaServerKind.Jellyfin).Should().BeFalse();
        JellyfinCalls().Should().HaveCount(2);
        JellyfinCalls()[1].Should().Equal(JellyfinCalls()[0], "the retry carries the same folder");
    }

    [Fact]
    public async Task The_first_failure_is_a_warning_and_the_following_ones_are_debug()
    {
        var library = await SeedLibraryAsync("Music", MusicRoot);
        var attempts = new RefCounter();

        _jellyfin.NotifyUpdatedAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                attempts.Next();

                return Task.FromException(new MediaServerException("Jellyfin is not answering"));
            });

        await _updater.StartAsync(_stopping.Token);
        _updater.RequestFolder(library, Path.Combine(MusicRoot, "A", "One"));

        await AdvanceUntilAsync(() => attempts.Value == MediaServerUpdater.MaxAttempts, "the third attempt");
        await AdvanceAsync(MediaServerUpdater.RetryDelay * 2);

        var lines = _logger.Lines();
        lines.Where(line => line.Level == LogLevel.Warning && line.Message.Contains("did not scan", StringComparison.Ordinal))
            .Should().ContainSingle("only the first failure in a row is a warning");
        lines.Where(line => line.Level == LogLevel.Debug && line.Message.Contains("still did not scan", StringComparison.Ordinal))
            .Should().ContainSingle("the second failure is debug");
        lines.Where(line => line.Level == LogLevel.Warning && line.Message.Contains("Giving up", StringComparison.Ordinal))
            .Should().ContainSingle("the dropped batch is final, so it warns");
        lines.Should().OnlyContain(line => !line.Message.Contains(JellyfinKey, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(MediaServerKind.Jellyfin)]
    [InlineData(MediaServerKind.Navidrome)]
    public async Task A_rejected_credential_is_not_retried(MediaServerKind kind)
    {
        var library = await SeedLibraryAsync("Music", MusicRoot);
        var refusal = new MediaServerUnauthorizedException("The server refused the credentials");

        _jellyfin.NotifyUpdatedAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ => kind == MediaServerKind.Jellyfin ? Task.FromException(refusal) : Task.CompletedTask);
        _navidrome.GetScanStatusAsync(Arg.Any<NavidromeCredentials>(), Arg.Any<CancellationToken>())
            .Returns<Task<NavidromeScanStatus>>(_ => kind == MediaServerKind.Navidrome
                ? throw refusal
                : Task.FromResult(new NavidromeScanStatus(false)));

        await _updater.StartAsync(_stopping.Token);
        _updater.RequestFolder(library, Path.Combine(MusicRoot, "A", "One"));

        await AdvanceUntilAsync(BothIdle, "the batch to be handled");
        await AdvanceAsync(MediaServerUpdater.RetryDelay * 3);

        if (kind == MediaServerKind.Jellyfin)
        {
            JellyfinCalls().Should().ContainSingle();
        }
        else
        {
            await _navidrome.ReceivedWithAnyArgs(1).GetScanStatusAsync(default!, default);
        }

        _updater.GetLastError(kind).Should().Be("The server refused the credentials");
        _updater.IsPending(kind).Should().BeFalse();
    }

    [Fact]
    public async Task A_scan_that_is_already_running_keeps_the_request_pending_and_looks_again_after_30_seconds()
    {
        var library = await SeedLibraryAsync("Music", MusicRoot);
        var looks = new RefCounter();

        _navidrome.GetScanStatusAsync(Arg.Any<NavidromeCredentials>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new NavidromeScanStatus(Scanning: looks.Next() <= 2)));

        await _updater.StartAsync(_stopping.Token);
        _updater.RequestFolder(library, Path.Combine(MusicRoot, "A", "One"));

        await AdvanceUntilAsync(() => looks.Value == 1, "the first look");
        await EventuallyAsync(() => _updater.IsPending(MediaServerKind.Navidrome), "the request to stay pending");
        NavidromeScans().Should().Be(0, "a scan requested during a running one would be lost");
        _updater.GetLastError(MediaServerKind.Navidrome).Should().BeNull("waiting for a scan is not a failure");

        await AdvanceAsync(MediaServerUpdater.ScanRecheckDelay - TimeSpan.FromSeconds(2));
        looks.Value.Should().Be(1, "the next look is 30 seconds on");

        await AdvanceUntilAsync(() => looks.Value == 2, "the second look");
        await EventuallyAsync(() => _updater.IsPending(MediaServerKind.Navidrome), "the request to stay pending");
        NavidromeScans().Should().Be(0);

        await AdvanceUntilAsync(() => NavidromeScans() == 1, "the scan once the running one has finished");

        looks.Value.Should().Be(3);
        _updater.GetLastError(MediaServerKind.Navidrome).Should().BeNull();
        _logger.Lines().Should().NotContain(line => line.Level == LogLevel.Warning, "waiting is not worth a warning");
    }

    [Fact]
    public async Task A_scan_that_never_finishes_is_given_up_after_sixty_looks_with_a_warning()
    {
        var library = await SeedLibraryAsync("Music", MusicRoot);
        var looks = new RefCounter();

        _navidrome.GetScanStatusAsync(Arg.Any<NavidromeCredentials>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                looks.Next();

                return Task.FromResult(new NavidromeScanStatus(Scanning: true));
            });

        await _updater.StartAsync(_stopping.Token);
        _updater.RequestFolder(library, Path.Combine(MusicRoot, "A", "One"));

        await AdvanceUntilAsync(() => looks.Value == MediaServerUpdater.MaxScanLooks, "the sixtieth look", TimeSpan.FromSeconds(5), 1_000);
        await AdvanceAsync(MediaServerUpdater.ScanRecheckDelay * 3);

        looks.Value.Should().Be(MediaServerUpdater.MaxScanLooks);
        NavidromeScans().Should().Be(0);
        _updater.IsPending(MediaServerKind.Navidrome).Should().BeFalse();
        _updater.GetLastError(MediaServerKind.Navidrome).Should().Contain("still scanning");
        _logger.Lines().Should().Contain(line => line.Level == LogLevel.Warning && line.Message.Contains("Giving up", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_request_arriving_while_a_scan_is_running_is_not_lost()
    {
        var library = await SeedLibraryAsync("Music", MusicRoot);
        var running = true;

        _navidrome.GetScanStatusAsync(Arg.Any<NavidromeCredentials>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new NavidromeScanStatus(Scanning: Volatile.Read(ref running))));

        await _updater.StartAsync(_stopping.Token);
        _updater.RequestFolder(library, Path.Combine(MusicRoot, "A", "One"));

        await AdvanceUntilAsync(() => _navidrome.ReceivedCalls().Any(call => call.GetMethodInfo().Name == nameof(INavidromeClient.GetScanStatusAsync)), "the first look");

        // The call is seen before its answer is made: until the request waits again, the look could still find no scan.
        await EventuallyAsync(() => _updater.IsPending(MediaServerKind.Navidrome), "the request to wait for the running scan");

        // The running scan ends, but another import arrived meanwhile.
        Volatile.Write(ref running, false);
        _updater.RequestFolder(library, Path.Combine(MusicRoot, "B", "Two"));

        await AdvanceUntilAsync(() => NavidromeScans() == 1, "the scan");
        await AdvanceAsync(MediaServerUpdater.RetryDelay);

        NavidromeScans().Should().Be(1, "both requests are covered by one scan");
    }

    [Fact]
    public async Task Requests_without_a_folder_are_ignored()
    {
        await _updater.StartAsync(_stopping.Token);

        _updater.RequestFolder(0, "/x");
        _updater.RequestFolder(1, " ");

        _updater.IsPending(MediaServerKind.Jellyfin).Should().BeFalse();
        _updater.IsPending(MediaServerKind.Navidrome).Should().BeFalse();
    }

    [Fact]
    public async Task Autopulse_gets_one_request_per_folder_with_each_library_mapped_on_its_own()
    {
        _autopulseConnected = true;

        var music = await SeedLibraryAsync("Music", MusicRoot);
        var booksRoot = Path.Combine(Path.GetTempPath(), "wondarr-ms-tests", "books");
        var books = await SeedLibraryAsync("Books", booksRoot);
        _autopulsePaths[music] = "/media/music";

        await _updater.StartAsync(_stopping.Token);
        _updater.RequestFolder(music, Path.Combine(MusicRoot, "A", "One"));
        _updater.RequestFolder(music, Path.Combine(MusicRoot, "B", "Two"));
        _updater.RequestFolder(books, Path.Combine(booksRoot, "Author", "Title"));

        await AdvanceUntilAsync(() => AutopulseCalls().Count == 3, "one request per folder");
        await AdvanceAsync(MediaServerUpdater.RetryDelay * 2);

        AutopulseCalls().Should().BeEquivalentTo(
        [
            "/media/music/A/One",
            "/media/music/B/Two",
            Path.Combine(booksRoot, "Author", "Title"),
        ]);
        await _autopulse.Received(3).NotifyUpdatedAsync(
            Arg.Is<AutopulseConnection>(connection => connection.Trigger == "wondarr" && connection.Username == "admin"),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
        _updater.IsPending(MediaServerKind.Autopulse).Should().BeFalse();
        _updater.GetLastError(MediaServerKind.Autopulse).Should().BeNull();
    }

    [Theory]
    [InlineData("/media/music", "/media/music/A/One")]
    [InlineData("/media/music/", "/media/music/A/One")]
    [InlineData(@"D:\Music", @"D:\Music\A\One")]
    [InlineData(@"D:\Music\", @"D:\Music\A\One")]
    public async Task Autopulse_is_told_the_path_under_a_posix_or_a_windows_root(string root, string expected)
    {
        _autopulseConnected = true;

        var library = await SeedLibraryAsync("Music", MusicRoot);
        _autopulsePaths[library] = root;

        await _updater.StartAsync(_stopping.Token);
        _updater.RequestFolder(library, Path.Combine(MusicRoot, "A", "One"));

        await AdvanceUntilAsync(() => AutopulseCalls().Count == 1, "the request");

        AutopulseCalls().Should().Equal(expected);
    }

    [Fact]
    public async Task A_blank_autopulse_path_means_the_same_path()
    {
        _autopulseConnected = true;

        var library = await SeedLibraryAsync("Music", MusicRoot);
        var folder = Path.Combine(MusicRoot, "A", "One");

        await _updater.StartAsync(_stopping.Token);
        _updater.RequestFolder(library, folder);

        await AdvanceUntilAsync(() => AutopulseCalls().Count == 1, "the request");

        AutopulseCalls().Should().Equal(folder);
    }

    [Fact]
    public async Task An_import_is_sent_to_autopulse_as_the_folder_of_its_file()
    {
        _autopulseConnected = true;

        var library = await SeedLibraryAsync("Music", MusicRoot);
        _autopulsePaths[library] = "/media/music";
        var fileId = await SeedFileAsync(library, Path.Combine(MusicRoot, "Daft Punk", "Discovery", "01 - One More Time.flac"));

        await _updater.StartAsync(_stopping.Token);
        await _updater.HandleAsync(new SongImportedEvent(1, fileId, Upgraded: false), CancellationToken.None);

        await AdvanceAsync(MediaServerUpdater.QuietPeriod - TimeSpan.FromSeconds(1));
        AutopulseCalls().Should().BeEmpty("the library has not been quiet for long enough");

        await AdvanceUntilAsync(() => AutopulseCalls().Count == 1, "the request after the quiet period");

        AutopulseCalls().Should().Equal("/media/music/Daft Punk/Discovery");
    }

    [Fact]
    public async Task Requests_that_keep_arriving_still_reach_autopulse_by_MaxDelay()
    {
        _autopulseConnected = true;

        var library = await SeedLibraryAsync("Music", MusicRoot);
        var fileId = await SeedFileAsync(library, Path.Combine(MusicRoot, "A", "One", "01.flac"));

        await _updater.StartAsync(_stopping.Token);

        for (var elapsed = TimeSpan.Zero;
             elapsed < MediaServerUpdater.MaxDelay + TimeSpan.FromSeconds(5);
             elapsed += TimeSpan.FromSeconds(5))
        {
            await _updater.HandleAsync(new SongImportedEvent(1, fileId, Upgraded: false), CancellationToken.None);
            await AdvanceAsync(TimeSpan.FromSeconds(5));
        }

        await EventuallyAsync(() => AutopulseCalls().Count > 0, "the request MaxDelay forces");
    }

    [Fact]
    public async Task More_than_twenty_five_folders_in_one_library_send_its_root_to_autopulse_once()
    {
        _autopulseConnected = true;

        var library = await SeedLibraryAsync("Music", MusicRoot);
        _autopulsePaths[library] = "/media/music";

        await _updater.StartAsync(_stopping.Token);

        for (var index = 0; index <= MediaServerUpdater.MaxFoldersPerLibrary; index++)
        {
            _updater.RequestFolder(library, Path.Combine(MusicRoot, "Artist", $"Album {index}"));
        }

        await AdvanceUntilAsync(() => AutopulseCalls().Count == 1, "the single root request");
        await AdvanceAsync(MediaServerUpdater.RetryDelay);

        AutopulseCalls().Should().Equal("/media/music");
    }

    [Fact]
    public async Task Exactly_twenty_five_folders_are_sent_to_autopulse_one_by_one()
    {
        _autopulseConnected = true;

        var library = await SeedLibraryAsync("Music", MusicRoot);

        await _updater.StartAsync(_stopping.Token);

        for (var index = 0; index < MediaServerUpdater.MaxFoldersPerLibrary; index++)
        {
            _updater.RequestFolder(library, Path.Combine(MusicRoot, "Artist", $"Album {index}"));
        }

        await AdvanceUntilAsync(() => AutopulseCalls().Count == MediaServerUpdater.MaxFoldersPerLibrary, "every folder");

        AutopulseCalls().Distinct().Should().HaveCount(MediaServerUpdater.MaxFoldersPerLibrary);
    }

    [Fact]
    public async Task A_failed_autopulse_request_is_retried_after_RetryDelay_and_a_success_clears_the_error()
    {
        _autopulseConnected = true;

        var library = await SeedLibraryAsync("Music", MusicRoot);
        var attempts = new RefCounter();

        _autopulse.NotifyUpdatedAsync(Arg.Any<AutopulseConnection>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => attempts.Next() == 1
                ? Task.FromException(new MediaServerException("autopulse could not be reached: refused"))
                : Task.CompletedTask);

        await _updater.StartAsync(_stopping.Token);
        _updater.RequestFolder(library, Path.Combine(MusicRoot, "A", "One"));

        await AdvanceUntilAsync(() => attempts.Value == 1, "the first attempt");
        await EventuallyAsync(
            () => _updater.GetLastError(MediaServerKind.Autopulse) is not null && _updater.IsPending(MediaServerKind.Autopulse),
            "the failure to be recorded and queued for a retry");

        await AdvanceAsync(MediaServerUpdater.RetryDelay - TimeSpan.FromSeconds(5));
        attempts.Value.Should().Be(1, "the retry waits RetryDelay");

        await AdvanceUntilAsync(() => attempts.Value == 2, "the retry");
        await EventuallyAsync(() => _updater.GetLastError(MediaServerKind.Autopulse) is null, "the success to clear the error");

        _updater.IsPending(MediaServerKind.Autopulse).Should().BeFalse();
        AutopulseCalls().Should().HaveCount(2);
        AutopulseCalls()[1].Should().Be(AutopulseCalls()[0], "the retry carries the same folder");
    }

    [Fact]
    public async Task Autopulse_is_given_up_on_after_MaxAttempts_failures_in_a_row()
    {
        _autopulseConnected = true;

        var library = await SeedLibraryAsync("Music", MusicRoot);
        var attempts = new RefCounter();

        _autopulse.NotifyUpdatedAsync(Arg.Any<AutopulseConnection>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                attempts.Next();

                return Task.FromException(new MediaServerException("autopulse has no trigger named wondarr"));
            });

        await _updater.StartAsync(_stopping.Token);
        _updater.RequestFolder(library, Path.Combine(MusicRoot, "A", "One"));

        await AdvanceUntilAsync(() => attempts.Value == MediaServerUpdater.MaxAttempts, "the third attempt");
        await AdvanceAsync(MediaServerUpdater.RetryDelay * 3);

        attempts.Value.Should().Be(MediaServerUpdater.MaxAttempts, "three attempts in a row, then the batch is dropped");
        _updater.IsPending(MediaServerKind.Autopulse).Should().BeFalse();
        _updater.GetLastError(MediaServerKind.Autopulse).Should().Be("autopulse has no trigger named wondarr");
        _logger.Lines().Should().Contain(line => line.Level == LogLevel.Warning && line.Message.Contains("Giving up", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_refused_autopulse_login_is_not_retried()
    {
        _autopulseConnected = true;

        var library = await SeedLibraryAsync("Music", MusicRoot);
        var attempts = new RefCounter();

        _autopulse.NotifyUpdatedAsync(Arg.Any<AutopulseConnection>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                attempts.Next();

                return Task.FromException(new MediaServerUnauthorizedException("autopulse refused GET /triggers/wondarr with 401."));
            });

        await _updater.StartAsync(_stopping.Token);
        _updater.RequestFolder(library, Path.Combine(MusicRoot, "A", "One"));

        await AdvanceUntilAsync(() => attempts.Value == 1, "the attempt");
        await AdvanceAsync(MediaServerUpdater.RetryDelay * 3);

        attempts.Value.Should().Be(1);
        _updater.GetLastError(MediaServerKind.Autopulse).Should().Contain("refused");
        _updater.IsPending(MediaServerKind.Autopulse).Should().BeFalse();
    }

    [Fact]
    public async Task Autopulse_failing_neither_repeats_nor_delays_Jellyfin_and_Navidrome()
    {
        _autopulseConnected = true;

        var library = await SeedLibraryAsync("Music", MusicRoot);

        _autopulse.NotifyUpdatedAsync(Arg.Any<AutopulseConnection>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new MediaServerException("autopulse could not be reached: refused")));

        await _updater.StartAsync(_stopping.Token);
        _updater.RequestFolder(library, Path.Combine(MusicRoot, "A", "One"));

        await AdvanceUntilAsync(() => JellyfinCalls().Count == 1 && NavidromeScans() == 1, "the other two servers' requests");
        await AdvanceAsync(MediaServerUpdater.RetryDelay * 4);

        JellyfinCalls().Should().ContainSingle();
        NavidromeScans().Should().Be(1);
        _updater.GetLastError(MediaServerKind.Jellyfin).Should().BeNull();
        _updater.GetLastError(MediaServerKind.Navidrome).Should().BeNull();
    }

    [Fact]
    public async Task Nothing_is_sent_and_nothing_is_wrong_when_autopulse_is_not_connected()
    {
        _autopulseConnected = false;

        var library = await SeedLibraryAsync("Music", MusicRoot);

        await _updater.StartAsync(_stopping.Token);
        _updater.RequestFolder(library, Path.Combine(MusicRoot, "A", "One"));

        await AdvanceUntilAsync(() => !_updater.IsPending(MediaServerKind.Autopulse), "the batch to be dropped");
        await AdvanceAsync(MediaServerUpdater.RetryDelay * 2);

        AutopulseCalls().Should().BeEmpty();
        _updater.GetLastError(MediaServerKind.Autopulse).Should().BeNull();
    }

    [Fact]
    public async Task A_library_that_no_longer_exists_sends_nothing_to_autopulse()
    {
        _autopulseConnected = true;

        await _updater.StartAsync(_stopping.Token);
        _updater.RequestFolder(424242, Path.Combine(MusicRoot, "A", "One"));

        await AdvanceUntilAsync(() => !_updater.IsPending(MediaServerKind.Autopulse), "the request to be handled");

        AutopulseCalls().Should().BeEmpty();
        _updater.GetLastError(MediaServerKind.Autopulse).Should().BeNull();
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        await _updater.StopAsync(CancellationToken.None);
        _updater.Dispose();
        _stopping.Dispose();
        await _provider.DisposeAsync();
        _database.Dispose();
    }

    private bool BothIdle() =>
        !_updater.IsPending(MediaServerKind.Jellyfin) && !_updater.IsPending(MediaServerKind.Navidrome);

    /// <summary>The paths each Jellyfin call carried.</summary>
    private List<IReadOnlyList<string>> JellyfinCalls() =>
    [
        .. _jellyfin.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IJellyfinClient.NotifyUpdatedAsync))
            .Select(call => (IReadOnlyList<string>)((IReadOnlyList<string>)call.GetArguments()[2]!).ToList()),
    ];

    /// <summary>The path each autopulse request carried.</summary>
    private List<string> AutopulseCalls() =>
    [
        .. _autopulse.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IAutopulseClient.NotifyUpdatedAsync))
            .Select(call => (string)call.GetArguments()[1]!),
    ];

    private int NavidromeScans() =>
        _navidrome.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(INavidromeClient.StartScanAsync));

    private async Task<long> SeedLibraryAsync(string name, string root)
    {
        await using var context = _database.CreateContext(_time);

        var library = new Library
        {
            Name = $"{name} {Guid.NewGuid():N}",
            RootPath = root,
            NamingTemplate = "{Album Artist Name}/{Album Title}/{track:00} - {Track Title}",
        };

        context.Libraries.Add(library);
        await context.SaveChangesAsync();

        return library.Id;
    }

    private async Task<long> SeedFileAsync(long libraryId, string path)
    {
        await using var context = _database.CreateContext(_time);

        var artist = new Artist { Name = $"Artist {Guid.NewGuid():N}", SortName = "Artist" };
        context.Artists.Add(artist);
        await context.SaveChangesAsync();

        var song = new Song
        {
            Title = "A Song",
            ArtistCredit = artist.Name,
            PrimaryArtistId = artist.Id,
            QualityProfileId = SeedData.StandardProfileId,
            LibraryId = libraryId,
            AddedBy = "ui",
        };

        context.Songs.Add(song);
        await context.SaveChangesAsync();

        var file = new SongFile
        {
            SongId = song.Id,
            Path = path,
            Size = 1_000_000,
            Codec = "flac",
            Container = "flac",
            QualityId = 1,
            SourceType = "soulseek",
            ImportedAt = _time.GetUtcNow().UtcDateTime,
        };

        context.SongFiles.Add(file);
        await context.SaveChangesAsync();

        return file.Id;
    }

    /// <summary>Advances fake time a second at a time, letting both loops run in between.</summary>
    private async Task AdvanceAsync(TimeSpan span)
    {
        for (var elapsed = TimeSpan.Zero; elapsed < span; elapsed += TimeSpan.FromSeconds(1))
        {
            await _time.WaitForPendingTimerAsync(BothIdle);
            await _time.AdvanceAndSettleAsync(TimeSpan.FromSeconds(1));
        }
    }

    private async Task AdvanceUntilAsync(Func<bool> condition, string because, TimeSpan? step = null, int maxSteps = 900)
    {
        var size = step ?? TimeSpan.FromSeconds(1);

        for (var count = 0; count < maxSteps; count++)
        {
            if (condition())
            {
                return;
            }

            await _time.WaitForPendingTimerAsync(() => condition() || BothIdle());
            await _time.AdvanceAndSettleAsync(size, condition);
        }

        condition().Should().BeTrue($"expected {because} within {maxSteps} steps of {size.TotalSeconds} fake seconds");
    }

    private static async Task EventuallyAsync(Func<bool> condition, string what)
    {
        var deadline = Environment.TickCount64 + 30_000;

        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException($"Timed out waiting for {what}.");
            }

            await Task.Delay(1);
        }
    }

    private sealed class RefCounter
    {
        private int _value;

        public int Value => Volatile.Read(ref _value);

        public int Next() => Interlocked.Increment(ref _value);
    }

    /// <summary>Keeps every line the updater logs, so a test can check what was said at which level.</summary>
    private sealed class CapturingLogger : ILogger<MediaServerUpdater>
    {
        private readonly List<(LogLevel Level, string Message)> _lines = [];

        public List<(LogLevel Level, string Message)> Lines()
        {
            lock (_lines)
            {
                return [.. _lines];
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_lines)
            {
                _lines.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
