using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wondarr.Core.Domain;
using Wondarr.Core.Jobs;
using Wondarr.Core.Organizer;
using Wondarr.Core.Persistence;

namespace Wondarr.Core.MusicVideos;

/// <summary>What a song list shows of a song's music video.</summary>
/// <param name="Status">Where the video stands.</param>
/// <param name="Height">The picture height in pixels, or <see langword="null"/> when unknown.</param>
/// <param name="FailureReason">Why the video failed, or <see langword="null"/>.</param>
/// <param name="UpdatedAt">The UTC instant the row last changed, so a list can tell a download that is on its way from one that was left behind.</param>
public sealed record MusicVideoState(MusicVideoStatus Status, int? Height, string? FailureReason, DateTime UpdatedAt);

/// <summary>Where a replacement of a filed video stands.</summary>
public enum MusicVideoPendingStatus
{
    /// <summary>The download command is queued and has not started.</summary>
    Queued,

    /// <summary>The download command is running.</summary>
    Downloading,
}

/// <summary>A download that will replace (or re-download) a song's filed video.</summary>
/// <param name="YouTubeVideoId">The video being downloaded.</param>
/// <param name="VideoTitle">Its title, or <see langword="null"/> when the command was queued without one.</param>
/// <param name="Status">Whether the command is queued or running.</param>
public sealed record MusicVideoPendingReplacement(string YouTubeVideoId, string? VideoTitle, MusicVideoPendingStatus Status);

/// <summary>What removing a song's music video did.</summary>
/// <param name="Path">Where the video file was, or <see langword="null"/> when the row had no file yet.</param>
/// <param name="RecycledPaths">Where the video and its sidecars are now, in the recycle bin.</param>
/// <param name="Blocklisted">Whether the YouTube video is now blocklisted for the song.</param>
public sealed record MusicVideoRemoval(string? Path, IReadOnlyList<string> RecycledPaths, bool Blocklisted);

/// <summary>
/// The video file lies inside a reference library: Wondarr never moves or deletes anything there, so the video
/// is left where it is.
/// </summary>
public sealed class MusicVideoInReferenceLibraryException : Exception
{
    /// <summary>Initialises a new instance of the <see cref="MusicVideoInReferenceLibraryException"/> class.</summary>
    public MusicVideoInReferenceLibraryException()
        : base("The video file is inside a reference library, which Wondarr never writes into, so it was left where it is.")
    {
    }
}

/// <summary>
/// The path a row holds is not one Wondarr may act on: it is outside the music video folder (or, under
/// <c>beside_track</c>, outside every library), or it is a song's audio file. Nothing was touched.
/// </summary>
public sealed class MusicVideoPathException : Exception
{
    /// <summary>Initialises a new instance of the <see cref="MusicVideoPathException"/> class.</summary>
    public MusicVideoPathException()
        : base("The video's path is outside the music video folder")
    {
    }
}

/// <summary>A download for the song is queued or running, so its video cannot be removed yet; the download would put it back.</summary>
public sealed class MusicVideoDownloadInProgressException : Exception
{
    /// <summary>Initialises a new instance of the <see cref="MusicVideoDownloadInProgressException"/> class.</summary>
    public MusicVideoDownloadInProgressException()
        : base("A download is in progress")
    {
    }
}

/// <summary>A file could not be moved into the recycle bin; the files already moved were put back.</summary>
public sealed class MusicVideoFileException : Exception
{
    /// <summary>Initialises a new instance of the <see cref="MusicVideoFileException"/> class.</summary>
    /// <param name="path">The file that could not be moved.</param>
    /// <param name="busy">Whether the file is busy or locked (an I/O or permission failure).</param>
    /// <param name="innerException">What failed.</param>
    public MusicVideoFileException(string path, bool busy, Exception innerException)
        : base($"The file '{path}' could not be moved to the recycle bin: {innerException?.Message}", innerException)
    {
        Path = path;
        Busy = busy;
    }

    /// <summary>Gets the file that could not be moved.</summary>
    public string Path { get; }

    /// <summary>Gets a value indicating whether the file is busy or locked.</summary>
    public bool Busy { get; }
}

/// <summary>Reads and removes the music video of a song.</summary>
public interface IMusicVideoService
{
    /// <summary>The song's music video row.</summary>
    /// <param name="songId">The song.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The row, or <see langword="null"/> when the song has none.</returns>
    Task<MusicVideo?> GetAsync(long songId, CancellationToken cancellationToken);

    /// <summary>
    /// The download that is on its way to replace the song's filed video: a queued or running <c>MusicVideoDownload</c>
    /// command for the song while its row is <see cref="MusicVideoStatus.Present"/>.
    /// </summary>
    /// <param name="songId">The song.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The pending replacement, or <see langword="null"/> when there is none.</returns>
    Task<MusicVideoPendingReplacement?> GetPendingReplacementAsync(long songId, CancellationToken cancellationToken);

    /// <summary>
    /// The video state of every song of a page, in one query. <see langword="null"/> while music videos are
    /// turned off, so a song list shows no video column at all; a song without a video is absent from the result.
    /// </summary>
    /// <param name="songIds">The songs of the page.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    Task<IReadOnlyDictionary<long, MusicVideoState>?> GetStatesAsync(
        IReadOnlyCollection<long> songIds,
        CancellationToken cancellationToken);

    /// <summary>
    /// Moves the video file and its <c>.nfo</c> and thumbnail sidecars to the recycle bin, optionally blocklists
    /// the YouTube video for the song, deletes the row and writes a history event. If a move fails, the files
    /// already moved are put back and nothing else changes.
    /// </summary>
    /// <param name="songId">The song.</param>
    /// <param name="blocklist">Whether the YouTube video is blocklisted for the song.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <returns>What was done, or <see langword="null"/> when the song has no video.</returns>
    /// <exception cref="MusicVideoDownloadInProgressException">A download for the song is queued or running.</exception>
    /// <exception cref="MusicVideoInReferenceLibraryException">The file is inside a reference library.</exception>
    /// <exception cref="MusicVideoPathException">The row's path is not one Wondarr may act on.</exception>
    /// <exception cref="MusicVideoFileException">A file could not be moved.</exception>
    /// <exception cref="MusicVideoTimeoutException">The disk did not answer in time.</exception>
    Task<MusicVideoRemoval?> DeleteAsync(long songId, bool blocklist, CancellationToken cancellationToken);

    /// <summary>
    /// Moves the video file and its sidecars to the recycle bin and leaves the row alone: a replaced video's
    /// old files go this way. If a move fails, the files already moved are put back.
    /// </summary>
    /// <param name="video">The row whose files are recycled.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <param name="replacedBy">The new video that takes this one's place, whose name does not keep the old sidecars.</param>
    /// <returns>Where the files are now; empty when the row has no file.</returns>
    /// <exception cref="MusicVideoInReferenceLibraryException">The file is inside a reference library.</exception>
    /// <exception cref="MusicVideoPathException">The row's path is not one Wondarr may act on.</exception>
    /// <exception cref="MusicVideoFileException">A file could not be moved.</exception>
    /// <exception cref="MusicVideoTimeoutException">The disk did not answer in time.</exception>
    Task<IReadOnlyList<string>> RecycleFilesAsync(MusicVideo video, CancellationToken cancellationToken, string? replacedBy = null);

    /// <summary>The same as <see cref="RecycleFilesAsync"/>, but says where each file was, so a caller can put them back.</summary>
    /// <param name="video">The row whose files are recycled.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <param name="replacedBy">The new video that takes this one's place, whose name does not keep the old sidecars.</param>
    /// <returns>Each file's original path and where it is now; empty when the row has no file.</returns>
    /// <exception cref="MusicVideoInReferenceLibraryException">The file is inside a reference library.</exception>
    /// <exception cref="MusicVideoPathException">The row's path is not one Wondarr may act on.</exception>
    /// <exception cref="MusicVideoFileException">A file could not be moved.</exception>
    /// <exception cref="MusicVideoTimeoutException">The disk did not answer in time.</exception>
    Task<IReadOnlyList<(string Original, string Recycled)>> RecycleFilesDetailedAsync(
        MusicVideo video,
        CancellationToken cancellationToken,
        string? replacedBy = null);

    /// <summary>
    /// Why a found video (<see cref="MusicVideoFoundBy.Existing"/>) may not be replaced: it goes to the recycle bin when
    /// its replacement is filed, so without a usable bin nothing is downloaded. <see langword="null"/> for a video that
    /// may be replaced, a downloaded one included.
    /// </summary>
    /// <param name="video">The row that would be replaced.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    Task<string?> ReplaceRefusalAsync(MusicVideo video, CancellationToken cancellationToken);

    /// <summary>Clears the note that a replacement failed, which the person has read.</summary>
    /// <param name="songId">The song.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <returns>Whether there was a note to clear.</returns>
    Task<bool> DismissReplaceFailureAsync(long songId, CancellationToken cancellationToken);

    /// <summary>
    /// Recycles the video files of songs that are about to be deleted, before the cascade removes their rows.
    /// A video that may not or cannot be moved (inside a reference library, outside the folders Wondarr writes
    /// to, busy, on a silent disk) is left where it is and logged, and never stops the song's deletion.
    /// </summary>
    /// <param name="songIds">The songs that are being deleted.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    Task RecycleForDeletedSongsAsync(IReadOnlyCollection<long> songIds, CancellationToken cancellationToken);
}

/// <inheritdoc />
public sealed partial class MusicVideoService : IMusicVideoService
{
    /// <summary>The blocklist reason and the history message of a removed video.</summary>
    internal const string Reason = "Removed as the wrong video";

    /// <summary>
    /// What may sit beside a video and belongs to it: the Kodi/Jellyfin <c>.nfo</c> and the thumbnail, named
    /// as the video without its extension plus one of these.
    /// </summary>
    internal static readonly string[] SidecarSuffixes = [".nfo", ".jpg", ".jpeg", ".png", ".webp", "-thumb.jpg"];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly WondarrDbContext _database;
    private readonly IOptionsMonitor<MusicVideoOptions> _options;
    private readonly IRecycleBin _recycleBin;
    private readonly IDiskOperations _disk;
    private readonly ILogger<MusicVideoService> _logger;
    private readonly TimeProvider _time;
    private readonly MusicVideoPlacementRecovery? _placements;

    /// <summary>Initialises a new instance of the <see cref="MusicVideoService"/> class.</summary>
    /// <param name="database">The database.</param>
    /// <param name="options">The <c>music_videos</c> settings.</param>
    /// <param name="recycleBin">Where the files go, the same bin Remove file uses.</param>
    /// <param name="disk">Tells which files exist, and puts a file back when a later one fails.</param>
    /// <param name="logger">Logs each removal.</param>
    /// <param name="time">The clock a changed row's <c>updated_at</c> is read from; the system clock when absent.</param>
    /// <param name="placements">Finishes a video a stop left unfinished before it is removed; none leaves it.</param>
    public MusicVideoService(
        WondarrDbContext database,
        IOptionsMonitor<MusicVideoOptions> options,
        IRecycleBin recycleBin,
        IDiskOperations disk,
        ILogger<MusicVideoService> logger,
        TimeProvider? time = null,
        MusicVideoPlacementRecovery? placements = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(recycleBin);
        ArgumentNullException.ThrowIfNull(disk);
        ArgumentNullException.ThrowIfNull(logger);

        _database = database;
        _options = options;
        _recycleBin = recycleBin;
        _disk = disk;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _placements = placements;
    }

    /// <inheritdoc />
    public Task<MusicVideo?> GetAsync(long songId, CancellationToken cancellationToken) =>
        _database.MusicVideos
            .AsNoTracking()
            .FirstOrDefaultAsync(video => video.SongId == songId, cancellationToken);

    /// <inheritdoc />
    public async Task<MusicVideoPendingReplacement?> GetPendingReplacementAsync(long songId, CancellationToken cancellationToken)
    {
        var present = await _database.MusicVideos
            .AsNoTracking()
            .AnyAsync(video => video.SongId == songId && video.Status == MusicVideoStatus.Present, cancellationToken)
            .ConfigureAwait(false);

        if (!present)
        {
            return null;
        }

        var active = (await ActiveDownloads.ListAsync(_database, cancellationToken).ConfigureAwait(false))
            .Where(download => download.Body.SongId == songId)
            .OrderBy(download => download.Status == CommandStatus.Started ? 0 : 1)
            .ThenBy(download => download.CommandId)
            .FirstOrDefault();

        return active is null
            ? null
            : new MusicVideoPendingReplacement(
                active.Body.YouTubeVideoId,
                active.Body.VideoTitle,
                active.Status == CommandStatus.Started ? MusicVideoPendingStatus.Downloading : MusicVideoPendingStatus.Queued);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, MusicVideoState>?> GetStatesAsync(
        IReadOnlyCollection<long> songIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(songIds);

        if (!_options.CurrentValue.Enabled)
        {
            return null;
        }

        if (songIds.Count == 0)
        {
            return new Dictionary<long, MusicVideoState>();
        }

        var rows = await _database.MusicVideos
            .AsNoTracking()
            .Where(video => songIds.Contains(video.SongId))
            .Select(video => new { video.SongId, video.Status, video.Height, video.FailureReason, video.UpdatedAt })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows.ToDictionary(row => row.SongId, row => new MusicVideoState(row.Status, row.Height, row.FailureReason, row.UpdatedAt));
    }

    /// <inheritdoc />
    public async Task<MusicVideoRemoval?> DeleteAsync(long songId, bool blocklist, CancellationToken cancellationToken)
    {
        if (!await _database.MusicVideos.AnyAsync(row => row.SongId == songId, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        // A download that is on its way (a replacement included) would write the file and the row again; it has to
        // finish or fail first. A row left Queued or Downloading by a crash has no command behind it and is removable.
        if (await ActiveDownloads.ExistsAsync(_database, songId, cancellationToken).ConfigureAwait(false))
        {
            throw new MusicVideoDownloadInProgressException();
        }

        await SettleAsync(songId, cancellationToken).ConfigureAwait(false);

        var video = await _database.MusicVideos
            .FirstOrDefaultAsync(row => row.SongId == songId, cancellationToken)
            .ConfigureAwait(false);

        if (video is null)
        {
            return null;
        }

        var recycledPaths = await RecycleFilesAsync(video, cancellationToken).ConfigureAwait(false);

        // A video found in the folder has no YouTube id to blocklist. What keeps the next scan from adopting the file again
        // is its row, set to Ignored (the file is in the recycle bin by now, but a copy put back is left alone too).
        var found = video.FoundBy == MusicVideoFoundBy.Existing;

        if (found && video.Path is { } foundPath)
        {
            var foundFile = await _database.MusicVideoFiles
                .FirstOrDefaultAsync(file => file.Path == foundPath, cancellationToken)
                .ConfigureAwait(false);

            if (foundFile is not null)
            {
                foundFile.State = MusicVideoFileState.Ignored;
                foundFile.SongId = null;

                // The file is in the bin now, so the name is free for a download; the scan lets the row go later.
                foundFile.MissingSince = DateTime.UtcNow;
            }
        }

        blocklist = blocklist && !found;

        // Already blocklisted counts as blocklisted: the video will not come back either way.
        MusicVideoBlocklistItem? blocked = null;

        if (blocklist
            && !await _database.MusicVideoBlocklist
                .AnyAsync(item => item.SongId == songId && item.YouTubeVideoId == video.YouTubeVideoId, cancellationToken)
                .ConfigureAwait(false))
        {
            blocked = new MusicVideoBlocklistItem
            {
                SongId = songId,
                YouTubeVideoId = video.YouTubeVideoId,
                Reason = Reason,
            };
            _database.MusicVideoBlocklist.Add(blocked);
        }

        _database.History.Add(new HistoryItem
        {
            SongId = songId,
            EventType = HistoryEventType.MusicVideoDeleted,
            Data = JsonSerializer.Serialize(
                new RemovalHistoryData(Reason, string.IsNullOrEmpty(video.YouTubeVideoId) ? null : video.YouTubeVideoId, video.Path, recycledPaths, blocklist),
                Json),
        });

        _database.MusicVideos.Remove(video);

        try
        {
            try
            {
                // The history, the blocklist row and the forgotten video in one save.
                await _database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DbUpdateException exception) when (blocked is not null && IsUniqueViolation(exception))
            {
                // A concurrent delete blocklisted the same video first: that is what was asked for.
                _database.Entry(blocked).State = EntityState.Detached;
                await _database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The files are in the bin and the row is still there: say where they are, and do not guess.
            LogSaveFailed(_logger, songId, string.Join("; ", recycledPaths), exception);

            throw;
        }

        LogRemoved(_logger, video.YouTubeVideoId, songId, video.Path ?? "(no file yet)", blocklist);

        return new MusicVideoRemoval(video.Path, recycledPaths, blocklist);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> RecycleFilesAsync(MusicVideo video, CancellationToken cancellationToken, string? replacedBy = null) =>
        [.. (await RecycleFilesDetailedAsync(video, cancellationToken, replacedBy).ConfigureAwait(false)).Select(entry => entry.Recycled)];

    /// <inheritdoc />
    public async Task<IReadOnlyList<(string Original, string Recycled)>> RecycleFilesDetailedAsync(
        MusicVideo video,
        CancellationToken cancellationToken,
        string? replacedBy = null)
    {
        ArgumentNullException.ThrowIfNull(video);

        if (string.IsNullOrWhiteSpace(video.Path))
        {
            return [];
        }

        var audioPath = await _database.SongFiles
            .AsNoTracking()
            .Where(file => file.SongId == video.SongId)
            .Select(file => file.Path)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        // No path from a row is trusted: it is acted on only inside the folders Wondarr writes videos to.
        var binRoot = await AllowedRootAsync(video, video.Path, audioPath, cancellationToken).ConfigureAwait(false)
            ?? throw new MusicVideoPathException();

        var files = await FilesOfAsync(video.Path, audioPath, replacedBy, cancellationToken).ConfigureAwait(false);

        await GuardReferenceLibrariesAsync(files, cancellationToken).ConfigureAwait(false);

        return await Recycle(files, binRoot, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>What a found video's replacement is refused with when there is no usable recycle bin.</summary>
    internal const string NoRecycleBin = "Set up a recycle bin to replace a video that was in your folder";

    /// <inheritdoc />
    public async Task<string?> ReplaceRefusalAsync(MusicVideo video, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(video);

        if (video.FoundBy != MusicVideoFoundBy.Existing || string.IsNullOrWhiteSpace(video.Path))
        {
            return null;
        }

        var audioPath = await _database.SongFiles
            .AsNoTracking()
            .Where(file => file.SongId == video.SongId)
            .Select(file => file.Path)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        // A path outside the folders Wondarr writes to is reported by the recycling itself.
        var root = await AllowedRootAsync(video, video.Path, audioPath, cancellationToken).ConfigureAwait(false);

        try
        {
            return root is not null && _recycleBin.Refusal(root) is not null ? NoRecycleBin : null;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return NoRecycleBin;
        }
    }

    /// <inheritdoc />
    public async Task<bool> DismissReplaceFailureAsync(long songId, CancellationToken cancellationToken)
    {
        var cleared = await _database.MusicVideos
            .Where(video => video.SongId == songId && video.ReplaceFailureReason != null)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(video => video.ReplaceFailureReason, (string?)null)
                    .SetProperty(video => video.ReplaceFailedAt, (DateTime?)null)
                    .SetProperty(video => video.UpdatedAt, _time.GetUtcNow().UtcDateTime),
                cancellationToken)
            .ConfigureAwait(false);

        return cleared > 0;
    }

    /// <inheritdoc />
    public async Task RecycleForDeletedSongsAsync(IReadOnlyCollection<long> songIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(songIds);

        if (songIds.Count == 0)
        {
            return;
        }

        var unfinished = await _database.MusicVideos
            .AsNoTracking()
            .Where(video => songIds.Contains(video.SongId) && video.Placing != null)
            .Select(video => video.SongId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var songId in unfinished)
        {
            await SettleAsync(songId, cancellationToken).ConfigureAwait(false);
        }

        var videos = await _database.MusicVideos
            .AsNoTracking()
            // A video found in the folder is the user's own file: deleting the song leaves it where it lies, and the
            // next scan identifies it again.
            .Where(video => songIds.Contains(video.SongId) && video.Path != null && video.FoundBy != MusicVideoFoundBy.Existing)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var video in videos)
        {
            try
            {
                var recycled = await RecycleFilesAsync(video, cancellationToken).ConfigureAwait(false);

                LogRecycledWithSong(_logger, video.SongId, recycled.Count);
            }
            catch (Exception exception) when (exception is MusicVideoInReferenceLibraryException
                or MusicVideoPathException
                or MusicVideoFileException
                or MusicVideoTimeoutException)
            {
                // The song is deleted regardless: a video Wondarr may not or cannot move is left where it is,
                // and the log says which one.
                LogLeftWithSong(_logger, video.SongId, video.Path ?? string.Empty, exception);
            }
        }
    }

    private static bool IsUniqueViolation(DbUpdateException exception) =>
        exception.InnerException is SqliteException { SqliteErrorCode: 19 } sqlite
        && sqlite.Message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Moves every file into the recycle bin. When one fails, the ones already moved are put back, never over
    /// anything, and the failure names the file.
    /// </summary>
    private async Task<List<(string Original, string Recycled)>> Recycle(List<string> files, string binRoot, CancellationToken cancellationToken)
    {
        var moved = new List<(string Original, string Recycled)>(files.Count);

        foreach (var file in files)
        {
            try
            {
                moved.Add((file, await _recycleBin.RecycleAsync(file, binRoot, cancellationToken).ConfigureAwait(false)));
            }
            catch (Exception exception)
            {
                // The bin may have moved the file and failed afterwards: that copy is in the bin too.
                if (exception is RecycleMovedException late)
                {
                    moved.Add((file, late.RecycledPath));
                }

                PutBack(moved);

                if (exception is OperationCanceledException)
                {
                    throw;
                }

                throw new MusicVideoFileException(file, busy: exception is IOException or UnauthorizedAccessException, exception);
            }
        }

        return moved;
    }

    private void PutBack(List<(string Original, string Recycled)> moved)
    {
        for (var index = moved.Count - 1; index >= 0; index--)
        {
            var (original, recycled) = moved[index];

            try
            {
                // MoveFile never overwrites: a file that appeared in the meantime is kept and this one stays in the bin.
                _disk.MoveFile(recycled, original);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                LogPutBackFailed(_logger, recycled, original, exception);
            }
        }
    }

    /// <summary>
    /// The folder the video's path is shown relative to in the bin, when the path may be acted on: strictly inside
    /// the video root, or under <c>beside_track</c> strictly inside a library root, and never a song's audio file. A video
    /// Wondarr downloaded may also lie under the root it was placed under, which the settings no longer name: that
    /// folder still holds Wondarr's marker. <see langword="null"/> when it may not.
    /// </summary>
    private async Task<string?> AllowedRootAsync(MusicVideo video, string path, string? audioPath, CancellationToken cancellationToken)
    {
        var options = _options.CurrentValue;

        try
        {
            if (!Path.IsPathFullyQualified(path))
            {
                return null;
            }

            if ((audioPath is not null && PathRules.AreEqual(audioPath, path))
                || await _database.SongFiles
                    .AsNoTracking()
                    .AnyAsync(file => file.Path == path, cancellationToken)
                    .ConfigureAwait(false))
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(options.RootPath) && PathRules.IsStrictlyInside(options.RootPath, path))
            {
                return options.RootPath;
            }

            if (options.Layout == MusicVideoOptions.BesideTrackLayout)
            {
                var libraries = await _database.Libraries
                    .AsNoTracking()
                    .Select(library => library.RootPath)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                if (libraries.Find(root => !string.IsNullOrWhiteSpace(root) && PathRules.IsStrictlyInside(root, path)) is { } library)
                {
                    return library;
                }
            }

            if (video.FoundBy != MusicVideoFoundBy.Existing)
            {
                return await MusicVideoDisk.RunAsync(() => MarkedFolderAbove(path), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        return null;
    }

    /// <summary>The nearest folder above the path that holds Wondarr's marker, or <see langword="null"/>.</summary>
    private string? MarkedFolderAbove(string path)
    {
        for (var folder = Path.GetDirectoryName(Path.GetFullPath(path)); !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder))
        {
            if (_disk.FileExists(Path.Combine(folder, LibraryRoots.MarkerFileName)))
            {
                return folder;
            }
        }

        return null;
    }

    /// <summary>
    /// The video file and the sidecars that exist beside it, asked of the disk with a time limit. A song's own audio
    /// file and its sidecars are never listed, even when an old row's video shares the audio's name, and neither are the
    /// sidecars that another video of the same name in the folder may own.
    /// </summary>
    private Task<List<string>> FilesOfAsync(string videoPath, string? audioPath, string? replacedBy, CancellationToken cancellationToken) =>
        MusicVideoDisk.RunAsync(
            () =>
            {
                var files = new List<string>();

                if (_disk.FileExists(videoPath))
                {
                    files.Add(videoPath);
                }

                var directory = Path.GetDirectoryName(videoPath) ?? string.Empty;
                var stem = Path.Combine(directory, Path.GetFileNameWithoutExtension(videoPath));

                // The same name as the audio file: the .nfo and the thumbnail beside it may be the audio's, so they stay.
                if (audioPath is not null
                    && PathRules.AreEqual(
                        Path.Combine(Path.GetDirectoryName(audioPath) ?? string.Empty, Path.GetFileNameWithoutExtension(audioPath)),
                        stem))
                {
                    return files;
                }

                if (HasNamesake(directory, videoPath, replacedBy))
                {
                    return files;
                }

                foreach (var suffix in SidecarSuffixes)
                {
                    var sidecar = stem + suffix;

                    if (!files.Contains(sidecar, StringComparer.Ordinal)
                        && (audioPath is null || !PathRules.AreEqual(audioPath, sidecar))
                        && _disk.FileExists(sidecar))
                    {
                        files.Add(sidecar);
                    }
                }

                return files;
            },
            cancellationToken);

    /// <summary>
    /// Whether another video in the folder has this one's name with another extension. Compared without regard to case:
    /// a sidecar left behind costs less than one taken from the user's own video.
    /// </summary>
    private static bool HasNamesake(string directory, string videoPath, string? replacedBy)
    {
        if (!Directory.Exists(directory))
        {
            return false;
        }

        var name = Path.GetFileNameWithoutExtension(videoPath);

        try
        {
            return Directory.EnumerateFiles(directory).Any(other =>
                MusicVideoFileScanner.VideoExtensions.Contains(Path.GetExtension(other))
                && string.Equals(Path.GetFileNameWithoutExtension(other), name, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(Path.GetFileName(other), Path.GetFileName(videoPath), StringComparison.OrdinalIgnoreCase)
                && (replacedBy is null || !PathRules.AreEqual(other, replacedBy)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A folder that cannot be listed: the sidecars stay, and the video itself still goes.
            return true;
        }
    }

    /// <summary>Finishes what a stop left of the song's video, so a removal takes the file that is really there.</summary>
    private async Task SettleAsync(long songId, CancellationToken cancellationToken)
    {
        if (_placements is not null)
        {
            await _placements.RecoverAsync(songId, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task GuardReferenceLibrariesAsync(IEnumerable<string> files, CancellationToken cancellationToken)
    {
        var roots = await _database.ReferenceLibraries
            .AsNoTracking()
            .Select(reference => reference.RootPath)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (files.Any(file => roots.Any(root => PathRules.IsInside(root, file))))
        {
            throw new MusicVideoInReferenceLibraryException();
        }
    }

    /// <summary>The history payload of a removed video.</summary>
    private sealed record RemovalHistoryData(
        string Reason,
        string? YouTubeVideoId,
        string? Path,
        IReadOnlyList<string> RecycledPaths,
        bool Blocklisted);

    [LoggerMessage(Level = LogLevel.Information, Message = "Recycled {Count} music video file(s) of deleted song {SongId}")]
    private static partial void LogRecycledWithSong(ILogger logger, long songId, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Deleted song {SongId} had a music video that was left where it is ({Path})")]
    private static partial void LogLeftWithSong(ILogger logger, long songId, string path, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed the music video {YouTubeVideoId} of song {SongId} ({Path}) (blocklisted: {Blocklisted})")]
    private static partial void LogRemoved(ILogger logger, string youTubeVideoId, long songId, string path, bool blocklisted);

    [LoggerMessage(Level = LogLevel.Error, Message = "The files of the music video of song {SongId} are in the recycle bin but the database change failed; they are at: {RecycledPaths}")]
    private static partial void LogSaveFailed(ILogger logger, long songId, string recycledPaths, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not put {Recycled} back to {Original} after a later file failed; it stays in the recycle bin")]
    private static partial void LogPutBackFailed(ILogger logger, string recycled, string original, Exception exception);
}
