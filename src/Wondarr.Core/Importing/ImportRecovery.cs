using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wondarr.Core.Domain;
using Wondarr.Core.Media;
using Wondarr.Core.MusicVideos;
using Wondarr.Core.Organizer;
using Wondarr.Core.Persistence;
using Wondarr.Core.Profiles;
using Wondarr.Core.Songs;
using Wondarr.Core.Sources;

namespace Wondarr.Core.Importing;

/// <summary>What became of a file a stopped import had placed.</summary>
internal enum LandedFileOutcome
{
    /// <summary>The item is imported and the song's row names the file.</summary>
    Recorded,

    /// <summary>The file does not decode; nothing was saved.</summary>
    NotAudio,

    /// <summary>A media tool ran out of time, so nothing is known about the file; nothing was saved.</summary>
    NotMeasured,
}

/// <summary>
/// The restart check for an item a previous run left in <see cref="QueueItemState.Importing"/>: did
/// its file already land in the library? An import that was stopped between the move and the record
/// leaves the file at its new path and the song row unchanged; resetting such an item would grab the
/// next candidate and file it beside an untracked copy (code review 2026-10-10, R-012 and owner
/// question 18).
/// </summary>
/// <remarks>
/// The import saves the path it is about to place the file at (<see cref="QueueItem.ImportTarget"/>), and
/// that path is the answer when there is one. The rest is for an item without it, which an import of an
/// earlier version left. That part is deliberately conservative. The destination is rebuilt from the library's naming template, and the
/// naming tokens that depend on what the file measured (bitrate, bit depth) cannot be known after the
/// download has gone, so a template that uses them is simply not found and the item is reset as it
/// always was. The same goes for a destination that is not exactly one new file: when unsure, reset
/// and log.
/// </remarks>
internal static partial class ImportRecovery
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Finds the file a stopped import placed, or <see langword="null"/> when there is no evidence of one.
    /// </summary>
    /// <param name="database">The database; the item's song, library and candidate are read through it.</param>
    /// <param name="item">The item that was importing.</param>
    /// <param name="logger">Says why a search ended without a file.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    /// <returns>The path of the one new file at the song's expected destination, or <see langword="null"/>.</returns>
    internal static async Task<string?> FindLandedFileAsync(
        WondarrDbContext database,
        QueueItem item,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        // The import wrote down where it was going, and only then moved the file. The name was free at
        // that moment, so a file there now is the one it placed. The download says nothing: a converted
        // import places its own file and leaves the original.
        if (!string.IsNullOrWhiteSpace(item.ImportTarget))
        {
            return File.Exists(item.ImportTarget)
                && !await IsOwnedByAnotherSongAsync(database, item.SongId, item.ImportTarget, cancellationToken).ConfigureAwait(false)
                    ? item.ImportTarget
                    : null;
        }

        // The download is still there: nothing was moved, and the item is simply tried again.
        if (string.IsNullOrWhiteSpace(item.DownloadPath) || File.Exists(item.DownloadPath))
        {
            return null;
        }

        var song = await database.Songs
            .Include(candidate => candidate.AlbumContext)
            .Include(candidate => candidate.File)
            .Include(candidate => candidate.Artists).ThenInclude(credit => credit.Artist)
            .FirstOrDefaultAsync(candidate => candidate.Id == item.SongId, cancellationToken)
            .ConfigureAwait(false);

        var library = song is null
            ? null
            : await database.Libraries
                .AsNoTracking()
                .FirstOrDefaultAsync(candidate => candidate.Id == song.LibraryId, cancellationToken)
                .ConfigureAwait(false);

        var quality = await database.Qualities
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == item.Candidate.QualityId, cancellationToken)
            .ConfigureAwait(false);

        // A song held by a reference file is looked for like any other (a grab that replaces it, DECISIONS
        // build session 14 #32): recording a landed file rewrites only the song's row, and the destination
        // is under the library's root, which never holds a reference file, so the user's file is untouched.
        if (song?.AlbumContext is not { } album || library is null || quality is null)
        {
            NoDestination(logger, item.Id);

            return null;
        }

        var credits = song.OrderedCredits();

        var downloadExtension = Path.GetExtension(item.DownloadPath).TrimStart('.').ToLowerInvariant();
        var extensions = new HashSet<string>(StringComparer.Ordinal);

        if (downloadExtension.Length > 0)
        {
            extensions.Add(downloadExtension);
        }

        // A conversion changes the extension the file lands under.
        var policy = LibraryOutputPolicy.Parse(library.OutputPolicy);
        var rule = policy.RuleFor(item.SourceType, quality.Lossless);

        if (rule.Codec != OutputCodec.Keep)
        {
            extensions.Add(rule.Container);
        }

        var matches = new List<string>();
        var since = DateTime.SpecifyKind(item.StateChangedAt, DateTimeKind.Utc);

        foreach (var extension in extensions)
        {
            string relative;

            try
            {
                var media = new MediaInfo(extension, extension, null, null, null, null, 0, quality.Lossless, 0);

                relative = LibraryOrganizer.RelativePathFor(
                    song,
                    album,
                    LibraryOrganizer.PrimaryArtist(song, credits),
                    media,
                    quality,
                    item.SourceType,
                    library,
                    extension);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // A template this cannot render without the measured file: unsure, so reset.
                NoDestination(logger, item.Id);

                return null;
            }

            var target = Path.GetFullPath(
                Path.Combine(library.RootPath, relative.Replace('/', Path.DirectorySeparatorChar) + "." + extension));

            // Inside the library only: the same rule the placer holds itself to.
            if (!PathRules.IsStrictlyInside(library.RootPath, target))
            {
                continue;
            }

            // The placer's own bound: it numbers a clash (2), (3) … up to the same limit.
            for (var suffix = 1; suffix <= FilePlacer.MaxCollisionSuffix; suffix++)
            {
                var candidate = suffix == 1
                    ? target
                    : Path.Combine(
                        Path.GetDirectoryName(target) ?? string.Empty,
                        $"{Path.GetFileNameWithoutExtension(target)} ({suffix}){Path.GetExtension(target)}");

                // One written before the import began is somebody else's (or the song's old file). Only
                // a file this import wrote counts, and that includes the song's own row path: an
                // in-place upgrade places the new file at exactly the old file's path. Nothing else
                // rewrites a song's file while it has an Importing item.
                if (File.Exists(candidate)
                    && File.GetLastWriteTimeUtc(candidate) >= since)
                {
                    // A file another song already owns is that song's, however new it is.
                    if (await IsOwnedByAnotherSongAsync(database, song.Id, candidate, cancellationToken).ConfigureAwait(false))
                    {
                        continue;
                    }

                    matches.Add(candidate);
                }
            }
        }

        if (matches.Count == 1)
        {
            return matches[0];
        }

        if (matches.Count > 1)
        {
            AmbiguousDestination(logger, item.Id, matches.Count);
        }

        return null;
    }

    /// <summary>Whether some other song's file row already points at <paramref name="path"/>.</summary>
    private static async Task<bool> IsOwnedByAnotherSongAsync(
        WondarrDbContext database,
        long songId,
        string path,
        CancellationToken cancellationToken)
    {
        var name = Path.GetFileName(path);

        // Narrowed in SQL by the file name; the comparison itself is the platform's path comparison.
        var candidates = await database.SongFiles
            .AsNoTracking()
            .Where(file => file.SongId != songId && file.Path.EndsWith(name))
            .Select(file => file.Path)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return candidates.Any(other => PathRules.AreEqual(other, path));
    }

    /// <summary>
    /// Records a file a stopped import placed: the song's file row points at it, the item is imported,
    /// the history says what happened and what is left of the download is deleted. Nothing is saved when the file does not probe as audio. Like the
    /// import's record step it holds the song's lock and re-reads the song's file under the database's write
    /// lock, because a reference scan may have released or linked it since the queue was read, and it saves
    /// before it returns, so one item's failure cannot take the others with it.
    /// </summary>
    /// <param name="database">The database the rows are written through; saved here, in one transaction per item.</param>
    /// <param name="probe">Measures the landed file.</param>
    /// <param name="songFileLock">The per-song lock the import's own record step holds; recovery takes it too.</param>
    /// <param name="item">The item that was importing.</param>
    /// <param name="landedPath">The file <see cref="FindLandedFileAsync"/> found.</param>
    /// <param name="now">The recovery's time.</param>
    /// <param name="logger">Says what was aligned and what was deleted.</param>
    /// <param name="cleanLeftovers">Whether the download's folder goes with what is left in it (<c>import.clean_leftover_folders</c>).</param>
    /// <param name="cancellationToken">Cancels the probe and the reads.</param>
    /// <param name="videoOptions">
    /// The <c>music_videos</c> settings. Under <c>beside_track</c> a video that sat beside the file the stopped import
    /// replaced, in the same folder, is moved beside the landed file; a crash during a rename across folders leaves
    /// the video where it was.
    /// </param>
    /// <returns>Whether the item was marked imported and saved, and if not, why.</returns>
    internal static async Task<LandedFileOutcome> RecordLandedFileAsync(
        WondarrDbContext database,
        IMediaProbe probe,
        ISongFileLock songFileLock,
        QueueItem item,
        string landedPath,
        DateTime now,
        ILogger logger,
        bool cleanLeftovers,
        CancellationToken cancellationToken,
        MusicVideoOptions? videoOptions = null)
    {
        var probed = await probe.ProbeAsync(landedPath, cancellationToken).ConfigureAwait(false);

        if (probed.TimedOut)
        {
            return LandedFileOutcome.NotMeasured;
        }

        if (!probed.Decodable || probed.Info is not { } media)
        {
            return LandedFileOutcome.NotAudio;
        }

        // Ranked as what was downloaded (ADR-0008): a YouTube grab as the Opus stream it was, and a
        // converted file as the original, which is still in the download folder when the import stopped.
        var qualityId = SeedData.Opus160QualityId;

        if (item.SourceType != SourceTypes.YouTube)
        {
            var original = File.Exists(item.DownloadPath)
                ? await probe.ProbeAsync(item.DownloadPath, cancellationToken).ConfigureAwait(false)
                : null;

            // Its converted copy would be ranked instead, and the original is deleted below.
            if (original is { TimedOut: true })
            {
                return LandedFileOutcome.NotMeasured;
            }

            qualityId = MeasuredQuality.FromMediaInfo(original is { Decodable: true, Info: { } downloaded } ? downloaded : media);
        }

        await using var held = await songFileLock.AcquireAsync(item.SongId, cancellationToken).ConfigureAwait(false);

        var song = await database.Songs
            .Include(candidate => candidate.File)
            .Include(candidate => candidate.AlbumContext)
            .FirstAsync(candidate => candidate.Id == item.SongId, cancellationToken)
            .ConfigureAwait(false);

        // The import made this correction in memory before it named the file, and it was lost with the
        // process: without it the song's album would name another folder than the one its file is in.
        if (song.AlbumContext is { } album)
        {
            await LibraryOrganizer
                .AlignWithFolderAsync(database, logger, song.Id, song.LibraryId, album, cancellationToken)
                .ConfigureAwait(false);
        }

        // The database's write lock is held from the read of the song's file to the commit, as in the import.
        await using var record = await database.Database
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        var heldNow = await ImportService.ReadFileForRecordAsync(database, song).ConfigureAwait(false);
        var upgraded = heldNow is not null;
        var previousPath = heldNow?.Path;
        var file = heldNow ?? new SongFile { SongId = song.Id };

        file.Path = landedPath;
        file.Size = media.SizeBytes > 0 ? media.SizeBytes : new FileInfo(landedPath).Length;
        file.Codec = media.Codec;
        file.Container = media.Container;
        file.BitrateKbps = media.BitrateKbps;
        file.SampleRate = media.SampleRate;
        file.BitDepth = media.BitDepth;
        file.Channels = media.Channels;
        file.DurationMs = media.DurationMs;

        file.QualityId = qualityId;
        file.AcoustId = null;
        file.FingerprintVerified = false;
        file.SourceType = item.SourceType;
        file.SourceRef = JsonSerializer.Serialize(
            new { provider = item.Candidate.Provider, remotePath = item.Candidate.RemotePath, candidateId = item.CandidateId, queueItemId = item.Id, searchRunId = item.SearchRunId },
            Json);
        file.ImportedAt = now;
        file.TagsWritten = null;

        if (!upgraded)
        {
            database.SongFiles.Add(file);
        }

        // The stopped import may have placed the file and died before it moved the video. The same rule the
        // import's record step uses puts the video beside the landed file; it never fails the recovery.
        var video = await BesideTrackVideoMover.TryLoadAsync(database, song.Id).ConfigureAwait(false);

        try
        {
            // Bounded like every other disk call of the video code: a hung share costs one timeout.
            var alignedVideo = await MusicVideoDisk
                .RunAsync(
                    () => BesideTrackVideoMover.TryAlignAsync(database, new DiskOperations(), videoOptions, video, landedPath).GetAwaiter().GetResult(),
                    cancellationToken)
                .ConfigureAwait(false);

            if (alignedVideo is not null && video is not null)
            {
                video.Path = alignedVideo;
            }
        }
        catch (MusicVideoTimeoutException)
        {
            // The video stays where it was; the audio's record goes ahead.
        }

        database.History.Add(new HistoryItem
        {
            SongId = song.Id,
            EventType = upgraded ? HistoryEventType.Upgraded : HistoryEventType.Imported,
            SourceInstanceId = item.SourceInstanceId,
            QualityId = file.QualityId,
            Data = JsonSerializer.Serialize(
                new { path = landedPath, previousPath, recoveredAfterRestart = true },
                Json),
        });

        item.State = QueueItemState.Imported;
        item.StateChangedAt = now;
        item.FinishedAt = now;
        item.Progress = 1;
        item.NextCheckAt = null;
        item.Message = "recovered after restart: the file had already been placed in the library";

        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await AddedTorrentImports.RecordAsync(database, item, cancellationToken).ConfigureAwait(false);
        await record.CommitAsync(cancellationToken).ConfigureAwait(false);

        ImportService.DeleteDownload(logger, cleanLeftovers, item, item.DownloadPath);

        return LandedFileOutcome.Recorded;
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Queue item {QueueItemId} was importing when the process stopped and its download is gone, but the song's destination could not be worked out; resetting it")]
    private static partial void NoDestination(ILogger logger, long queueItemId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Queue item {QueueItemId} was importing when the process stopped and {Count} new files sit at the song's destination; resetting it rather than guess")]
    private static partial void AmbiguousDestination(ILogger logger, long queueItemId, int count);
}
