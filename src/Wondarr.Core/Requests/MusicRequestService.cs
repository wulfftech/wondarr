using System.Globalization;
using System.Text.Json;
using Wondarr.Core.Albums;
using Wondarr.Core.Domain;
using Wondarr.Core.Jobs;
using Wondarr.Core.Messaging;
using Wondarr.Core.Paging;
using Wondarr.Core.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Wondarr.Core.Requests;

/// <summary>What a request reads as. Everything after the owner's answer comes from the songs.</summary>
public enum RequestStatus
{
    /// <summary>Waiting for the owner.</summary>
    Requested,

    /// <summary>Accepted, and not in Wondarr yet.</summary>
    Approved,

    /// <summary>In Wondarr, with songs still without a file.</summary>
    Searching,

    /// <summary>Every song of the request has a file.</summary>
    Available,

    /// <summary>Every song that could be added has a file, and at least one is not in Wondarr.</summary>
    Partial,

    /// <summary>Turned down.</summary>
    Declined,

    /// <summary>Added, and every song has been deleted since.</summary>
    Removed,
}

/// <summary>A request and what it reads as.</summary>
/// <param name="Request">The request, without its songs.</param>
/// <param name="RequesterName">Who asked.</param>
/// <param name="Status">What it reads as.</param>
/// <param name="Have">How many of its songs have a file.</param>
/// <param name="Total">How many songs it asks for, those that could not be added included.</param>
/// <param name="Incomplete">Whether the add is over and a song is not in Wondarr, so it can be asked for again.</param>
public sealed record RequestView(
    MusicRequest Request,
    string RequesterName,
    RequestStatus Status,
    int Have,
    int Total,
    bool Incomplete);

/// <summary>How asking for something ended.</summary>
public abstract record RequestOutcome
{
    /// <summary>The request was made, or the requester already had it.</summary>
    /// <param name="View">The request.</param>
    /// <param name="IsNew">Whether this call made it.</param>
    public sealed record Accepted(RequestView View, bool IsNew) : RequestOutcome;

    /// <summary>Nothing to add: every song is held or wanted already.</summary>
    /// <param name="Status"><see cref="RequestStatus.Available"/> or <see cref="RequestStatus.Searching"/>.</param>
    public sealed record AlreadyHeld(RequestStatus Status) : RequestOutcome;

    /// <summary>The request would pass the weekly limit.</summary>
    /// <param name="Songs">How many songs it adds.</param>
    /// <param name="Left">How many the requester has left.</param>
    public sealed record OverLimit(int Songs, int Left) : RequestOutcome;

    /// <summary>The provider does not know it, or it has no songs.</summary>
    public sealed record NotFound : RequestOutcome;

    /// <summary>The owner turned the requester's access off while the request was being looked up.</summary>
    public sealed record Refused : RequestOutcome;
}

/// <summary>Something to look up the status of: one search result.</summary>
/// <param name="Kind">What it is.</param>
/// <param name="Source">Its provider.</param>
/// <param name="Id">Its id there.</param>
/// <param name="DeezerId">A song's Deezer id, when it has one beside a recording MBID.</param>
public sealed record RequestLookup(MusicRequestKind Kind, string Source, string Id, long? DeezerId = null);

/// <summary>Makes, settles and lists requests (ADR-0015).</summary>
public interface IMusicRequestService
{
    /// <summary>
    /// Asks for something on a requester's behalf. What it names, how many songs it is and whether it fits the
    /// limit are worked out here; the caller only names an id.
    /// </summary>
    /// <param name="requesterId">Who asks.</param>
    /// <param name="kind">What is asked for.</param>
    /// <param name="source"><c>musicbrainz</c> or <c>deezer</c>.</param>
    /// <param name="id">The id at that provider.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <exception cref="ArgumentException">The source or the id cannot be one.</exception>
    Task<RequestOutcome> CreateAsync(
        long requesterId,
        MusicRequestKind kind,
        string source,
        string id,
        CancellationToken cancellationToken);

    /// <summary>One requester's requests, newest first, without those whose songs were deleted.</summary>
    /// <param name="requesterId">Whose.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<IReadOnlyList<RequestView>> ListForAsync(long requesterId, CancellationToken cancellationToken);

    /// <summary>What a requester may still ask for.</summary>
    /// <param name="requesterId">Who.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<RequestAllowance> GetAllowanceAsync(long requesterId, CancellationToken cancellationToken);

    /// <summary>Takes back a request that still waits for the owner.</summary>
    /// <param name="requesterId">Who asked; another person's request is never found.</param>
    /// <param name="id">The request.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>Whether there was one to take back.</returns>
    Task<bool> CancelAsync(long requesterId, long id, CancellationToken cancellationToken);

    /// <summary>What each search result reads as for a requester; a result with no entry can be requested.</summary>
    /// <param name="requesterId">Who searched.</param>
    /// <param name="results">The results, at most a page of them.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<IReadOnlyDictionary<RequestLookup, RequestStatus>> GetStatusesAsync(
        long requesterId,
        IReadOnlyList<RequestLookup> results,
        CancellationToken cancellationToken);

    /// <summary>Everyone's requests, newest first.</summary>
    /// <param name="paging">The page.</param>
    /// <param name="pending">Whether to list the ones waiting for the owner, or the settled ones.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<PagedResult<RequestView>> GetPageAsync(PagingSpec paging, bool pending, CancellationToken cancellationToken);

    /// <summary>How many requests wait for the owner.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<int> CountPendingAsync(CancellationToken cancellationToken);

    /// <summary>Settles a request, and everyone else's waiting request for the same thing.</summary>
    /// <param name="id">The request.</param>
    /// <param name="approve">Whether to approve or decline.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>Whether the request was waiting.</returns>
    Task<bool> SettleAsync(long id, bool approve, CancellationToken cancellationToken);
}

/// <summary>Makes the limit check and the insert one step, for every request in the process.</summary>
public sealed class RequestGate : IDisposable
{
    internal SemaphoreSlim Semaphore { get; } = new(1, 1);

    /// <inheritdoc />
    public void Dispose() => Semaphore.Dispose();
}

/// <summary>The default <see cref="IMusicRequestService"/>.</summary>
public sealed class MusicRequestService : IMusicRequestService
{
    private readonly WondarrDbContext _database;
    private readonly IRequestTargetResolver _targets;
    private readonly ICommandQueue _commands;
    private readonly IEventAggregator _events;
    private readonly RequestNotifier _notifier;
    private readonly RequestGate _gate;
    private readonly TimeProvider _time;

    /// <summary>Initialises a new instance of the <see cref="MusicRequestService"/> class.</summary>
    /// <param name="database">The Wondarr database.</param>
    /// <param name="targets">Looks up what a request names.</param>
    /// <param name="commands">Runs the add once a request is approved.</param>
    /// <param name="events">Tells the owner's page.</param>
    /// <param name="notifier">Tells the notifications, within reason.</param>
    /// <param name="gate">Makes the limit check and the insert one step.</param>
    /// <param name="time">The clock.</param>
    public MusicRequestService(
        WondarrDbContext database,
        IRequestTargetResolver targets,
        ICommandQueue commands,
        IEventAggregator events,
        RequestNotifier notifier,
        RequestGate gate,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(notifier);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(time);

        _database = database;
        _targets = targets;
        _commands = commands;
        _events = events;
        _notifier = notifier;
        _gate = gate;
        _time = time;
    }

    /// <inheritdoc />
    public async Task<RequestOutcome> CreateAsync(
        long requesterId,
        MusicRequestKind kind,
        string source,
        string id,
        CancellationToken cancellationToken)
    {
        var sourceId = CheckId(kind, source, id);

        // Asked twice (a double tap, a second tab): the answer is the request they have, with no lookup.
        if (await FindOwnAsync(requesterId, kind, source, sourceId, cancellationToken).ConfigureAwait(false) is { } own)
        {
            return new RequestOutcome.Accepted(own, IsNew: false);
        }

        var target = await _targets.ResolveAsync(kind, source, sourceId, cancellationToken).ConfigureAwait(false);

        if (target is null)
        {
            return new RequestOutcome.NotFound();
        }

        var songs = target.Songs.Count(song => song.HeldSongId is null);

        if (songs == 0)
        {
            return new RequestOutcome.AlreadyHeld(
                target.Songs.All(song => song.HasFile) ? RequestStatus.Available : RequestStatus.Searching);
        }

        MusicRequest request;

        // The lookup above can take seconds; two requests that raced through it are counted one after the other.
        await _gate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (await FindOwnAsync(requesterId, kind, source, sourceId, cancellationToken).ConfigureAwait(false) is { } raced)
            {
                return new RequestOutcome.Accepted(raced, IsNew: false);
            }

            // Read here, not from the session: the owner may have changed the limit or the approval meanwhile.
            var requester = await _database.Requesters
                .AsNoTracking()
                .FirstAsync(row => row.Id == requesterId, cancellationToken)
                .ConfigureAwait(false);

            if (!requester.Enabled)
            {
                return new RequestOutcome.Refused();
            }

            var allowance = await GetAllowanceAsync(requesterId, cancellationToken).ConfigureAwait(false);

            if (allowance.Left is { } left && songs > left)
            {
                return new RequestOutcome.OverLimit(songs, left);
            }

            var auto = requester.Approval == RequestApproval.Auto;
            request = new MusicRequest
            {
                RequesterId = requesterId,
                Kind = kind,
                Source = source,
                SourceId = sourceId,
                ReleaseId = target.ReleaseId,
                Title = target.Title,
                ArtistCredit = target.ArtistCredit,
                CoverUrl = target.CoverUrl,
                SongCount = songs,
                State = auto ? MusicRequestState.Approved : MusicRequestState.Requested,
                DecidedAt = auto ? _time.GetUtcNow().UtcDateTime : null,
                Items =
                [
                    .. target.Songs.Select((song, position) => new MusicRequestItem
                    {
                        Position = position,
                        Title = song.Title,
                        MbRecordingId = song.MbRecordingId,
                        DeezerId = song.DeezerId,
                        SongId = song.HeldSongId,
                    }),
                ],
            };

            _database.MusicRequests.Add(request);

            // From here on the caller may go away: the request is made, and what follows from it must happen.
            await _database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _gate.Semaphore.Release();
        }

        if (request.State == MusicRequestState.Approved)
        {
            try
            {
                await QueueAddAsync(request.Id).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // It waits for the owner now, which is an answer; the requester has nothing to do about it.
                await _notifier.SubmittedAsync(requesterId, request.Id).ConfigureAwait(false);
            }
        }
        else
        {
            await _notifier.SubmittedAsync(requesterId, request.Id).ConfigureAwait(false);
        }

        await ChangedAsync().ConfigureAwait(false);

        var views = await ViewAsync(_database.MusicRequests.Where(row => row.Id == request.Id), CancellationToken.None)
            .ConfigureAwait(false);

        return new RequestOutcome.Accepted(views[0], IsNew: true);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RequestView>> ListForAsync(long requesterId, CancellationToken cancellationToken)
    {
        var views = await ViewAsync(
            _database.MusicRequests
                .Where(request => request.RequesterId == requesterId)
                .OrderByDescending(request => request.CreatedAt)
                .ThenByDescending(request => request.Id),
            cancellationToken).ConfigureAwait(false);

        // One that was asked for again, because some songs could not be added, is shown as the newer request.
        return
        [
            .. views
                .Where(view => view.Status != RequestStatus.Removed)
                .Where(view => !view.Incomplete || !views.Any(newer => newer.Request.Id > view.Request.Id
                    && newer.Status != RequestStatus.Declined
                    && newer.Request.Kind == view.Request.Kind
                    && newer.Request.Source == view.Request.Source
                    && newer.Request.SourceId == view.Request.SourceId)),
        ];
    }

    /// <inheritdoc />
    public async Task<RequestAllowance> GetAllowanceAsync(long requesterId, CancellationToken cancellationToken)
    {
        var limit = await _database.Requesters
            .Where(row => row.Id == requesterId)
            .Select(row => row.WeeklySongLimit)
            .FirstAsync(cancellationToken)
            .ConfigureAwait(false);

        return new RequestAllowance(
            limit,
            await RequestAllowance.UsedAsync(_database, requesterId, _time, cancellationToken).ConfigureAwait(false));
    }

    /// <inheritdoc />
    public async Task<bool> CancelAsync(long requesterId, long id, CancellationToken cancellationToken)
    {
        // One conditional delete, so an approval at the same moment and the cancel cannot both win.
        var removed = await _database.MusicRequests
            .Where(request => request.Id == id
                && request.RequesterId == requesterId
                && request.State == MusicRequestState.Requested)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);

        if (removed > 0)
        {
            await ChangedAsync().ConfigureAwait(false);
        }

        return removed > 0;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<RequestLookup, RequestStatus>> GetStatusesAsync(
        long requesterId,
        IReadOnlyList<RequestLookup> results,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(results);

        var statuses = new Dictionary<RequestLookup, RequestStatus>();

        if (results.Count == 0)
        {
            return statuses;
        }

        var ids = results.Select(result => result.Id).ToList();
        var own = await ViewAsync(
            _database.MusicRequests.Where(request => request.RequesterId == requesterId
                && request.State != MusicRequestState.Declined
                && ids.Contains(request.SourceId)),
            cancellationToken).ConfigureAwait(false);

        foreach (var view in own.Where(view => view.Status != RequestStatus.Removed && !view.Incomplete))
        {
            foreach (var result in results.Where(result => result.Kind == view.Request.Kind
                && result.Source == view.Request.Source
                && result.Id == view.Request.SourceId))
            {
                statuses[result] = view.Status;
            }
        }

        // A song's place in the library needs no lookup; an album's or an artist's does, so that waits for the request.
        var songs = results.Where(result => result.Kind == MusicRequestKind.Song).ToList();
        var recordingIds = songs
            .Where(song => song.Source == AlbumRef.MusicBrainzSource)
            .Select(song => song.Id)
            .ToList();
        var deezerIds = songs.Select(DeezerIdOf).OfType<long>().Select(id => (long?)id).ToList();

        var held = await _database.Songs
            .AsNoTracking()
            .Where(song => (song.MbRecordingId != null && recordingIds.Contains(song.MbRecordingId))
                || (song.DeezerId != null && deezerIds.Contains(song.DeezerId)))
            .Where(song => song.File != null || song.Monitored)
            .Select(song => new { song.MbRecordingId, song.DeezerId, HasFile = song.File != null })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var song in songs)
        {
            var match = held.Find(row =>
                (song.Source == AlbumRef.MusicBrainzSource && row.MbRecordingId == song.Id)
                || (row.DeezerId is not null && row.DeezerId == DeezerIdOf(song)));

            if (match is not null)
            {
                statuses[song] = match.HasFile ? RequestStatus.Available : RequestStatus.Searching;
            }
        }

        return statuses;
    }

    /// <inheritdoc />
    public async Task<PagedResult<RequestView>> GetPageAsync(
        PagingSpec paging,
        bool pending,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(paging);

        var query = _database.MusicRequests
            .Where(request => (request.State == MusicRequestState.Requested) == pending);
        var total = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var views = await ViewAsync(
            query
                .OrderByDescending(request => request.CreatedAt)
                .ThenByDescending(request => request.Id)
                .Skip(paging.Skip)
                .Take(paging.PageSize),
            cancellationToken).ConfigureAwait(false);

        return new PagedResult<RequestView>(views, total);
    }

    /// <inheritdoc />
    public Task<int> CountPendingAsync(CancellationToken cancellationToken) =>
        _database.MusicRequests.CountAsync(request => request.State == MusicRequestState.Requested, cancellationToken);

    /// <inheritdoc />
    public async Task<bool> SettleAsync(long id, bool approve, CancellationToken cancellationToken)
    {
        var request = await _database.MusicRequests
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == id, cancellationToken)
            .ConfigureAwait(false);

        if (request is not { State: MusicRequestState.Requested })
        {
            return false;
        }

        var same = await _database.MusicRequests
            .Where(row => row.State == MusicRequestState.Requested
                && row.Kind == request.Kind
                && row.Source == request.Source
                && row.SourceId == request.SourceId)
            .OrderBy(row => row.Id)
            .Select(row => row.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var state = approve ? MusicRequestState.Approved : MusicRequestState.Declined;
        var now = _time.GetUtcNow().UtcDateTime;
        var settled = false;

        // The caller may go away from here on: a settled request without its add would wait for ever.
        foreach (var row in same)
        {
            // Conditional, so two clicks (or a cancel) settle each request once.
            var changed = await _database.MusicRequests
                .Where(candidate => candidate.Id == row && candidate.State == MusicRequestState.Requested)
                .ExecuteUpdateAsync(
                    set => set
                        .SetProperty(candidate => candidate.State, state)
                        .SetProperty(candidate => candidate.DecidedAt, (DateTime?)now)
                        .SetProperty(candidate => candidate.Message, (string?)null)
                        .SetProperty(candidate => candidate.UpdatedAt, now),
                    CancellationToken.None)
                .ConfigureAwait(false);

            if (changed == 0)
            {
                continue;
            }

            settled |= row == id;

            if (approve)
            {
                await QueueAddAsync(row).ConfigureAwait(false);
            }
        }

        await ChangedAsync().ConfigureAwait(false);

        return settled;
    }

    /// <summary>
    /// Queues the add of a request that was just approved. When that fails the request waits for the owner
    /// again, so nothing stays approved with nothing behind it.
    /// </summary>
    private async Task QueueAddAsync(long id)
    {
        try
        {
            await EnqueueAddAsync(_commands, id, CommandTrigger.Manual, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await ReturnToOwnerAsync(_database, id, "The add could not be queued", _time).ConfigureAwait(false);
            await ChangedAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Puts an approved request that was not added back in front of the owner, with the reason.</summary>
    internal static Task<int> ReturnToOwnerAsync(WondarrDbContext database, long id, string message, TimeProvider time)
    {
        var now = time.GetUtcNow().UtcDateTime;

        return database.MusicRequests
            .Where(row => row.Id == id && row.State == MusicRequestState.Approved && row.AddedAt == null)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(row => row.State, MusicRequestState.Requested)
                    .SetProperty(row => row.DecidedAt, (DateTime?)null)
                    .SetProperty(row => row.Message, message)
                    .SetProperty(row => row.UpdatedAt, now),
                CancellationToken.None);
    }

    private Task ChangedAsync() => _events.PublishAsync(new MusicRequestsChangedEvent(), CancellationToken.None);

    /// <summary>Queues the add of an approved request.</summary>
    internal static Task<CommandRecord> EnqueueAddAsync(
        ICommandQueue commands,
        long requestId,
        CommandTrigger trigger,
        CancellationToken cancellationToken) =>
        commands.EnqueueAsync(
            AddRequestCommandHandler.CommandName,
            JsonSerializer.Serialize(new { name = AddRequestCommandHandler.CommandName, requestId }),
            trigger,
            cancellationToken);

    /// <summary>Checks that an id can be one, and gives it the spelling it is stored and compared in.</summary>
    private static string CheckId(MusicRequestKind kind, string source, string id)
    {
        if (source == AlbumRef.MusicBrainzSource
            && kind != MusicRequestKind.Artist
            && Guid.TryParseExact(id, "D", out var mbid))
        {
            return mbid.ToString("D");
        }

        return source == AlbumRef.DeezerSource
            && long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var deezerId)
            && deezerId > 0
            ? deezerId.ToString(CultureInfo.InvariantCulture)
            : throw new ArgumentException("That is not something Wondarr can look up.", nameof(id));
    }

    private static long? DeezerIdOf(RequestLookup song) =>
        song.Source == AlbumRef.DeezerSource
        && long.TryParse(song.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? id
            : song.DeezerId;

    /// <summary>
    /// The requester's own live request for this, if any: not declined, its songs not all deleted, and none of
    /// them left out. One with songs left out can be asked for again.
    /// </summary>
    private async Task<RequestView?> FindOwnAsync(
        long requesterId,
        MusicRequestKind kind,
        string source,
        string sourceId,
        CancellationToken cancellationToken)
    {
        var views = await ViewAsync(
            _database.MusicRequests.Where(request => request.RequesterId == requesterId
                && request.State != MusicRequestState.Declined
                && request.Kind == kind
                && request.Source == source
                && request.SourceId == sourceId),
            cancellationToken).ConfigureAwait(false);

        return views.FirstOrDefault(view => view.Status != RequestStatus.Removed && !view.Incomplete);
    }

    /// <summary>Reads requests with what they read as, in the query's order.</summary>
    private static async Task<IReadOnlyList<RequestView>> ViewAsync(
        IQueryable<MusicRequest> query,
        CancellationToken cancellationToken)
    {
        var rows = await query
            .AsNoTracking()
            .Select(request => new
            {
                Request = request,
                request.Requester.Name,
                Total = request.Items.Count,
                Linked = request.Items.Count(item => item.SongId != null),
                Have = request.Items.Count(item => item.Song != null && item.Song.File != null),
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return
        [
            .. rows.Select(row => new RequestView(
                row.Request,
                row.Name,
                StatusOf(row.Request, row.Have, row.Linked, row.Total),
                row.Have,
                row.Total,
                row.Request is { State: MusicRequestState.Approved, AddedAt: not null } && row.Linked < row.Total)),
        ];
    }

    private static RequestStatus StatusOf(MusicRequest request, int have, int linked, int total) => request.State switch
    {
        MusicRequestState.Requested => RequestStatus.Requested,
        MusicRequestState.Declined => RequestStatus.Declined,
        _ when request.AddedAt is null => RequestStatus.Approved,
        _ when linked == 0 => RequestStatus.Removed,
        _ when have < linked => RequestStatus.Searching,
        _ => linked == total ? RequestStatus.Available : RequestStatus.Partial,
    };
}
