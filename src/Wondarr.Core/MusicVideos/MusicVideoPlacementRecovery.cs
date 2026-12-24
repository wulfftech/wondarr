using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wondarr.Core.Domain;
using Wondarr.Core.Importing;
using Wondarr.Core.Organizer;
using Wondarr.Core.Persistence;

namespace Wondarr.Core.MusicVideos;

/// <summary>
/// A video that is about to be put in place, kept on its row (<see cref="MusicVideo.Placing"/>) until the row says it is
/// filed, so a stop between the two never leaves a file nobody knows.
/// </summary>
/// <param name="Path">Where the video goes.</param>
/// <param name="Root">The root it goes under, whose marker says whether the disk can be believed.</param>
/// <param name="YouTubeVideoId">The video.</param>
/// <param name="FoundBy">How it was found.</param>
/// <param name="VideoTitle">Its title, or <see langword="null"/>.</param>
/// <param name="Width">The picture width.</param>
/// <param name="Height">The picture height.</param>
/// <param name="VideoCodec">The video codec.</param>
/// <param name="AudioCodec">The audio codec.</param>
/// <param name="SizeBytes">The file size, or <see langword="null"/>.</param>
/// <param name="DurationMs">The length, or <see langword="null"/>.</param>
/// <param name="Replaces">The path of the filed video it takes the place of, or <see langword="null"/>.</param>
internal sealed record MusicVideoPlacing(
    string Path,
    string Root,
    string YouTubeVideoId,
    MusicVideoFoundBy FoundBy,
    string? VideoTitle,
    int? Width,
    int? Height,
    string? VideoCodec,
    string? AudioCodec,
    long? SizeBytes,
    int? DurationMs,
    string? Replaces)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Whether the old video lies at the very path the new one takes, so it has to leave first.</summary>
    public bool SamePlace => Replaces is not null && PathRules.AreEqual(Replaces, Path);

    /// <summary>The stored form.</summary>
    public string Write() => JsonSerializer.Serialize(this, Json);

    /// <summary>Reads the stored form; a value that cannot be read is <see langword="null"/>.</summary>
    /// <param name="json">The stored JSON.</param>
    public static MusicVideoPlacing? Read(string? json)
    {
        try
        {
            return json is null ? null : JsonSerializer.Deserialize<MusicVideoPlacing>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes the placed video onto its row, settles the found file it replaced, drops a row a scan made for the new file
    /// and adds the history event. Nothing is saved.
    /// </summary>
    /// <param name="database">The database.</param>
    /// <param name="row">The song's row, tracked.</param>
    /// <param name="replacedFound">The path of the found file the video replaced, or <see langword="null"/>.</param>
    /// <param name="oldRecycled">Whether the replaced video is in the recycle bin.</param>
    /// <param name="recycledPaths">Where the replaced files are now.</param>
    public async Task ApplyAsync(WondarrDbContext database, MusicVideo row, string? replacedFound, bool oldRecycled, IReadOnlyList<string> recycledPaths)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(row);

        // The title belongs to the video: a different video drops the old title, the same one keeps it.
        row.VideoTitle = VideoTitle ?? (string.Equals(row.YouTubeVideoId, YouTubeVideoId, StringComparison.Ordinal) ? row.VideoTitle : null);
        row.Status = MusicVideoStatus.Present;
        row.YouTubeVideoId = YouTubeVideoId;
        row.FoundBy = FoundBy;
        row.Path = Path;
        row.Width = Width;
        row.Height = Height;
        row.VideoCodec = VideoCodec;
        row.AudioCodec = AudioCodec;
        row.SizeBytes = SizeBytes;
        row.DurationMs = DurationMs;
        row.FailureReason = null;
        row.ReplaceFailureReason = null;
        row.ReplaceFailedAt = null;
        row.BestAvailableHeight = null;
        row.BestAvailableCheckedAt = null;
        row.Placing = null;

        // A found file that this download replaced is not the song's any more. It is in the recycle bin, so its row is
        // deleted; one that could not be recycled stays where it lay, for the person to
        // match again. A row a scan may have made for the file just filed has no business being there.
        if (replacedFound is not null && !PathRules.AreEqual(replacedFound, Path))
        {
            var oldFile = await database.MusicVideoFiles
                .FirstOrDefaultAsync(file => file.Path == replacedFound, CancellationToken.None)
                .ConfigureAwait(false);

            if (oldFile is not null && oldRecycled)
            {
                // The file is in the recycle bin: its row goes, so a copy the person restores is seen fresh by the next scan.
                database.MusicVideoFiles.Remove(oldFile);
            }
            else if (oldFile is not null)
            {
                oldFile.SongId = null;
                oldFile.State = MusicVideoFileState.Ambiguous;
                oldFile.Candidates = MusicVideoFileRules.Write([new MusicVideoFileCandidate(row.SongId, 1, MusicVideoFileRules.SongHasVideo)]);
            }
        }

        var racing = await database.MusicVideoFiles
            .Where(file => EF.Functions.Collate(file.Path, "NOCASE") == Path)
            .ToListAsync(CancellationToken.None)
            .ConfigureAwait(false);
        database.MusicVideoFiles.RemoveRange(racing);

        database.History.Add(new HistoryItem
        {
            SongId = row.SongId,
            EventType = HistoryEventType.MusicVideoImported,
            Data = JsonSerializer.Serialize(new ImportedHistoryData(YouTubeVideoId, FoundBy.ToString(), Path, recycledPaths), Json),
        });
    }

    private sealed record ImportedHistoryData(string YouTubeVideoId, string FoundBy, string Path, IReadOnlyList<string> RecycledPaths);
}

/// <summary>
/// Finishes the videos that were put in place, or were about to be, when the last process stopped. Every row is settled in a
/// database scope of its own and one at a time, so it can be called from any other work on the same song.
/// </summary>
public sealed partial class MusicVideoPlacementRecovery : IDisposable
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IDiskOperations _disk;
    private readonly ILibraryRoots _roots;
    private readonly IOptionsMonitor<ImportOptions> _importOptions;
    private readonly ILogger<MusicVideoPlacementRecovery> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Initialises a new instance of the <see cref="MusicVideoPlacementRecovery"/> class.</summary>
    /// <param name="scopes">Gives each row its own database and <see cref="IMusicVideoService"/>.</param>
    /// <param name="disk">Tells what is in place, and renames a staged video.</param>
    /// <param name="roots">Tells whether the root is mounted.</param>
    /// <param name="importOptions">The import settings, for the file mode.</param>
    /// <param name="logger">Logs what was finished.</param>
    public MusicVideoPlacementRecovery(
        IServiceScopeFactory scopes,
        IDiskOperations disk,
        ILibraryRoots roots,
        IOptionsMonitor<ImportOptions> importOptions,
        ILogger<MusicVideoPlacementRecovery> logger)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(disk);
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(importOptions);
        ArgumentNullException.ThrowIfNull(logger);

        _scopes = scopes;
        _disk = disk;
        _roots = roots;
        _importOptions = importOptions;
        _logger = logger;
    }

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();

    /// <summary>Settles every row with an unfinished placement that no queued or running download owns.</summary>
    /// <param name="cancellationToken">Cancels the work between rows.</param>
    public async Task RecoverAllAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<WondarrDbContext>();

        var songIds = await database.MusicVideos
            .AsNoTracking()
            .Where(video => video.Placing != null)
            .Select(video => video.SongId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var songId in songIds)
        {
            await RecoverAsync(songId, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Settles one song's unfinished placement: the row gets the video that is in place, or forgets a placement that never
    /// happened. A root that is not ready, or a disk that fails, says nothing about the file, so the placement is kept for
    /// the next time. A song with a download on its way is left to that download.
    /// </summary>
    /// <param name="songId">The song.</param>
    /// <param name="cancellationToken">Cancels the work until a file is known to be in place.</param>
    /// <param name="isDownload">Whether the caller is the song's download itself.</param>
    /// <returns>The id of the video that is filed now, or <see langword="null"/> when none was finished.</returns>
    public async Task<string?> RecoverAsync(long songId, CancellationToken cancellationToken, bool isDownload = false)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await using var scope = _scopes.CreateAsyncScope();

            return await SettleAsync(scope.ServiceProvider, songId, isDownload, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or MusicVideoTimeoutException or DbUpdateException)
        {
            LogLeft(_logger, songId, exception);

            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string?> SettleAsync(IServiceProvider services, long songId, bool isDownload, CancellationToken cancellationToken)
    {
        var database = services.GetRequiredService<WondarrDbContext>();
        var row = await database.MusicVideos
            .FirstOrDefaultAsync(video => video.SongId == songId && video.Placing != null, cancellationToken)
            .ConfigureAwait(false);

        // Asked under the gate: a download that starts later waits there before it files anything.
        if (row is null || (!isDownload && await ActiveDownloads.ExistsAsync(database, songId, cancellationToken).ConfigureAwait(false)))
        {
            return null;
        }

        var placing = MusicVideoPlacing.Read(row.Placing);

        if (placing is not null && await _roots.CheckAsync(placing.Root, cancellationToken).ConfigureAwait(false) != LibraryRootStatus.Ready)
        {
            return null;
        }

        var finished = placing is not null
            && await MusicVideoDisk.RunAsync(() => IsInPlace(placing), cancellationToken).ConfigureAwait(false);

        if (finished)
        {
            ApplyPermissions(songId, placing!.Path);

            var (recycled, oldRecycled) = await RecycleReplacedAsync(services.GetRequiredService<IMusicVideoService>(), row, placing).ConfigureAwait(false);
            var replacedFound = row is { Status: MusicVideoStatus.Present, FoundBy: MusicVideoFoundBy.Existing } ? row.Path : null;

            await placing.ApplyAsync(database, row, replacedFound, oldRecycled, recycled).ConfigureAwait(false);
        }
        else
        {
            row.Placing = null;
        }

        await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);

        if (!finished)
        {
            return null;
        }

        LogFinished(_logger, placing!.YouTubeVideoId, songId, placing.Path);

        return placing.YouTubeVideoId;
    }

    /// <summary>
    /// Whether the new video is at its place. One that takes its predecessor's name is staged beside it first: a staged
    /// file next to a video means the old one never left, and a staged file alone only lacks the rename.
    /// </summary>
    private bool IsInPlace(MusicVideoPlacing placing)
    {
        var staged = placing.Path + MusicVideoImporter.StagingSuffix;

        if (placing.SamePlace && _disk.FileExists(staged))
        {
            if (_disk.FileExists(placing.Path))
            {
                _disk.DeleteFile(staged);

                return false;
            }

            _disk.MoveFile(staged, placing.Path);

            return true;
        }

        return _disk.FileExists(placing.Path);
    }

    private void ApplyPermissions(long songId, string path)
    {
        try
        {
            PlacementPermissions.Apply(_disk, _importOptions.CurrentValue, [path], []);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogPermissionsFailed(_logger, songId, exception);
        }
    }

    private async Task<(IReadOnlyList<string> Recycled, bool OldRecycled)> RecycleReplacedAsync(
        IMusicVideoService videos,
        MusicVideo row,
        MusicVideoPlacing placing)
    {
        try
        {
            // One that has left already took its sidecars along; what carries its name now belongs to the new video.
            if (placing.Replaces is not { } replaced
                || placing.SamePlace
                || !await MusicVideoDisk.RunAsync(() => _disk.FileExists(replaced), CancellationToken.None).ConfigureAwait(false))
            {
                return ([], placing.Replaces is not null);
            }

            var old = new MusicVideo { SongId = row.SongId, Path = replaced, FoundBy = row.FoundBy };

            return (await videos.RecycleFilesAsync(old, CancellationToken.None, placing.Path).ConfigureAwait(false), true);
        }
        catch (Exception exception) when (exception is MusicVideoInReferenceLibraryException
            or MusicVideoPathException
            or MusicVideoFileException
            or MusicVideoTimeoutException)
        {
            // The new video is in place; the old one stays where it was, and the log says so.
            LogOldVideoLeft(_logger, row.SongId, placing.Replaces!, exception);

            return ([], false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The music video {YouTubeVideoId} of song {SongId} was in place at {Path} when the last run stopped; its row is finished")]
    private static partial void LogFinished(ILogger logger, string youTubeVideoId, long songId, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The unfinished music video of song {SongId} could not be settled and is tried again later")]
    private static partial void LogLeft(ILogger logger, long songId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The permissions of the music video of song {SongId} could not be set")]
    private static partial void LogPermissionsFailed(ILogger logger, long songId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The new music video of song {SongId} is in place, but the old one at {Path} could not be recycled and stays where it is")]
    private static partial void LogOldVideoLeft(ILogger logger, long songId, string path, Exception exception);
}
