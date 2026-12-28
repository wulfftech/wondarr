using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Wondarr.Core.Domain;
using Wondarr.Core.History;
using Wondarr.Core.Importing;
using Wondarr.Core.Media;
using Wondarr.Core.Organizer;
using Wondarr.Core.Persistence;
using Wondarr.Core.Sources;
using Wondarr.Core.Tests.Support;
using Xunit;

namespace Wondarr.Core.Tests.Importing;

/// <summary>
/// The process is killed after the import moved its file into the library and before the song's row was
/// saved. The next process has to record that file, not import the song a second time.
/// </summary>
public class ImportStoppedAfterPlacingTests
{
    private const string LosslessToMp3 = """{"version":2,"lossless":{"codec":"mp3","mode":"cbr","bitrateKbps":320}}""";

    [Fact]
    public async Task A_converted_file_is_recorded_and_not_converted_again()
    {
        await using var host = await ImportTestHost.CreateAsync();
        await host.SetLibraryOutputPolicyAsync(LosslessToMp3);
        var seed = await host.SeedAsync();
        host.Probe.OnProbe = path =>
        {
            host.Probe.Result = new MediaProbeResult(true, path.EndsWith(".mp3", StringComparison.Ordinal) ? Mp3() : FakeMediaProbe.Flac(), null);

            return Task.CompletedTask;
        };

        var landed = await StopAfterPlacingAsync(host, seed);
        File.Exists(seed.DownloadPath).Should().BeTrue("a conversion leaves the original until the import is recorded");

        await StartAgainAsync(host);

        var (item, file) = await ReadAsync(host, seed);
        item.State.Should().Be(QueueItemState.Imported);
        PathRules.AreEqual(file!.Path, landed).Should().BeTrue();
        file.Codec.Should().Be("mp3");
        file.QualityId.Should().Be(MeasuredQuality.FromMediaInfo(FakeMediaProbe.Flac()), "it is ranked as the FLAC that was downloaded");
        host.Transcoder.Requests.Should().ContainSingle();
        host.Placer.Requests.Should().ContainSingle();
        Directory.Exists(Path.GetDirectoryName(seed.DownloadPath)).Should().BeFalse("the original goes once its file is recorded");
    }

    [Fact]
    public async Task The_torrent_the_landed_file_came_from_is_marked_as_imported()
    {
        const string hash = "0123456789abcdef0123456789abcdef01234567";
        await using var host = await ImportTestHost.CreateAsync();
        var seed = await host.SeedAsync(options => options.SourceType = SourceTypes.Torznab);
        var client = new DownloadClient { Name = "qBittorrent", Type = "qbittorrent" };
        host.Context.DownloadClients.Add(client);
        await host.Context.SaveChangesAsync();
        host.Context.AddedTorrents.Add(new AddedTorrent { DownloadClientId = client.Id, InfoHash = hash, Imported = false });
        await host.Context.SaveChangesAsync();
        await host.Context.QueueItems
            .Where(entry => entry.Id == seed.QueueItemId)
            .ExecuteUpdateAsync(update => update.SetProperty(entry => entry.Handle, $$"""{"clientId":{{client.Id}},"infoHash":"{{hash}}"}"""));
        host.Context.ChangeTracker.Clear();
        await StopAfterPlacingAsync(host, seed);

        await StartAgainAsync(host);

        (await ReadAsync(host, seed)).Item.State.Should().Be(QueueItemState.Imported);
        await using var context = host.Database.CreateContext(host.Time);
        (await context.AddedTorrents.SingleAsync()).Imported.Should().BeTrue();
    }

    [Fact]
    public async Task A_converted_file_waits_until_its_original_can_be_measured()
    {
        await using var host = await ImportTestHost.CreateAsync();
        await host.SetLibraryOutputPolicyAsync(LosslessToMp3);
        var seed = await host.SeedAsync();
        var slow = false;
        host.Probe.OnProbe = path =>
        {
            host.Probe.Result = path.EndsWith(".mp3", StringComparison.Ordinal) ? new MediaProbeResult(true, Mp3(), null)
                : slow ? new MediaProbeResult(false, null, "ffprobe timed out", TimedOut: true)
                : new MediaProbeResult(true, FakeMediaProbe.Flac(), null);

            return Task.CompletedTask;
        };
        await StopAfterPlacingAsync(host, seed);

        slow = true;
        using var tracker = await StartAgainAsync(host);

        var (waiting, _) = await ReadAsync(host, seed);
        waiting.State.Should().Be(QueueItemState.Completed);
        File.Exists(seed.DownloadPath).Should().BeTrue();

        slow = false;
        host.Time.Advance(TimeSpan.FromMinutes(16));
        await tracker.RunCycleAsync(CancellationToken.None);

        var (item, file) = await ReadAsync(host, seed);
        item.State.Should().Be(QueueItemState.Imported);
        file!.QualityId.Should().Be(MeasuredQuality.FromMediaInfo(FakeMediaProbe.Flac()));
        host.Transcoder.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task A_file_placed_in_the_folder_of_the_albums_other_songs_is_found()
    {
        await using var host = await ImportTestHost.CreateAsync();

        // The folder says 2013; the new song's own context says 2014, which the import corrects in memory.
        await host.SeedAsync(options =>
        {
            options.Title = "Instant Crush";
            options.ArtistName = "Julian Casablancas";
            options.MbArtistId = null;
            options.AlbumKey = "ram";
            options.TrackNo = 5;
            options.CurrentFilePath = Path.Combine(host.LibraryRoot, "05.mp3");
            options.State = QueueItemState.Imported;
        });
        var seed = await host.SeedAsync(options =>
        {
            options.AlbumKey = "ram";
            options.Date = "2014-01-01";
        });

        var landed = await StopAfterPlacingAsync(host, seed);
        landed.Should().Contain("(2013)");

        await StartAgainAsync(host);

        var (item, file) = await ReadAsync(host, seed);
        item.State.Should().Be(QueueItemState.Imported);
        PathRules.AreEqual(file!.Path, landed).Should().BeTrue();

        await using var context = host.Database.CreateContext(host.Time);
        (await context.AlbumContexts.SingleAsync(album => album.SongId == seed.SongId)).Date
            .Should().Be("2013-05-17", "the correction the stopped import made is saved with the file it named");
    }

    [Fact]
    public async Task A_library_that_is_mounted_late_is_waited_for()
    {
        await using var host = await ImportTestHost.CreateAsync();
        var seed = await host.SeedAsync();
        var landed = await StopAfterPlacingAsync(host, seed);

        // The host has restarted and the share is not there yet.
        var unmounted = host.LibraryRoot + "-unmounted";
        Directory.Move(host.LibraryRoot, unmounted);

        using var tracker = await StartAgainAsync(host);

        var (waiting, _) = await ReadAsync(host, seed);
        waiting.State.Should().Be(QueueItemState.Completed);
        waiting.NextCheckAt.Should().NotBeNull();
        host.Search.Grabs.Should().BeEmpty("the song has its file; it must not be downloaded again");

        Directory.Move(unmounted, host.LibraryRoot);
        host.Time.Advance(TimeSpan.FromMinutes(6));
        await tracker.RunCycleAsync(CancellationToken.None);

        var (item, file) = await ReadAsync(host, seed);
        item.State.Should().Be(QueueItemState.Imported);
        PathRules.AreEqual(file!.Path, landed).Should().BeTrue();
        host.Placer.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task A_file_that_was_not_moved_yet_is_imported_as_usual()
    {
        await using var host = await ImportTestHost.CreateAsync();
        var seed = await host.SeedAsync();
        host.Placer.OnPlaceAsync = _ => throw new OperationCanceledException();
        await FluentActions
            .Awaiting(() => host.Import.ImportAsync(seed.QueueItemId, CancellationToken.None))
            .Should().ThrowAsync<OperationCanceledException>();
        host.Placer.OnPlaceAsync = null;

        await StartAgainAsync(host);

        var (item, file) = await ReadAsync(host, seed);
        item.State.Should().Be(QueueItemState.Imported);
        file.Should().NotBeNull();
        host.Placer.Requests.Should().HaveCount(2);
    }

    private static MediaInfo Mp3() => new("mp3", "mp3", 320, 44_100, null, 2, 369_000, false, 5_000_000);

    /// <summary>Runs the import up to the moment its file is in the library, and stops it there.</summary>
    /// <returns>Where the file landed.</returns>
    private static async Task<string> StopAfterPlacingAsync(ImportTestHost host, ImportSeed seed)
    {
        var landed = string.Empty;

        host.Placer.OnPlaceAsync = request =>
        {
            landed = Path.GetFullPath(FakeFilePlacer.TargetOf(request));
            Directory.CreateDirectory(Path.GetDirectoryName(landed)!);
            File.Move(request.SourcePath, landed);
            File.SetLastWriteTimeUtc(landed, host.Time.GetUtcNow().UtcDateTime);

            throw new OperationCanceledException();
        };

        await FluentActions
            .Awaiting(() => host.Import.ImportAsync(seed.QueueItemId, CancellationToken.None))
            .Should().ThrowAsync<OperationCanceledException>();

        host.Placer.OnPlaceAsync = null;
        (await ReadAsync(host, seed)).Item.State.Should().Be(QueueItemState.Importing);

        return landed;
    }

    /// <summary>What the next process does with the queue: the restart check, then one poll.</summary>
    private static async Task<QueueTracker> StartAgainAsync(ImportTestHost host)
    {
        var tracker = host.NextProcess();
        await tracker.RecoverAsync(CancellationToken.None);
        await tracker.RunCycleAsync(CancellationToken.None);

        return tracker;
    }

    private static async Task<(QueueItem Item, SongFile? File)> ReadAsync(ImportTestHost host, ImportSeed seed)
    {
        await using var context = host.Database.CreateContext(host.Time);

        return (
            await context.QueueItems.AsNoTracking().SingleAsync(entry => entry.Id == seed.QueueItemId),
            await context.SongFiles.AsNoTracking().SingleOrDefaultAsync(entry => entry.SongId == seed.SongId));
    }
}
