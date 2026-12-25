using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Wondarr.Core.Domain;
using Wondarr.Core.Media;
using Wondarr.Core.Persistence;

namespace Wondarr.Core.References;

/// <summary>
/// Keeps an identified reference file identified when its song is deleted, and gives it back to the same
/// recording when that is added again. The row remembers the deleted song's recording ids; nothing on disk
/// is touched.
/// </summary>
internal static class ReferenceRelink
{
    private static readonly JsonSerializerOptions ProbeJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// Unlinks the identified rows of songs that are about to be deleted, keeping each song's recording
    /// ids on the row. The caller saves this together with the delete.
    /// </summary>
    /// <param name="database">The Wondarr database.</param>
    /// <param name="songs">The songs being deleted.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>A task that completes when the rows are changed in the tracker.</returns>
    public static async Task RememberAsync(
        WondarrDbContext database,
        IReadOnlyCollection<Song> songs,
        CancellationToken cancellationToken)
    {
        var byId = songs.ToDictionary(song => song.Id);
        var ids = byId.Keys.ToList();

        var rows = await database.ReferenceFiles
            .Where(row => row.State == ReferenceFileState.Identified
                && row.SongId != null
                && ids.Contains(row.SongId.Value))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var row in rows)
        {
            var song = byId[row.SongId!.Value];

            row.DeletedSongMbRecordingId = song.MbRecordingId;
            row.DeletedSongDeezerId = song.DeezerId;
            row.SongId = null;
        }
    }

    /// <summary>Forgets the deleted song a row was, once the row is linked or judged again.</summary>
    /// <param name="row">The reference file's row.</param>
    public static void Forget(ReferenceFile row)
    {
        row.DeletedSongMbRecordingId = null;
        row.DeletedSongDeezerId = null;
    }

    /// <summary>Whether a row is identified as a song that was deleted.</summary>
    /// <param name="row">The reference file's row.</param>
    /// <returns><see langword="true"/> when it has no song and remembers one.</returns>
    public static bool Remembers(ReferenceFile row) =>
        row.SongId is null && (row.DeletedSongMbRecordingId is not null || row.DeletedSongDeezerId is not null);

    /// <summary>Whether any row is waiting for one of these recordings.</summary>
    /// <param name="database">The Wondarr database.</param>
    /// <param name="mbRecordingIds">Lower-case recording ids.</param>
    /// <param name="deezerIds">Deezer track ids.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns><see langword="true"/> when at least one row matches.</returns>
    public static Task<bool> IsAwaitedAsync(
        WondarrDbContext database,
        IReadOnlyList<string> mbRecordingIds,
        IReadOnlyList<long> deezerIds,
        CancellationToken cancellationToken) =>
        Waiting(database, mbRecordingIds, deezerIds).AnyAsync(cancellationToken);

    /// <summary>
    /// Links the rows waiting for these songs. The first row of a song becomes its file when it has none;
    /// the others are marked as duplicates. The caller saves.
    /// </summary>
    /// <param name="database">The Wondarr database.</param>
    /// <param name="songs">Saved songs.</param>
    /// <param name="now">The instant a linked file is recorded as imported.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <returns>The ids of the songs at least one row was linked to.</returns>
    public static async Task<HashSet<long>> RelinkAsync(
        WondarrDbContext database,
        IReadOnlyCollection<Song> songs,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var linked = new HashSet<long>();
        var mbIds = songs.Select(song => song.MbRecordingId).OfType<string>().ToList();
        var deezerIds = songs.Select(song => song.DeezerId).OfType<long>().ToList();

        if (mbIds.Count == 0 && deezerIds.Count == 0)
        {
            return linked;
        }

        var rows = await Waiting(database, mbIds, deezerIds)
            .Include(row => row.ReferenceLibrary)
            .OrderBy(row => row.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var row in rows)
        {
            var song = songs.FirstOrDefault(candidate => candidate.MbRecordingId is not null
                    && string.Equals(candidate.MbRecordingId, row.DeletedSongMbRecordingId, StringComparison.Ordinal))
                ?? songs.FirstOrDefault(candidate => candidate.DeezerId is not null
                    && candidate.DeezerId == row.DeletedSongDeezerId);

            if (song is null)
            {
                continue;
            }

            row.SongId = song.Id;
            Forget(row);
            linked.Add(song.Id);

            if (ReadProbe(row.Probe) is { } probe)
            {
                var link = await ReferenceOwnership
                    .LinkAsync(
                        database,
                        song.Id,
                        ReferenceOwnership.AbsolutePath(row.ReferenceLibrary.RootPath, row.RelativePath),
                        row,
                        probe,
                        row.AcoustId,
                        row.IdentifiedBy ?? string.Empty,
                        now,
                        cancellationToken)
                    .ConfigureAwait(false);

                row.Message = link.Message;
            }
        }

        return linked;
    }

    /// <summary>
    /// Links the waiting rows whose song is already in the library: a file that was missing when its song
    /// was added again. The caller saves.
    /// </summary>
    /// <param name="database">The Wondarr database.</param>
    /// <param name="now">The instant a linked file is recorded as imported.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <returns>A task that completes when the rows are changed in the tracker.</returns>
    public static async Task RelinkStoredAsync(
        WondarrDbContext database,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var songs = await database.Songs
            .AsNoTracking()
            .Where(song => database.ReferenceFiles.Any(row => row.SongId == null
                && row.State == ReferenceFileState.Identified
                && ((row.DeletedSongMbRecordingId != null && row.DeletedSongMbRecordingId == song.MbRecordingId)
                    || (row.DeletedSongDeezerId != null && row.DeletedSongDeezerId == song.DeezerId))))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (songs.Count > 0)
        {
            await RelinkAsync(database, songs, now, cancellationToken).ConfigureAwait(false);
        }
    }

    private static IQueryable<ReferenceFile> Waiting(
        WondarrDbContext database,
        IReadOnlyList<string> mbRecordingIds,
        IReadOnlyList<long> deezerIds) =>
        database.ReferenceFiles.Where(row => row.SongId == null
            && row.State == ReferenceFileState.Identified
            && ((row.DeletedSongMbRecordingId != null && mbRecordingIds.Contains(row.DeletedSongMbRecordingId))
                || (row.DeletedSongDeezerId != null && deezerIds.Contains(row.DeletedSongDeezerId.Value))));

    private static MediaInfo? ReadProbe(string? probe)
    {
        if (string.IsNullOrWhiteSpace(probe))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<MediaInfo>(probe, ProbeJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
