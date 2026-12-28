using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wondarr.Core.Domain;
using Wondarr.Core.Persistence;

namespace Wondarr.Sources.Torznab.Searching;

/// <summary>
/// Keeps the <c>added_torrent</c> rows: which torrents Wondarr itself added to a client. A write that
/// fails is logged and never fails the grab; the torrent is then simply not Wondarr's to remove.
/// </summary>
/// <remarks>
/// It also holds the one lock between a grab and <see cref="RemoveFinishedTorrentsCommandHandler"/>: a grab
/// looks a torrent up (or adds it) and writes its row under the lock, and the sweep makes its last check
/// and removes under it, so a torrent a grab has just found is never removed under it.
/// </remarks>
public sealed partial class AddedTorrentStore : IDisposable
{
    /// <summary>
    /// How far the client's added time may be from Wondarr's own add before the torrent is taken for somebody
    /// else's: the add and the row are not written at the same instant, nor by the same clock. Later, it was
    /// added again; earlier, it was there before (a client that is still starting may not list it yet).
    /// </summary>
    public static readonly TimeSpan ClientTimeMargin = TimeSpan.FromMinutes(10);

    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>The torrents whose added time has been offered to the database, so a poll does not write it each time.</summary>
    private readonly ConcurrentDictionary<(long ClientId, string InfoHash), byte> _clientTimeSeen = new();

    /// <summary>Initialises a new instance of the <see cref="AddedTorrentStore"/> class.</summary>
    /// <param name="scopes">Opens a scope per write, so a failed one leaves nothing in the grab's context.</param>
    /// <param name="time">The clock the rows are stamped with.</param>
    /// <param name="logger">One Warning per write that failed.</param>
    public AddedTorrentStore(IServiceScopeFactory scopes, TimeProvider time, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _scopes = scopes;
        _time = time;
        _logger = logger;
    }

    /// <summary>Waits for the lock; disposing the answer releases it.</summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    public async Task<IDisposable> LockAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        return new Held(_gate);
    }

    /// <summary>Writes down that Wondarr has just added the torrent; a row left from an earlier add starts again.</summary>
    /// <param name="clientId">The client it was added to.</param>
    /// <param name="infoHash">The torrent's info-hash.</param>
    public Task RecordAddedAsync(long clientId, string infoHash) => WriteAsync(infoHash, async (database, hash, now) =>
    {
        var row = await database.AddedTorrents
            .FirstOrDefaultAsync(entry => entry.DownloadClientId == clientId && entry.InfoHash == hash)
            .ConfigureAwait(false);

        if (row is null)
        {
            row = new AddedTorrent { DownloadClientId = clientId, InfoHash = hash };
            database.AddedTorrents.Add(row);
        }

        row.AddedAt = now;
        row.LastGrabbedAt = now;
        row.ClientAddedAt = null;
        row.Imported = false;

        await database.SaveChangesAsync().ConfigureAwait(false);
        _clientTimeSeen.TryRemove((clientId, hash), out _);
    });

    /// <summary>
    /// Writes down that a grab reuses the torrent; does nothing for one Wondarr did not add. Every client's row
    /// of it is written, because two client rows can point at one qBittorrent.
    /// </summary>
    /// <param name="infoHash">The torrent's info-hash.</param>
    public Task RecordReusedAsync(string infoHash) => WriteAsync(infoHash, (database, hash, now) =>
        database.AddedTorrents
            .Where(entry => entry.InfoHash == hash)
            .ExecuteUpdateAsync(update => update.SetProperty(entry => entry.LastGrabbedAt, now)));

    /// <summary>
    /// Writes down the client's own added time, the first time it is seen. A time that is not near Wondarr's
    /// add is not this torrent's and is not taken (<see cref="IsNearAdd"/>).
    /// </summary>
    /// <param name="clientId">The client it is in.</param>
    /// <param name="infoHash">The torrent's info-hash.</param>
    /// <param name="addedAt">The time the client reports.</param>
    public Task RecordClientTimeAsync(long clientId, string infoHash, DateTime addedAt)
    {
        if (_clientTimeSeen.ContainsKey((clientId, infoHash.ToLowerInvariant())))
        {
            return Task.CompletedTask;
        }

        var earliest = addedAt - ClientTimeMargin;
        var latest = addedAt + ClientTimeMargin;

        return WriteAsync(infoHash, async (database, hash, _) =>
        {
            await database.AddedTorrents
                .Where(entry => entry.DownloadClientId == clientId
                    && entry.InfoHash == hash
                    && entry.ClientAddedAt == null
                    && entry.AddedAt >= earliest
                    && entry.AddedAt <= latest)
                .ExecuteUpdateAsync(update => update.SetProperty(entry => entry.ClientAddedAt, addedAt))
                .ConfigureAwait(false);
            _clientTimeSeen.TryAdd((clientId, hash), 0);
        });
    }

    /// <summary>Whether the client's added time can be that of the torrent Wondarr added.</summary>
    /// <param name="row">The torrent's row.</param>
    /// <param name="addedAt">The time the client reports.</param>
    public static bool IsNearAdd(AddedTorrent row, DateTime addedAt)
    {
        ArgumentNullException.ThrowIfNull(row);

        return (addedAt - row.AddedAt).Duration() <= ClientTimeMargin;
    }

    /// <summary>Drops the row: the torrent is gone, or it is not the one Wondarr added any more.</summary>
    /// <param name="clientId">The client it was in.</param>
    /// <param name="infoHash">The torrent's info-hash.</param>
    public Task ForgetAsync(long clientId, string infoHash) => WriteAsync(infoHash, (database, hash, _) =>
        database.AddedTorrents
            .Where(entry => entry.DownloadClientId == clientId && entry.InfoHash == hash)
            .ExecuteDeleteAsync());

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();

    private async Task WriteAsync(string infoHash, Func<WondarrDbContext, string, DateTime, Task> write)
    {
        var hash = infoHash.ToLowerInvariant();

        try
        {
            var scope = _scopes.CreateAsyncScope();

            await using (scope.ConfigureAwait(false))
            {
                await write(scope.ServiceProvider.GetRequiredService<WondarrDbContext>(), hash, _time.GetUtcNow().UtcDateTime).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            LogWriteFailed(_logger, hash, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The record of the torrent {InfoHash} could not be written")]
    private static partial void LogWriteFailed(ILogger logger, string infoHash, Exception exception);

    private sealed class Held(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;

        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }
}
