using Wondarr.Core.Importing;
using Wondarr.Core.Messaging;
using Wondarr.Core.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Wondarr.Core.MediaServers;

/// <summary>Tells Jellyfin, Navidrome and autopulse to scan what Wondarr has just changed.</summary>
public interface IMediaServerUpdater : ILibraryScanNotifier
{
    /// <summary>
    /// Gets the message of the last scan request that failed for one server, or <see langword="null"/>
    /// when the last one worked. Never carries a key, a password or a response body.
    /// </summary>
    /// <param name="server">The server.</param>
    string? GetLastError(MediaServerKind server);
}

/// <summary>
/// Asks a connected Jellyfin, Navidrome and autopulse to scan after files landed, were moved or were deleted,
/// the way <see cref="Plex.PlexLibraryUpdater"/> does for Plex.
/// </summary>
/// <remarks>
/// Requests are debounced — a scan is asked for <see cref="QuietPeriod"/> after the last import and no
/// later than <see cref="MaxDelay"/> after the first one waiting — and coalesced. Each server has its
/// own pending work, its own failure count and its own loop, so Jellyfin being down neither delays nor
/// repeats a scan of Navidrome. A failed request is retried after <see cref="RetryDelay"/>, and after
/// <see cref="MaxAttempts"/> failures in a row the batch is dropped; a refused credential is never
/// retried. Jellyfin gets one call carrying every folder (the library root past
/// <see cref="MaxFoldersPerLibrary"/> folders in one library); autopulse gets one request per folder,
/// under the same cap, since its trigger takes a single path; Navidrome gets a quick scan, held back
/// while one is already running because a scan requested then would be lost. Nothing here can fail an
/// import: the publisher only hands over a file id, and every failure is a log line and a health
/// warning.
/// </remarks>
public sealed partial class MediaServerUpdater : BackgroundService, IHandle<SongImportedEvent>, IMediaServerUpdater
{
    /// <summary>How long the import burst has to be quiet before a server is asked to scan.</summary>
    public static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(10);

    /// <summary>The longest a request waits for the imports to quieten down.</summary>
    public static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(60);

    /// <summary>The wait before a request that failed is tried again.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(60);

    /// <summary>The wait before Navidrome is asked again whether its running scan has finished.</summary>
    public static readonly TimeSpan ScanRecheckDelay = TimeSpan.FromSeconds(30);

    /// <summary>How many folders in one library are worth sending individually before its root is sent once.</summary>
    public const int MaxFoldersPerLibrary = 25;

    /// <summary>How many times in a row a request may fail before it is dropped.</summary>
    public const int MaxAttempts = 3;

    /// <summary>What the health page says when the failure was not a media server's own.</summary>
    public const string UnexpectedFailure = "The scan request failed; see the log";

    /// <summary>How many times Navidrome is found still scanning before the request is given up.</summary>
    public const int MaxScanLooks = 60;

    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;
    private readonly ILogger<MediaServerUpdater> _logger;
    private readonly ServerQueue _jellyfin = new(MediaServerKind.Jellyfin);
    private readonly ServerQueue _navidrome = new(MediaServerKind.Navidrome);
    private readonly ServerQueue _autopulse = new(MediaServerKind.Autopulse);

    /// <summary>Initialises a new instance of the <see cref="MediaServerUpdater"/> class.</summary>
    /// <param name="scopes">Creates the scope each scan reads the database and the clients in.</param>
    /// <param name="time">The clock the debounce is measured against.</param>
    /// <param name="logger">The log sink.</param>
    public MediaServerUpdater(
        IServiceScopeFactory scopes,
        TimeProvider time,
        ILogger<MediaServerUpdater> logger)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _scopes = scopes;
        _time = time;
        _logger = logger;
    }

    /// <summary>Whether a scan request is waiting to run for a server.</summary>
    /// <param name="server">The server.</param>
    public bool IsPending(MediaServerKind server)
    {
        var queue = QueueOf(server);

        lock (queue.Gate)
        {
            return queue.FirstPending is not null;
        }
    }

    /// <inheritdoc />
    public string? GetLastError(MediaServerKind server)
    {
        var queue = QueueOf(server);

        lock (queue.Gate)
        {
            return queue.LastError;
        }
    }

    /// <inheritdoc />
    public Task HandleAsync(SongImportedEvent message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        Request(fileId: message.SongFileId, folder: null);

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void RequestFolder(long libraryId, string localFolder)
    {
        // Nothing here may throw at the caller: adoption, the compact task and every delete call this
        // between their own steps.
        if (libraryId <= 0 || string.IsNullOrWhiteSpace(localFolder))
        {
            LogIgnored(_logger, libraryId);

            return;
        }

        Request(fileId: null, folder: (libraryId, localFolder));
    }

    /// <inheritdoc />
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(
            RunAsync(_jellyfin, stoppingToken),
            RunAsync(_navidrome, stoppingToken),
            RunAsync(_autopulse, stoppingToken));

    private ServerQueue QueueOf(MediaServerKind server) => server switch
    {
        MediaServerKind.Jellyfin => _jellyfin,
        MediaServerKind.Navidrome => _navidrome,
        _ => _autopulse,
    };

    /// <summary>Hands one request to every server's queue: which are connected is read when the scan runs.</summary>
    private void Request(long? fileId, (long LibraryId, string Folder)? folder)
    {
        Add(_jellyfin, fileId, folder);
        Add(_navidrome, fileId, folder);
        Add(_autopulse, fileId, folder);
    }

    private void Add(ServerQueue queue, long? fileId, (long LibraryId, string Folder)? folder)
    {
        lock (queue.Gate)
        {
            if (fileId is { } id)
            {
                queue.FileIds.Add(id);
            }

            if (folder is { } pair)
            {
                queue.Folders.Add(pair);
            }

            var now = _time.GetTimestamp();

            queue.FirstPending ??= now;
            queue.DueAt = Math.Max(
                Math.Min(now + Ticks(QuietPeriod), queue.FirstPending.Value + Ticks(MaxDelay)),
                queue.NotBefore);

            if (queue.Signal.CurrentCount == 0)
            {
                queue.Signal.Release();
            }
        }
    }

    /// <summary>One server's loop: sleeps until something is pending, waits until it is due, then sends it.</summary>
    private async Task RunAsync(ServerQueue queue, CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await queue.Signal.WaitAsync(stoppingToken).ConfigureAwait(false);

                while (NextWait(queue) is { } wait)
                {
                    if (wait > TimeSpan.Zero)
                    {
                        // Re-evaluated afterwards: a newer request may have moved the due time.
                        await Task.Delay(wait, _time, stoppingToken).ConfigureAwait(false);
                        continue;
                    }

                    await FlushAsync(queue, stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down; a pending scan is not worth delaying that for.
        }
    }

    private TimeSpan? NextWait(ServerQueue queue)
    {
        lock (queue.Gate)
        {
            if (queue.FirstPending is null)
            {
                return null;
            }

            var remaining = queue.DueAt - _time.GetTimestamp();

            if (remaining <= 0)
            {
                return TimeSpan.Zero;
            }

            // Rounded up to whole milliseconds: Task.Delay truncates, and a sub-millisecond wait would spin.
            return TimeSpan.FromMilliseconds(Math.Ceiling(remaining * 1000.0 / _time.TimestampFrequency));
        }
    }

    /// <summary>Keeps the work pending, due no earlier than <paramref name="delay"/> from now.</summary>
    private void RetryIn(ServerQueue queue, TimeSpan delay)
    {
        lock (queue.Gate)
        {
            var now = _time.GetTimestamp();

            queue.NotBefore = now + Ticks(delay);
            queue.FirstPending ??= now;
            queue.DueAt = Math.Max(queue.DueAt, queue.NotBefore);
        }
    }

    /// <summary>Sends what is waiting for one server. Never throws except for the shutdown.</summary>
    private async Task FlushAsync(ServerQueue queue, CancellationToken cancellationToken)
    {
        var (fileIds, folders) = TakePending(queue);

        try
        {
            using var scope = _scopes.CreateScope();

            if (queue.Kind == MediaServerKind.Jellyfin)
            {
                await FlushJellyfinAsync(queue, scope.ServiceProvider, fileIds, folders, cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (queue.Kind == MediaServerKind.Autopulse)
            {
                await FlushAutopulseAsync(queue, scope.ServiceProvider, fileIds, folders, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await FlushNavidromeAsync(queue, scope.ServiceProvider, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (MediaServerUnauthorizedException exception)
        {
            // A rejected credential is not going to be accepted a minute later; the batch goes.
            NoteUnauthorized(queue, exception.Message);
        }
        catch (Exception exception) when (IsRetryable(exception))
        {
            var reason = ReasonOf(queue, exception);

            if (FailBatch(queue))
            {
                Requeue(queue, fileIds, folders);
                NoteFailure(queue, reason, dropped: false);
                RetryIn(queue, RetryDelay);
            }
            else
            {
                NoteFailure(queue, reason, dropped: true);
            }
        }
        catch (Exception exception)
        {
            // Not a media server failure (a database or a programming fault): the host must not die of
            // it, and the batch is not retried because the same fault would repeat it.
            NoteFailure(queue, ReasonOf(queue, exception), dropped: true);
        }
    }

    private async Task FlushJellyfinAsync(
        ServerQueue queue,
        IServiceProvider services,
        List<long> fileIds,
        List<(long LibraryId, string Folder)> folders,
        CancellationToken cancellationToken)
    {
        if (fileIds.Count == 0 && folders.Count == 0)
        {
            return;
        }

        var connection = services.GetRequiredService<IMediaServerConnectionService>();
        var context = await connection.GetJellyfinContextAsync(cancellationToken).ConfigureAwait(false);

        if (context is null)
        {
            LogNoServer(_logger, queue.Kind);
            Forget(queue);

            return;
        }

        var database = services.GetRequiredService<WondarrDbContext>();
        var paths = await ResolvePathsAsync(database, context.Paths, "Jellyfin", fileIds, folders, cancellationToken)
            .ConfigureAwait(false);

        if (paths.Count > 0)
        {
            var client = services.GetRequiredService<IJellyfinClient>();

            await client.NotifyUpdatedAsync(context.Server, context.ApiKey, paths, cancellationToken)
                .ConfigureAwait(false);

            LogRequested(_logger, queue.Kind, paths.Count);
        }

        Succeeded(queue);
    }

    private async Task FlushAutopulseAsync(
        ServerQueue queue,
        IServiceProvider services,
        List<long> fileIds,
        List<(long LibraryId, string Folder)> folders,
        CancellationToken cancellationToken)
    {
        if (fileIds.Count == 0 && folders.Count == 0)
        {
            return;
        }

        var connection = services.GetRequiredService<IMediaServerConnectionService>();
        var context = await connection.GetAutopulseContextAsync(cancellationToken).ConfigureAwait(false);

        if (context is null)
        {
            LogNoServer(_logger, queue.Kind);
            Forget(queue);

            return;
        }

        var database = services.GetRequiredService<WondarrDbContext>();
        var paths = await ResolvePathsAsync(database, context.Paths, "autopulse", fileIds, folders, cancellationToken)
            .ConfigureAwait(false);

        if (paths.Count > 0)
        {
            var client = services.GetRequiredService<IAutopulseClient>();

            // One request per folder: the manual trigger takes a single path. A failure part-way retries
            // the whole batch, and autopulse queues a path it already holds only once.
            foreach (var path in paths)
            {
                await client.NotifyUpdatedAsync(context.Connection, path, cancellationToken).ConfigureAwait(false);
            }

            LogRequested(_logger, queue.Kind, paths.Count);
        }

        Succeeded(queue);
    }

    private async Task FlushNavidromeAsync(
        ServerQueue queue,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var connection = services.GetRequiredService<IMediaServerConnectionService>();
        var credentials = await connection.GetNavidromeContextAsync(cancellationToken).ConfigureAwait(false);

        if (credentials is null)
        {
            LogNoServer(_logger, queue.Kind);
            Forget(queue);

            return;
        }

        var client = services.GetRequiredService<INavidromeClient>();
        var status = await client.GetScanStatusAsync(credentials, cancellationToken).ConfigureAwait(false);

        if (status.Scanning)
        {
            // A scan requested now would be lost: keep the request and look again, without counting a failure.
            if (NoteScanLook(queue))
            {
                RetryIn(queue, ScanRecheckDelay);
            }
            else
            {
                NoteGaveUp(queue, "Navidrome was still scanning after 30 minutes");
            }

            return;
        }

        await client.StartScanAsync(credentials, cancellationToken).ConfigureAwait(false);

        LogRequested(_logger, queue.Kind, 1);
        Succeeded(queue);
    }

    /// <summary>
    /// Maps the folders to scan onto a server's paths: a song file that is gone is dropped, as is a
    /// library that no longer exists; the folders of one library collapse to its root when there are
    /// too many of them for a single call to stay specific.
    /// </summary>
    private async Task<IReadOnlyList<string>> ResolvePathsAsync(
        WondarrDbContext database,
        IReadOnlyDictionary<long, string> roots,
        string server,
        List<long> fileIds,
        List<(long LibraryId, string Folder)> folders,
        CancellationToken cancellationToken)
    {
        var byLibrary = new Dictionary<long, HashSet<string>>();

        if (fileIds.Count > 0)
        {
            var rows = await (from file in database.SongFiles
                              join song in database.Songs on file.SongId equals song.Id
                              where fileIds.Contains(file.Id)
                              select new { file.Path, song.LibraryId })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var row in rows)
            {
                AddFolder(byLibrary, row.LibraryId, Path.GetDirectoryName(row.Path));
            }
        }

        foreach (var (libraryId, folder) in folders)
        {
            AddFolder(byLibrary, libraryId, folder);
        }

        if (byLibrary.Count == 0)
        {
            return [];
        }

        var ids = byLibrary.Keys.ToList();
        var libraries = await database.Libraries
            .AsNoTracking()
            .Where(library => ids.Contains(library.Id) && library.RootPath != null && library.RootPath.Trim() != string.Empty)
            .OrderBy(library => library.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var paths = new List<string>();

        foreach (var library in libraries)
        {
            var root = roots.GetValueOrDefault(library.Id);
            var pending = byLibrary[library.Id];

            if (pending.Count > MaxFoldersPerLibrary)
            {
                LogTooManyFolders(_logger, server, library.Name, pending.Count);
                paths.Add(ServerPathMapper.ToServerPath(library.RootPath, root, library.RootPath));

                continue;
            }

            // Deleted folders are sent as they are: Jellyfin climbs a path that no longer exists to its
            // nearest existing parent, and autopulse hands the path on to the servers it scans.
            paths.AddRange(pending
                .OrderBy(folder => folder, StringComparer.Ordinal)
                .Select(folder => ServerPathMapper.ToServerPath(library.RootPath, root, folder)));
        }

        return [.. paths.Distinct(StringComparer.Ordinal)];
    }

    private static void AddFolder(Dictionary<long, HashSet<string>> byLibrary, long libraryId, string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        if (!byLibrary.TryGetValue(libraryId, out var folders))
        {
            folders = [];
            byLibrary[libraryId] = folders;
        }

        folders.Add(folder);
    }

    /// <summary>Empties the pending batch, so a request arriving during the send waits for the next one.</summary>
    private static (List<long> FileIds, List<(long LibraryId, string Folder)> Folders) TakePending(ServerQueue queue)
    {
        lock (queue.Gate)
        {
            queue.FirstPending = null;

            var fileIds = queue.FileIds.ToList();
            var folders = queue.Folders.ToList();

            queue.FileIds.Clear();
            queue.Folders.Clear();

            return (fileIds, folders);
        }
    }

    private static void Requeue(
        ServerQueue queue,
        IEnumerable<long> fileIds,
        IEnumerable<(long LibraryId, string Folder)> folders)
    {
        lock (queue.Gate)
        {
            foreach (var fileId in fileIds)
            {
                queue.FileIds.Add(fileId);
            }

            foreach (var folder in folders)
            {
                queue.Folders.Add(folder);
            }
        }
    }

    /// <summary>
    /// Counts one failure of the batch. Returns <see langword="false"/> once it has failed
    /// <see cref="MaxAttempts"/> times in a row, when it is dropped instead.
    /// </summary>
    private static bool FailBatch(ServerQueue queue)
    {
        lock (queue.Gate)
        {
            queue.BatchFailures++;

            if (queue.BatchFailures >= MaxAttempts)
            {
                queue.BatchFailures = 0;
                queue.ScanLooks = 0;

                return false;
            }

            return true;
        }
    }

    /// <summary>Records a request that went through: the health warning clears and the counts start again.</summary>
    private static void Succeeded(ServerQueue queue)
    {
        lock (queue.Gate)
        {
            queue.BatchFailures = 0;
            queue.ScanLooks = 0;
            queue.Failing = false;
            queue.LastError = null;
        }
    }

    /// <summary>The server is no longer connected: whatever failed before is moot.</summary>
    private static void Forget(ServerQueue queue)
    {
        lock (queue.Gate)
        {
            queue.BatchFailures = 0;
            queue.ScanLooks = 0;
            queue.Failing = false;
            queue.LastError = null;
        }
    }

    /// <summary>Counts one look that found Navidrome scanning. Returns <see langword="false"/> at the limit.</summary>
    private static bool NoteScanLook(ServerQueue queue)
    {
        lock (queue.Gate)
        {
            queue.ScanLooks++;

            if (queue.ScanLooks >= MaxScanLooks)
            {
                queue.ScanLooks = 0;

                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Remembers a failure for the health check. Only the first failure in a row is a warning while it
    /// keeps failing; a request dropped for good always warns, since that one is final.
    /// </summary>
    private void NoteFailure(ServerQueue queue, string reason, bool dropped)
    {
        bool first;

        lock (queue.Gate)
        {
            queue.LastError = reason;
            first = !queue.Failing;
            queue.Failing = true;
        }

        if (dropped)
        {
            LogDropped(_logger, queue.Kind, reason);
        }
        else if (first)
        {
            LogFailed(_logger, queue.Kind, reason);
        }
        else
        {
            LogStillFailing(_logger, queue.Kind, reason);
        }
    }

    /// <summary>Gives a request up without it having failed: Navidrome never finished scanning.</summary>
    private void NoteGaveUp(ServerQueue queue, string reason)
    {
        lock (queue.Gate)
        {
            queue.LastError = reason;
            queue.Failing = true;
        }

        LogDropped(_logger, queue.Kind, reason);
    }

    /// <summary>
    /// Remembers a credential the server refused. Nothing is retried, so this warns every time: it is
    /// a distinct, actionable state, not the repeated transport failure the one-warning rule is for.
    /// </summary>
    private void NoteUnauthorized(ServerQueue queue, string reason)
    {
        lock (queue.Gate)
        {
            queue.LastError = reason;
            queue.BatchFailures = 0;
            queue.ScanLooks = 0;
        }

        LogUnauthorized(_logger, queue.Kind, reason);
    }

    /// <summary>
    /// What the health page may show for a failure: a media server's own message carries no secret, but
    /// any other exception's text might (a connection string, a path), so it is logged and replaced.
    /// </summary>
    private string ReasonOf(ServerQueue queue, Exception exception)
    {
        if (exception is MediaServerException)
        {
            return exception.Message;
        }

        LogUnexpected(_logger, queue.Kind, exception);

        return UnexpectedFailure;
    }

    /// <summary>Whether a failure is worth another attempt: a failed request, not a fault of our own.</summary>
    private static bool IsRetryable(Exception exception) => exception is MediaServerException
        or HttpRequestException
        or TimeoutException
        or OperationCanceledException;

    private long Ticks(TimeSpan span) => (long)(span.TotalSeconds * _time.TimestampFrequency);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Asked {Server} to scan {Count} path(s)")]
    private static partial void LogRequested(ILogger logger, MediaServerKind server, int count);

    [LoggerMessage(Level = LogLevel.Debug, Message = "No {Server} server is connected; nothing to scan")]
    private static partial void LogNoServer(ILogger logger, MediaServerKind server);

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Count} folders changed in {Library}; sending its root to {Server} instead")]
    private static partial void LogTooManyFolders(ILogger logger, string server, string library, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A scan request to {Server} failed unexpectedly")]
    private static partial void LogUnexpected(ILogger logger, MediaServerKind server, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Ignored a media server scan request for library {LibraryId}: no folder")]
    private static partial void LogIgnored(ILogger logger, long libraryId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Server} did not scan: {Reason}; trying again in a minute")]
    private static partial void LogFailed(ILogger logger, MediaServerKind server, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Server} still did not scan: {Reason}")]
    private static partial void LogStillFailing(ILogger logger, MediaServerKind server, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Giving up on asking {Server} to scan: {Reason}")]
    private static partial void LogDropped(ILogger logger, MediaServerKind server, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Server} refused the request to scan: {Reason}; not trying again")]
    private static partial void LogUnauthorized(ILogger logger, MediaServerKind server, string reason);

    /// <summary>One server's pending work and failure bookkeeping.</summary>
    private sealed class ServerQueue(MediaServerKind kind)
    {
        public MediaServerKind Kind { get; } = kind;

        public Lock Gate { get; } = new();

        public SemaphoreSlim Signal { get; } = new(0, 1);

        // Song file ids are resolved to folders when the scan runs, so an import event costs no
        // database work on the publisher's thread. Navidrome scans the library and ignores the folders.
        public HashSet<long> FileIds { get; } = [];

        public HashSet<(long LibraryId, string Folder)> Folders { get; } = [];

        // Timestamps from TimeProvider.GetTimestamp(); FirstPending is null when nothing is waiting,
        // and NotBefore holds a retry back however many imports arrive in the meantime.
        public long? FirstPending { get; set; }

        public long DueAt { get; set; }

        public long NotBefore { get; set; }

        public int BatchFailures { get; set; }

        public int ScanLooks { get; set; }

        // Only the first failure in a row is a warning.
        public bool Failing { get; set; }

        public string? LastError { get; set; }
    }
}
