using System.Globalization;
using System.Text.Json;
using Wondarr.Core.Albums;
using Wondarr.Core.Domain;
using Wondarr.Core.Identity;
using Wondarr.Core.Jobs;
using Wondarr.Core.Messaging;
using Wondarr.Core.Persistence;
using Wondarr.Core.Songs;
using Microsoft.EntityFrameworkCore;

namespace Wondarr.Core.Requests;

/// <summary>
/// The <c>AddRequest</c> command: adds an approved request's songs, then links them to it. The songs go
/// through the same services as an add from the UI, so search, verification and upgrades are the same.
/// When nothing could be added the request goes back to the owner with the reason.
/// </summary>
public sealed class AddRequestCommandHandler : ICommandHandler
{
    /// <summary>The command name.</summary>
    public const string CommandName = "AddRequest";

    private readonly WondarrDbContext _database;
    private readonly IIdentityResolver _identities;
    private readonly ISongService _songs;
    private readonly IAlbumService _albums;
    private readonly IRequestSettingsService _settings;
    private readonly IEventAggregator _events;
    private readonly RequestNotifier _notifier;
    private readonly TimeProvider _time;

    /// <summary>Initialises a new instance of the <see cref="AddRequestCommandHandler"/> class.</summary>
    /// <param name="database">The Wondarr database.</param>
    /// <param name="identities">Reads the full identity of each song.</param>
    /// <param name="songs">Adds songs.</param>
    /// <param name="albums">Adds an album's songs.</param>
    /// <param name="settings">The profile and library requested songs get.</param>
    /// <param name="events">Tells the owner's page.</param>
    /// <param name="notifier">Tells the notifications when the request comes back.</param>
    /// <param name="time">The clock.</param>
    public AddRequestCommandHandler(
        WondarrDbContext database,
        IIdentityResolver identities,
        ISongService songs,
        IAlbumService albums,
        IRequestSettingsService settings,
        IEventAggregator events,
        RequestNotifier notifier,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(identities);
        ArgumentNullException.ThrowIfNull(songs);
        ArgumentNullException.ThrowIfNull(albums);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(notifier);
        ArgumentNullException.ThrowIfNull(time);

        _database = database;
        _identities = identities;
        _songs = songs;
        _albums = albums;
        _settings = settings;
        _events = events;
        _notifier = notifier;
        _time = time;
    }

    /// <inheritdoc />
    public string Name => CommandName;

    /// <inheritdoc />
    public async Task<string?> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var requestId = ReadRequestId(context.Body);
        var request = await _database.MusicRequests
            .AsNoTracking()
            .Include(row => row.Items)
            .FirstOrDefaultAsync(row => row.Id == requestId, cancellationToken)
            .ConfigureAwait(false);

        if (request is not { State: MusicRequestState.Approved, AddedAt: null })
        {
            return "Nothing to add";
        }

        try
        {
            var missing = request.Items.Where(item => item.SongId is null).OrderBy(item => item.Position).ToList();
            var links = request.Kind == MusicRequestKind.Album
                ? await AddAlbumAsync(request, missing, context, cancellationToken).ConfigureAwait(false)
                : await AddSongsAsync(request, missing, cancellationToken).ConfigureAwait(false);

            if (links.Count == 0)
            {
                const string nothing = "No song could be added";
                await ReturnAsync(request, nothing).ConfigureAwait(false);

                return nothing;
            }

            await LinkAsync(requestId, links, missing.Count - links.Count, cancellationToken).ConfigureAwait(false);
            await _events.PublishAsync(new MusicRequestsChangedEvent(), cancellationToken).ConfigureAwait(false);

            return links.Count == 1 ? "Added 1 song" : $"Added {links.Count} songs";
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // A provider's own timeout is a cancellation too, so only this command's token tells them apart. When
            // that one fired Wondarr is stopping, and the next start (or the sweep) queues the add again.
            await ReturnAsync(
                request,
                exception is OperationCanceledException ? "A music service did not answer in time" : exception.Message)
                .ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Links the request to its songs and closes it, all or nothing: a request that comes back after a failure
    /// here still has every song to link, and finds them already added.
    /// </summary>
    private async Task LinkAsync(
        long requestId,
        IReadOnlyDictionary<long, long> links,
        int failed,
        CancellationToken cancellationToken)
    {
        foreach (var songId in links.Values.Distinct())
        {
            // A song that was here but not wanted is what somebody asked for now.
            if (await _database.Songs
                .AnyAsync(song => song.Id == songId && !song.Monitored && song.File == null, cancellationToken)
                .ConfigureAwait(false))
            {
                await _songs.UpdateAsync(songId, monitored: true, qualityProfileId: null, cancellationToken).ConfigureAwait(false);
            }
        }

        var message = failed == 0 ? null : failed == 1 ? "1 song could not be added" : $"{failed} songs could not be added";
        var now = _time.GetUtcNow().UtcDateTime;
        var transaction = await _database.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (transaction.ConfigureAwait(false))
        {
            foreach (var (itemId, songId) in links)
            {
                await _database.MusicRequestItems
                    .Where(item => item.Id == itemId)
                    .ExecuteUpdateAsync(set => set.SetProperty(item => item.SongId, (long?)songId), cancellationToken)
                    .ConfigureAwait(false);
            }

            // The week counts what was added, so asking again for what failed is not counted twice.
            await _database.MusicRequests
                .Where(row => row.Id == requestId)
                .ExecuteUpdateAsync(
                    set => set
                        .SetProperty(row => row.AddedAt, (DateTime?)now)
                        .SetProperty(row => row.SongCount, links.Count)
                        .SetProperty(row => row.Message, message)
                        .SetProperty(row => row.UpdatedAt, now),
                    cancellationToken)
                .ConfigureAwait(false);

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Adds the songs of a song or artist request as one batch.</summary>
    /// <returns>The library song of each item that has one now.</returns>
    private async Task<IReadOnlyDictionary<long, long>> AddSongsAsync(
        MusicRequest request,
        List<MusicRequestItem> missing,
        CancellationToken cancellationToken)
    {
        var settings = await _settings.GetAsync(cancellationToken).ConfigureAwait(false);
        var found = new List<(MusicRequestItem Item, SongIdentity Identity)>();

        foreach (var item in missing)
        {
            if (await IdentifyAsync(request, item, cancellationToken).ConfigureAwait(false) is { } identity)
            {
                found.Add((item, identity));
            }
        }

        var results = await _songs
            .AddIdentitiesAsync(
                [.. found.Select(row => row.Identity)],
                new SongAddOptions
                {
                    QualityProfileId = settings.QualityProfileId,
                    LibraryId = settings.LibraryId,
                    AddedBy = AddedBy(request.Id),
                    IsolateFailures = true,
                },
                cancellationToken)
            .ConfigureAwait(false);

        // The results come back in the order of the identities.
        return found
            .Zip(results)
            .Where(pair => pair.Second.Outcome != SongAddOutcome.Failed)
            .ToDictionary(pair => pair.First.Item.Id, pair => pair.Second.Song.Id);
    }

    /// <summary>
    /// The identity of one item. A top track is only a Deezer id, so it is resolved the way an import list's is,
    /// to the MusicBrainz recording when there is one; a song somebody picked is taken as picked.
    /// </summary>
    private async Task<SongIdentity?> IdentifyAsync(
        MusicRequest request,
        MusicRequestItem item,
        CancellationToken cancellationToken)
    {
        if (request.Kind == MusicRequestKind.Artist && item.DeezerId is { } deezerId)
        {
            var link = string.Create(CultureInfo.InvariantCulture, $"https://www.deezer.com/track/{deezerId}");

            return (await _identities.ResolveAsync(link, cancellationToken).ConfigureAwait(false)).Identity;
        }

        return await _identities
            .GetIdentityAsync(item.MbRecordingId, item.DeezerId, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Adds an album's missing songs, pinned to the release the request named.</summary>
    /// <returns>The library song of each item that has one now.</returns>
    private async Task<IReadOnlyDictionary<long, long>> AddAlbumAsync(
        MusicRequest request,
        List<MusicRequestItem> missing,
        CommandContext context,
        CancellationToken cancellationToken)
    {
        var settings = await _settings.GetAsync(cancellationToken).ConfigureAwait(false);
        var album = new AlbumRef(request.Source, request.ReleaseId ?? request.SourceId);

        await _albums
            .AddAsync(
                new AlbumAddRequest
                {
                    Album = album,
                    TrackKeys = [.. missing.Select(KeyOf)],
                    LibraryId = settings.LibraryId,
                    QualityProfileId = settings.QualityProfileId,
                    AddedBy = AddedBy(request.Id),
                },
                context.ReportProgressAsync,
                cancellationToken)
            .ConfigureAwait(false);

        // The add reports counts only. The tracklist is cached and names the library's copy of every track.
        var tracks = await _albums.GetTracklistAsync(album, cancellationToken).ConfigureAwait(false) ?? [];
        var links = new Dictionary<long, long>();

        foreach (var item in missing)
        {
            var track = tracks.FirstOrDefault(candidate => candidate.SongId is not null
                && ((item.MbRecordingId is not null
                        && string.Equals(candidate.MbRecordingId, item.MbRecordingId, StringComparison.OrdinalIgnoreCase))
                    || (item.DeezerId is not null && candidate.DeezerTrackId == item.DeezerId)));

            if (track?.SongId is { } songId)
            {
                links[item.Id] = songId;
            }
        }

        return links;
    }

    /// <summary>Puts a request nothing came of back in front of the owner.</summary>
    private async Task ReturnAsync(MusicRequest request, string message)
    {
        await MusicRequestService.ReturnToOwnerAsync(_database, request.Id, message, _time).ConfigureAwait(false);
        await _notifier.SubmittedAsync(request.RequesterId, request.Id).ConfigureAwait(false);
        await _events.PublishAsync(new MusicRequestsChangedEvent(), CancellationToken.None).ConfigureAwait(false);
    }

    private static string AddedBy(long requestId) => string.Create(CultureInfo.InvariantCulture, $"request:{requestId}");

    private static string KeyOf(MusicRequestItem item) =>
        item.MbRecordingId ?? item.DeezerId!.Value.ToString(CultureInfo.InvariantCulture);

    private static long ReadRequestId(string? body)
    {
        if (!string.IsNullOrWhiteSpace(body))
        {
            using var document = JsonDocument.Parse(body);

            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("requestId", out var id)
                && id.TryGetInt64(out var value))
            {
                return value;
            }
        }

        throw new ArgumentException("An AddRequest command needs a body with the requestId.");
    }
}
