using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Wondarr.Core.Domain;
using Wondarr.Core.MusicVideos;
using Wondarr.Core.Organizer;
using Wondarr.Core.Persistence;
using Xunit;

namespace Wondarr.Core.Tests.MusicVideos;

/// <summary>A stop between putting a video in place and saving its row: the file never ends up with no row.</summary>
public sealed class MusicVideoPlacementRecoveryTests : IDisposable
{
    private const string VideoId = "u7K72X4eo_s";

    private readonly MusicVideoHarness _harness = new();

    private string Destination => _harness.Temp.Full("videos/Massive Attack/Massive Attack - Teardrop.mkv");

    public void Dispose() => _harness.Dispose();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_video_placed_before_its_row_was_saved_is_filed_later(bool atStartup)
    {
        await _harness.InitAsync();
        var song = await _harness.AddSongAsync("Teardrop");
        await _harness.AddRowAsync(song.Id, MusicVideoStatus.Queued);

        await using (var context = _harness.Database.CreateContext(_harness.Time, new StopBeforeSave()))
        {
            var act = () => _harness.Importer(context).ImportAsync(song.Id, VideoId, MusicVideoFoundBy.MusicBrainz, CancellationToken.None, "The Video");

            await act.Should().ThrowAsync<StoppedException>();
        }

        File.Exists(Destination).Should().BeTrue("the file was in place when the process stopped");

        if (atStartup)
        {
            await StartAsync();
        }
        else
        {
            await ImportAsync(song.Id);
            _harness.Downloader.Calls.Should().ContainSingle("the video is there, so it is not downloaded again");
        }

        await using var fresh = _harness.NewContext();
        var row = await fresh.MusicVideos.SingleAsync();
        row.Status.Should().Be(MusicVideoStatus.Present);
        row.Path.Should().Be(Destination);
        row.YouTubeVideoId.Should().Be(VideoId);
        row.VideoTitle.Should().Be("The Video");
        row.Height.Should().NotBeNull();
        row.FailureReason.Should().BeNull();
        row.Placing.Should().BeNull();
        (await fresh.History.CountAsync(item => item.EventType == HistoryEventType.MusicVideoImported)).Should().Be(1);
    }

    [Fact]
    public async Task A_cancel_after_the_new_video_is_in_place_still_files_it()
    {
        await _harness.InitAsync();
        var song = await _harness.AddSongAsync("Teardrop");
        var old = _harness.Temp.CreateFile("videos/Old/Teardrop.mkv", "old video");
        await _harness.AddRowAsync(song.Id, MusicVideoStatus.Present, "AAAAAAAAAAA", old, MusicVideoFoundBy.YouTubeSearch);
        using var stop = new CancellationTokenSource();
        _harness.Disk = new MusicVideoImporterTests.FailingPlaceDisk { Placed = stop.Cancel };

        await using (var context = _harness.NewContext())
        {
            await _harness.Importer(context).ImportAsync(song.Id, VideoId, MusicVideoFoundBy.Manual, stop.Token);
        }

        await using var fresh = _harness.NewContext();
        var row = await fresh.MusicVideos.SingleAsync();
        row.YouTubeVideoId.Should().Be(VideoId);
        row.Path.Should().Be(Destination);
        File.Exists(Destination).Should().BeTrue();
        File.Exists(old).Should().BeFalse("the old one is in the recycle bin");
    }

    [Fact]
    public async Task A_replacement_stopped_after_the_old_video_left_is_renamed_into_place_at_startup()
    {
        await _harness.InitAsync();
        var song = await _harness.AddSongAsync("Teardrop");
        _harness.Temp.CreateFile("videos/Massive Attack/Massive Attack - Teardrop.mkv" + MusicVideoImporter.StagingSuffix, "new video");
        await AddPlacingAsync(song.Id, replaces: Destination);

        await StartAsync();

        (await File.ReadAllTextAsync(Destination)).Should().Be("new video");
        await using var fresh = _harness.NewContext();
        var row = await fresh.MusicVideos.SingleAsync();
        row.YouTubeVideoId.Should().Be(VideoId);
        row.Placing.Should().BeNull();
    }

    [Fact]
    public async Task A_replacement_stopped_before_the_old_video_left_keeps_the_old_one()
    {
        await _harness.InitAsync();
        var song = await _harness.AddSongAsync("Teardrop");
        _harness.Temp.CreateFile("videos/Massive Attack/Massive Attack - Teardrop.mkv", "old video");
        _harness.Temp.CreateFile("videos/Massive Attack/Massive Attack - Teardrop.mkv" + MusicVideoImporter.StagingSuffix, "new video");
        await AddPlacingAsync(song.Id, replaces: Destination);

        await StartAsync();

        (await File.ReadAllTextAsync(Destination)).Should().Be("old video");
        File.Exists(Destination + MusicVideoImporter.StagingSuffix).Should().BeFalse();
        await using var fresh = _harness.NewContext();
        var row = await fresh.MusicVideos.SingleAsync();
        row.YouTubeVideoId.Should().Be("AAAAAAAAAAA");
        row.Placing.Should().BeNull();
    }

    [Fact]
    public async Task A_root_that_is_not_mounted_at_startup_keeps_the_question_open_and_the_scan_leaves_the_file_out()
    {
        await _harness.InitAsync();
        var song = await _harness.AddSongAsync("Teardrop");
        await AddPlacingAsync(song.Id, replaces: null);
        var marker = _harness.Temp.Full("videos/" + LibraryRoots.MarkerFileName);
        File.Delete(marker);

        await StartAsync();

        await using (var context = _harness.NewContext())
        {
            (await context.MusicVideos.SingleAsync()).Placing.Should().NotBeNull("an unmounted share says nothing about the file");
        }

        new LibraryRoots(new DiskOperations()).Mark(_harness.VideoRoot);
        _harness.Temp.CreateFile("videos/Massive Attack/Massive Attack - Teardrop.mkv", "new video");

        await _harness.ScanAndIdentifyAsync(new ScanProbe());

        (await _harness.FilesAsync()).Should().BeEmpty("it is Wondarr's own, not the user's");

        await StartAsync();

        await using var fresh = _harness.NewContext();
        (await fresh.MusicVideos.SingleAsync()).Path.Should().Be(Destination);
    }

    private async Task ImportAsync(long songId)
    {
        await using var context = _harness.NewContext();
        await _harness.Importer(context).ImportAsync(songId, VideoId, MusicVideoFoundBy.MusicBrainz, CancellationToken.None);
    }

    /// <summary>What the startup service does, over the harness's database.</summary>
    private async Task StartAsync()
    {
        await using var services = new ServiceCollection()
            .AddScoped(_ => _harness.NewContext())
            .AddScoped(provider => _harness.Recovery(provider.GetRequiredService<WondarrDbContext>()))
            .BuildServiceProvider();

        await new MusicVideoStartupReclaim(
            services.GetRequiredService<IServiceScopeFactory>(),
            _harness.Time,
            NullLogger<MusicVideoStartupReclaim>.Instance).StartAsync(CancellationToken.None);
    }

    /// <summary>A row as a stop leaves it: a filed video being replaced, or a first download.</summary>
    private async Task AddPlacingAsync(long songId, string? replaces)
    {
        await _harness.AddRowAsync(
            songId,
            replaces is null ? MusicVideoStatus.Downloading : MusicVideoStatus.Present,
            replaces is null ? VideoId : "AAAAAAAAAAA",
            replaces);

        var placing = new MusicVideoPlacing(
            Destination, _harness.VideoRoot, VideoId, MusicVideoFoundBy.Manual, null, 1920, 1080, "h264", "opus", 14, 330_000, replaces);

        await using var context = _harness.NewContext();
        await context.MusicVideos.ExecuteUpdateAsync(set => set.SetProperty(video => video.Placing, placing.Write()));
    }

    private sealed class StoppedException : Exception;

    /// <summary>The process stops at the save that would have filed the video.</summary>
    private sealed class StopBeforeSave : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default) =>
            throw new StoppedException();
    }
}
