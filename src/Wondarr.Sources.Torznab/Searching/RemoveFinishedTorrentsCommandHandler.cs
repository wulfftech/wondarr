using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wondarr.Core.Domain;
using Wondarr.Core.DownloadClients;
using Wondarr.Core.Jobs;
using Wondarr.Core.Organizer;
using Wondarr.Core.Persistence;
using Wondarr.Core.Sources;
using Wondarr.Sources.Torznab.Clients;
using Wondarr.Sources.Torznab.Parsing;

namespace Wondarr.Sources.Torznab.Searching;

/// <summary>
/// The scheduled <c>RemoveFinishedTorrents</c> task (<c>import.remove_finished_torrents</c>, off by default):
/// removes a torrent Wondarr added, with its data, once the client has stopped it at its seeding goal or
/// its download was given up. This deletes what the client downloaded, so every check that cannot be
/// answered keeps the torrent for the next run.
/// </summary>
public sealed partial class RemoveFinishedTorrentsCommandHandler : ICommandHandler
{
    /// <summary>The name <c>POST /api/v1/command</c> uses.</summary>
    public const string CommandName = "RemoveFinishedTorrents";

    /// <summary>How often the task runs.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    /// <summary>How long after a grab its torrent is left alone: the grab's queue item may not be saved yet.</summary>
    public static readonly TimeSpan GrabMargin = TimeSpan.FromMinutes(10);

    private const string Finished = "it finished seeding";
    private const string GivenUp = "its download was given up";

    private static readonly Decision Keep = new(Outcome.Keep);

    private readonly IServiceScopeFactory _scopes;
    private readonly ITorrentClient _torrents;
    private readonly AddedTorrentStore _added;
    private readonly IOptionsMonitor<ImportOptions> _import;
    private readonly TimeProvider _time;
    private readonly ILogger<RemoveFinishedTorrentsCommandHandler> _logger;

    /// <summary>Initialises a new instance of the <see cref="RemoveFinishedTorrentsCommandHandler"/> class.</summary>
    /// <param name="scopes">Opens a scope per check, so each one reads the rows as they are now.</param>
    /// <param name="torrents">The torrent download client (qBittorrent).</param>
    /// <param name="added">The torrents Wondarr added, and the lock grabs take.</param>
    /// <param name="import">Whether the task does anything (<c>import.remove_finished_torrents</c>).</param>
    /// <param name="time">The clock the last grab is measured against.</param>
    /// <param name="logger">What was removed and why, and what a client refused.</param>
    public RemoveFinishedTorrentsCommandHandler(
        IServiceScopeFactory scopes,
        ITorrentClient torrents,
        AddedTorrentStore added,
        IOptionsMonitor<ImportOptions> import,
        TimeProvider time,
        ILogger<RemoveFinishedTorrentsCommandHandler> logger)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(torrents);
        ArgumentNullException.ThrowIfNull(added);
        ArgumentNullException.ThrowIfNull(import);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _scopes = scopes;
        _torrents = torrents;
        _added = added;
        _import = import;
        _time = time;
        _logger = logger;
    }

    private enum Outcome
    {
        /// <summary>Leave the torrent and its row alone.</summary>
        Keep,

        /// <summary>Drop the row and leave the torrent alone.</summary>
        Forget,

        /// <summary>Remove the torrent with its data, then drop the row.</summary>
        Remove,

        /// <summary>The client could not be reached at all.</summary>
        Unreachable,
    }

    /// <inheritdoc />
    public string Name => CommandName;

    /// <inheritdoc />
    public async Task<string?> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
    {
        if (!_import.CurrentValue.RemoveFinishedTorrents)
        {
            return null;
        }

        var unreachable = new HashSet<long>();
        var removed = 0;

        foreach (var row in await ListAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Its other torrents would each wait for the same timeout; the next run asks again.
            if (unreachable.Contains(row.DownloadClientId))
            {
                continue;
            }

            try
            {
                switch (await CheckAsync(row, cancellationToken).ConfigureAwait(false))
                {
                    case Outcome.Remove:
                        removed++;
                        break;

                    case Outcome.Unreachable:
                        unreachable.Add(row.DownloadClientId);
                        break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                // One torrent never stops the others, and its row stays, so the next run tries again.
                LogFailed(_logger, row.InfoHash, exception);
            }
        }

        return $"Removed {removed} torrents";
    }

    /// <summary>
    /// Decides about one torrent and acts on it. The first look takes no lock, so an ordinary run never
    /// holds a grab up; what it would change is decided again under the lock, from fresh rows and a fresh
    /// answer of the client.
    /// </summary>
    private async Task<Outcome> CheckAsync(AddedTorrent row, CancellationToken cancellationToken)
    {
        var decision = await DecideAsync(row.Id, cancellationToken).ConfigureAwait(false);

        if (decision.Outcome is Outcome.Keep or Outcome.Unreachable)
        {
            return decision.Outcome;
        }

        using var held = await _added.LockAsync(cancellationToken).ConfigureAwait(false);

        decision = await DecideAsync(row.Id, cancellationToken).ConfigureAwait(false);

        if (decision is { Outcome: Outcome.Remove, Client: { } client, Torrent: { } torrent })
        {
            // Asked last, whichever rule removes it: the client deletes the files of both. A magnet that never
            // got its metadata has no files to share or to delete.
            if (!torrent.LacksMetadata && await _torrents.MayShareFilesAsync(client, row.InfoHash, cancellationToken).ConfigureAwait(false))
            {
                LogMayShare(_logger, torrent.Name, row.InfoHash);

                return Outcome.Keep;
            }

            await _torrents.RemoveAsync(client, row.InfoHash, deleteFiles: !torrent.LacksMetadata, cancellationToken).ConfigureAwait(false);

            if (torrent.LacksMetadata)
            {
                LogRemovedMagnet(_logger, torrent.Name, row.InfoHash, decision.Reason);
            }
            else
            {
                LogRemoved(_logger, torrent.Name, row.InfoHash, decision.Reason);
            }
        }

        if (decision.Outcome is Outcome.Remove or Outcome.Forget)
        {
            await _added.ForgetAsync(row.DownloadClientId, row.InfoHash).ConfigureAwait(false);
        }

        return decision.Outcome;
    }

    /// <summary>What to do with one torrent now. Everything that is not known for certain is a keep.</summary>
    private async Task<Decision> DecideAsync(long id, CancellationToken cancellationToken)
    {
        var scope = _scopes.CreateAsyncScope();

        await using (scope.ConfigureAwait(false))
        {
            var services = scope.ServiceProvider;
            var database = services.GetRequiredService<WondarrDbContext>();
            var row = await database.AddedTorrents.AsNoTracking().FirstOrDefaultAsync(entry => entry.Id == id, cancellationToken).ConfigureAwait(false);

            if (row is null
                || !_import.CurrentValue.RemoveFinishedTorrents
                || _time.GetUtcNow().UtcDateTime - row.LastGrabbedAt <= GrabMargin)
            {
                return Keep;
            }

            var client = await services.GetRequiredService<IDownloadClientService>().GetAsync(row.DownloadClientId, cancellationToken).ConfigureAwait(false);

            if (client is not { Enabled: true, Protocol: DownloadProtocol.Torrent })
            {
                return Keep;
            }

            if (await ReadQueueAsync(database, row, cancellationToken).ConfigureAwait(false) is not { } imported)
            {
                return Keep;
            }

            TorrentInfo? torrent;

            try
            {
                torrent = await _torrents.GetAsync(client, row.InfoHash, cancellationToken).ConfigureAwait(false);
            }
            catch (DownloadClientException exception) when (exception.InnerException is HttpRequestException or OperationCanceledException)
            {
                LogUnreachable(_logger, client.Name, exception);

                return new Decision(Outcome.Unreachable);
            }

            if (torrent is null)
            {
                return new Decision(Outcome.Forget);
            }

            // Without the client's added time nothing says this is the torrent Wondarr added.
            if (torrent.AddedAt is not { } addedAt)
            {
                return Keep;
            }

            if (row.ClientAddedAt is { } known ? known != addedAt : !AddedTorrentStore.IsNearAdd(row, addedAt))
            {
                LogNotOurs(_logger, torrent.Name, row.InfoHash);

                return new Decision(Outcome.Forget);
            }

            if (row.ClientAddedAt is null)
            {
                await _added.RecordClientTimeAsync(row.DownloadClientId, row.InfoHash, addedAt).ConfigureAwait(false);
            }

            return await IsDoneAsync(client, torrent, imported, cancellationToken).ConfigureAwait(false) is { } reason
                ? new Decision(Outcome.Remove, client, torrent, reason)
                : Keep;
        }
    }

    /// <summary>
    /// Why a torrent no queue item uses can go, or null while it must stay.
    /// </summary>
    /// <param name="client">The client it is in.</param>
    /// <param name="torrent">The torrent as the client reports it now.</param>
    /// <param name="imported">Whether a song was imported from it.</param>
    /// <param name="cancellationToken">Cancels the calls to the client.</param>
    private async Task<string?> IsDoneAsync(DownloadClient client, TorrentInfo torrent, Imported imported, CancellationToken cancellationToken)
    {
        switch (torrent.Status)
        {
            case TorrentStatus.Error when torrent.IsMissingFiles || imported != Imported.No:
                // A client that lost the files forgets how much of them it had, so a finished one cannot be told.
                return null;

            case TorrentStatus.FetchingMetadata:
                // There are no files yet, so nothing was imported and nothing downloaded; only when the client
                // says so itself, not when it is inferred from an empty file list.
                return torrent.LacksMetadata && imported != Imported.Yes ? GivenUp : null;

            case TorrentStatus.Stopped:
            case TorrentStatus.Queued:
            case TorrentStatus.Downloading:
            case TorrentStatus.Stalled:
            case TorrentStatus.Completed:
            case TorrentStatus.Error:
                break;

            default:
                return null;
        }

        var files = torrent.HasMetadata
            ? await _torrents.GetFilesAsync(client, torrent.InfoHash, cancellationToken).ConfigureAwait(false)
            : [];

        if (files.Count == 0)
        {
            return null;
        }

        // A song whose download was cancelled has its file switched off, whether or not it had finished: a
        // finished one still counts, because the tracker expects it to seed. (A cover beside it can finish by
        // accident, with the pieces it shares.)
        var wanted = files.Where(file => file.Priority > 0).ToList();
        var anyFinished = files.Any(file => file is { Size: > 0, Progress: >= 1 }
            && (file.Priority > 0 || NzbFileList.FromFileName(file.Index, file.Path, file.Size).IsAudio));

        if (!anyFinished)
        {
            // "Completed" with a wanted file that is not would be the client contradicting itself.
            return imported == Imported.Yes || (torrent.Status == TorrentStatus.Completed && wanted.Count > 0) ? null : GivenUp;
        }

        return wanted.All(file => file.Progress >= 1)
            && torrent.Status == TorrentStatus.Completed
            && await _torrents.HasStoppedAtSeedGoalAsync(client, torrent.InfoHash, cancellationToken).ConfigureAwait(false)
                ? Finished
                : null;
    }

    /// <summary>
    /// Whether a song was imported from the torrent, or null while a queue item uses it or might: any
    /// state that is not final counts, and so does an item whose handle does not say which torrent it is
    /// for (its grab is running). Which client row the item names does not matter: two rows can point at
    /// one qBittorrent. An import that finished before Wondarr added the torrent was from an earlier add of
    /// it and does not count.
    /// </summary>
    private static async Task<Imported?> ReadQueueAsync(WondarrDbContext database, AddedTorrent row, CancellationToken cancellationToken)
    {
        // SQLite's LIKE ignores case, and a hash holds nothing LIKE would read as a wildcard.
        var pattern = "%" + row.InfoHash + "%";

        var items = await database.QueueItems
            .AsNoTracking()
            .Where(item => item.SourceType == SourceTypes.Torznab
                && ((item.State != QueueItemState.Imported && item.State != QueueItemState.Failed && item.State != QueueItemState.Cancelled)
                    || (item.State == QueueItemState.Imported && EF.Functions.Like(item.Handle!, pattern))))
            .Select(item => new { item.State, item.Handle, item.FinishedAt })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var imported = row.Imported switch
        {
            true => Imported.Yes,
            false => Imported.No,
            null => Imported.Unknown,
        };

        foreach (var item in items)
        {
            var grab = ContainerGrab.TryDeserialize(item.Handle);
            var named = grab?.InfoHash is { Length: > 0 };
            var uses = named && string.Equals(grab!.InfoHash, row.InfoHash, StringComparison.OrdinalIgnoreCase);

            if (item.State == QueueItemState.Imported)
            {
                // No finish time compares as false, so an item without one counts.
                imported = uses && !(item.FinishedAt < row.AddedAt) ? Imported.Yes : imported;
            }
            else if (uses || !named)
            {
                return null;
            }
        }

        return imported;
    }

    private async Task<List<AddedTorrent>> ListAsync(CancellationToken cancellationToken)
    {
        var scope = _scopes.CreateAsyncScope();

        await using (scope.ConfigureAwait(false))
        {
            return await scope.ServiceProvider.GetRequiredService<WondarrDbContext>().AddedTorrents
                .AsNoTracking()
                .OrderBy(row => row.Id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed the torrent {Name} ({InfoHash}) and its data: {Reason}")]
    private static partial void LogRemoved(ILogger logger, string name, string infoHash, string? reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed the torrent {Name} ({InfoHash}), which never found its metadata: {Reason}")]
    private static partial void LogRemovedMagnet(ILogger logger, string name, string infoHash, string? reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The torrent {Name} ({InfoHash}) is kept: another torrent in the client has the same files, or may have")]
    private static partial void LogMayShare(ILogger logger, string name, string infoHash);

    [LoggerMessage(Level = LogLevel.Information, Message = "The torrent {Name} ({InfoHash}) was not added to the client when Wondarr added it, so it is somebody else's; it is left alone from now on")]
    private static partial void LogNotOurs(ILogger logger, string name, string infoHash);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The download client {Client} could not be reached; its finished torrents are checked again on the next run")]
    private static partial void LogUnreachable(ILogger logger, string client, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The torrent {InfoHash} could not be checked or removed; the next run tries again")]
    private static partial void LogFailed(ILogger logger, string infoHash, Exception exception);

    private enum Imported
    {
        No,
        Yes,

        /// <summary>The torrent is older than the rows, and a finished queue item may have been cleared since.</summary>
        Unknown,
    }

    private sealed record Decision(Outcome Outcome, DownloadClient? Client = null, TorrentInfo? Torrent = null, string? Reason = null);
}

/// <summary>Puts <c>RemoveFinishedTorrents</c> on the scheduler; the handler itself skips a run while the setting is off.</summary>
public sealed class TorrentScheduledTasks : IScheduledTaskSource
{
    /// <inheritdoc />
    public IReadOnlyList<ScheduledTaskDefinition> Tasks =>
    [
        new(RemoveFinishedTorrentsCommandHandler.CommandName, RemoveFinishedTorrentsCommandHandler.Interval),
    ];

    /// <inheritdoc />
    public IDisposable OnChange(Action listener)
    {
        ArgumentNullException.ThrowIfNull(listener);

        // The schedule does not depend on any setting.
        return NullDisposable.Instance;
    }

    private sealed class NullDisposable : IDisposable
    {
        public static readonly NullDisposable Instance = new();

        public void Dispose()
        {
        }
    }
}
