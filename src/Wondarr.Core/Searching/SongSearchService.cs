using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wondarr.Core.Blocklisting;
using Wondarr.Core.Decisions;
using Wondarr.Core.Domain;
using Wondarr.Core.History;
using Wondarr.Core.Importing;
using Wondarr.Core.Messaging;
using Wondarr.Core.Metadata;
using Wondarr.Core.Persistence;
using Wondarr.Core.Profiles;
using Wondarr.Core.References;
using Wondarr.Core.Songs;
using Wondarr.Core.Sources;

namespace Wondarr.Core.Searching;

/// <summary>How one <see cref="ISongSearchService.SearchAsync"/> call ended.</summary>
/// <param name="SearchRunId">The run that was recorded, or 0 when no run was opened (already downloading).</param>
/// <param name="Outcome">How the run ended.</param>
/// <param name="Decisions">Every candidate the run saw, in the engine's order (accepted first, best first).</param>
/// <param name="QueueItemId">The grab that was started, when one was.</param>
/// <param name="Message">A human-readable note: why nothing was accepted, or why no source answered.</param>
public sealed record SongSearchResult(
    long SearchRunId,
    SearchOutcome Outcome,
    IReadOnlyList<CandidateDecision> Decisions,
    long? QueueItemId,
    string? Message)
{
    /// <summary>
    /// Gets a value indicating whether the search waited for a download slot for the whole
    /// <see cref="SearchOptions.SlotWaitMinutes"/> and never got one. That is not a failed search: the
    /// command that ran it completes, and the song stays wanted for the next Missing Search.
    /// </summary>
    public bool SlotWaitExpired { get; init; }

    /// <summary>
    /// Gets a value indicating whether the song no longer needed the grab by the time a slot freed (it met
    /// its cutoff, was linked to a reference file or was removed while the search waited). Also not a failed
    /// search: the command completes, and the run is recorded as <see cref="SearchOutcome.Cancelled"/>.
    /// </summary>
    public bool SatisfiedDuringWait { get; init; }
}

/// <summary>A candidate could not be handed to its download client.</summary>
public sealed class GrabFailedException : Exception
{
    /// <summary>Initialises a new instance of the <see cref="GrabFailedException"/> class.</summary>
    public GrabFailedException()
        : this("The grab failed.")
    {
    }

    /// <summary>Initialises a new instance of the <see cref="GrabFailedException"/> class.</summary>
    /// <param name="message">What went wrong.</param>
    public GrabFailedException(string message)
        : base(message)
    {
    }

    /// <summary>Initialises a new instance of the <see cref="GrabFailedException"/> class.</summary>
    /// <param name="message">What went wrong.</param>
    /// <param name="innerException">The failure behind this one.</param>
    public GrabFailedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Gets a value indicating whether the candidate's download link was cleared or has expired, so only a new search can get it.</summary>
    public bool LinkGone { get; init; }
}

/// <summary>
/// The song already has a download in flight, so this grab would be a second one for the same song.
/// The database enforces it (one active queue item per song); the pre-checks only report it early.
/// </summary>
public sealed class AlreadyDownloadingException : Exception
{
    /// <summary>Initialises a new instance of the <see cref="AlreadyDownloadingException"/> class.</summary>
    public AlreadyDownloadingException()
        : this("The song already has a download in flight.")
    {
    }

    /// <summary>Initialises a new instance of the <see cref="AlreadyDownloadingException"/> class.</summary>
    /// <param name="message">What went wrong.</param>
    public AlreadyDownloadingException(string message)
        : base(message)
    {
    }

    /// <summary>Initialises a new instance of the <see cref="AlreadyDownloadingException"/> class.</summary>
    /// <param name="message">What went wrong.</param>
    /// <param name="innerException">The failure behind this one.</param>
    public AlreadyDownloadingException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Runs one song's search-and-grab pass and records the evidence for it.</summary>
public interface ISongSearchService
{
    /// <summary>
    /// Searches every available source for a song, judges every candidate, records them, and — when
    /// asked — grabs the best accepted one.
    /// </summary>
    /// <param name="songId">The song to search for.</param>
    /// <param name="trigger">What started the search.</param>
    /// <param name="grab">Whether to hand the best accepted candidate to its download client.</param>
    /// <param name="cancellationToken">Cancels the search.</param>
    /// <returns>What the run saw and how it ended.</returns>
    /// <exception cref="SongNotFoundException">No song has that id.</exception>
    Task<SongSearchResult> SearchAsync(
        long songId,
        SearchTrigger trigger,
        bool grab,
        CancellationToken cancellationToken);

    /// <summary>
    /// Grabs the best candidate of a run that has not been grabbed yet: accepted, not blocklisted now,
    /// and from a provider that is not ignored. Tries the next candidate when a grab fails.
    /// </summary>
    /// <param name="searchRunId">The run whose candidates to try.</param>
    /// <param name="attempt">Which automatic attempt this is, 1-based; stored on the queue item.</param>
    /// <param name="cancellationToken">Cancels the grab.</param>
    /// <returns>The queue item id, or <see langword="null"/> when no candidate could be grabbed.</returns>
    Task<long?> GrabBestAsync(long searchRunId, int attempt, CancellationToken cancellationToken);

    /// <summary>
    /// Grabs one candidate the user picked, by id, whether the decision engine accepted it or not. The
    /// queue item says so (<see cref="QueueItem.UserPicked"/>).
    /// </summary>
    /// <param name="candidateRecordId">The stored candidate to grab.</param>
    /// <param name="attempt">Which automatic attempt this is, 1-based; stored on the queue item.</param>
    /// <param name="cancellationToken">Cancels the grab.</param>
    /// <returns>The id of the queue item the grab created.</returns>
    /// <exception cref="GrabFailedException">The source refused or failed the grab.</exception>
    /// <exception cref="AlreadyDownloadingException">The song already has a download in flight.</exception>
    /// <exception cref="InvalidOperationException">The candidate does not exist.</exception>
    Task<long> GrabCandidateAsync(long candidateRecordId, int attempt, CancellationToken cancellationToken);

    /// <summary>
    /// Judges candidates that came from outside a search — a pushed release — exactly as a search's
    /// would be: a run is recorded, the engine decides, the candidates are stored, and the best accepted
    /// one is grabbed when asked.
    /// </summary>
    /// <param name="songId">The song the candidates are for.</param>
    /// <param name="candidates">The candidates.</param>
    /// <param name="trigger">What brought them (<see cref="SearchTrigger.Push"/>).</param>
    /// <param name="grab">Whether to grab the best accepted one.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <exception cref="SongNotFoundException">No song has that id.</exception>
    Task<SongSearchResult> JudgeAsync(
        long songId,
        IReadOnlyList<Candidate> candidates,
        SearchTrigger trigger,
        bool grab,
        CancellationToken cancellationToken);
}

/// <summary>
/// The search step of the pipeline (ARCHITECTURE §5.2 steps 4–6): it asks every available source,
/// lets <see cref="DecisionEngine"/> judge every candidate, stores the run and its candidates, and
/// grabs the best accepted one into a per-grab folder. The same method answers the interactive
/// search (<c>grab: false</c>) and the manual grab.
/// </summary>
public sealed partial class SongSearchService : ISongSearchService
{
    /// <summary>Why a song a reference file identifies is not searched for.</summary>
    internal const string ReferenceOwnedMessage =
        "Owned through a reference library; it is searched for only when that library replaces files below the cutoff, or the file was settled with Replace";

    /// <summary>What a grab of a candidate whose download links were cleared says (R-082).</summary>
    internal const string LinkGoneMessage = "The download link of this release is no longer kept; search again to get a fresh one.";

    /// <summary>The JSON shape of every body and column this class writes: camelCase, enums as strings.</summary>
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>Serialises "is a slot free?" with the grab that takes it, across every scope in the process.</summary>
    private static readonly SemaphoreSlim SlotGate = new(1, 1);

    // The hold on SlotGate that the grab under way in this scope took, so GrabCandidateAsync can let
    // go of it once the queue item (which is what takes the slot) is written. Null outside such a grab.
    private SlotGateHold? _gateHold;

    private readonly WondarrDbContext _database;
    private readonly IEnumerable<ISourceProvider> _providers;
    private readonly DecisionEngine _engine;
    private readonly ISearchRunService _runs;
    private readonly IQueueService _queue;
    private readonly IBlocklistService _blocklist;
    private readonly ISoulseekUserService _users;
    private readonly IHistoryService _history;
    private readonly IEventAggregator _events;
    private readonly IOptionsMonitor<SearchOptions> _options;
    private readonly SlotWaitContext _slotWait;
    private readonly SlotWaiters _waiters;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SongSearchService> _logger;

    /// <summary>Initialises a new instance of the <see cref="SongSearchService"/> class.</summary>
    /// <param name="database">The Wondarr database.</param>
    /// <param name="providers">Every configured source, in registration order.</param>
    /// <param name="engine">The candidate judge.</param>
    /// <param name="runs">The search-run and candidate store.</param>
    /// <param name="queue">The download queue.</param>
    /// <param name="blocklist">The blocklist, checked before every grab.</param>
    /// <param name="users">The Soulseek peer reputation and ignore list.</param>
    /// <param name="history">The song lifecycle log.</param>
    /// <param name="events">The aggregator a successful grab is announced on.</param>
    /// <param name="options">The search limits.</param>
    /// <param name="slotWait">The command a search waiting for a download slot reports through.</param>
    /// <param name="waiters">The songs whose searches are waiting for a download slot.</param>
    /// <param name="timeProvider">The clock used to stamp the run.</param>
    /// <param name="logger">The logger.</param>
    public SongSearchService(
        WondarrDbContext database,
        IEnumerable<ISourceProvider> providers,
        DecisionEngine engine,
        ISearchRunService runs,
        IQueueService queue,
        IBlocklistService blocklist,
        ISoulseekUserService users,
        IHistoryService history,
        IEventAggregator events,
        IOptionsMonitor<SearchOptions> options,
        SlotWaitContext slotWait,
        SlotWaiters waiters,
        TimeProvider timeProvider,
        ILogger<SongSearchService> logger)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(runs);
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(blocklist);
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(slotWait);
        ArgumentNullException.ThrowIfNull(waiters);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _database = database;
        _providers = providers;
        _engine = engine;
        _runs = runs;
        _queue = queue;
        _blocklist = blocklist;
        _users = users;
        _history = history;
        _events = events;
        _options = options;
        _slotWait = slotWait;
        _waiters = waiters;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<SongSearchResult> SearchAsync(
        long songId,
        SearchTrigger trigger,
        bool grab,
        CancellationToken cancellationToken)
    {
        var song = await LoadSongAsync(songId, cancellationToken).ConfigureAwait(false)
            ?? throw new SongNotFoundException(string.Concat("No song has the id ", songId.ToString(CultureInfo.InvariantCulture), "."));

        if (grab && _waiters.IsWaiting(songId))
        {
            // A search for this song is parked waiting for a download slot, with its candidates in hand.
            return new SongSearchResult(0, SearchOutcome.Cancelled, [], null, "Already waiting for a download slot");
        }

        if (grab && await _queue.HasActiveForSongAsync(songId, cancellationToken).ConfigureAwait(false))
        {
            return new SongSearchResult(0, SearchOutcome.Cancelled, [], null, "Already downloading");
        }

        // A reference file the user owns is never searched for, upgraded or replaced unless the user asked
        // for it to be (ReferenceReplacement): whatever asked (a search on add, the missing loop, a search
        // now) ends here without opening a run.
        if (grab && await IsOwnedThroughReferenceAsync(songId, cancellationToken).ConfigureAwait(false))
        {
            return new SongSearchResult(0, SearchOutcome.Cancelled, [], null, ReferenceOwnedMessage);
        }

        // An automatic grab stops at the cutoff (owner question 20, as in Lidarr): "search now" on a song
        // whose file already meets its profile's cutoff searches nothing and says so. The interactive
        // search is the user's own and still shows every release.
        if (grab && trigger != SearchTrigger.Manual && song.File is { } held
            && await CutoffMessageAsync(song, held, cancellationToken).ConfigureAwait(false) is { } cutoffMessage)
        {
            return new SongSearchResult(0, SearchOutcome.Cancelled, [], null, cutoffMessage);
        }

        // Another run is searching this song for a grab right now (the scheduled and the bodied missing
        // search overlap, say): it is left to that run.
        if (grab && !_waiters.TryBeginSearch(songId))
        {
            return new SongSearchResult(0, SearchOutcome.Cancelled, [], null, "Already being searched");
        }

        SearchRun run;

        try
        {
            run = await _runs.StartAsync(songId, trigger, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (grab)
            {
                _waiters.EndSearch(songId);
            }

            throw;
        }

        // Everything that was asked and everything that came back, so a run that ends in an exception
        // still says what it had got through. Declared out here because the catch below closes it.
        var sources = new List<string>();
        var queries = new List<string>();

        try
        {
            return await RunAsync(song, trigger, grab, run.Id, sources, queries, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (CancellationRules.IsCallerCancellation(exception, cancellationToken)
            || (exception is OperationCanceledException && _slotWait.CancelWait.IsCancellationRequested))
        {
            // Whatever took the search away (the host stopping, or a user's cancel of the slot wait), the run must not be left open: unfinished runs are what
            // the backoff and the history read. The finish itself ignores the cancelled token.
            await FinishQuietlyAsync(
                    run.Id,
                    SearchOutcome.Cancelled,
                    sources,
                    queries,
                    "The search was cancelled.")
                .ConfigureAwait(false);

            throw;
        }
        catch (Exception exception)
        {
            await FinishQuietlyAsync(run.Id, SearchOutcome.Failed, sources, queries, exception.Message)
                .ConfigureAwait(false);

            throw;
        }
        finally
        {
            if (grab)
            {
                _waiters.EndSearch(songId);
            }
        }
    }

    /// <inheritdoc />
    public async Task<SongSearchResult> JudgeAsync(
        long songId,
        IReadOnlyList<Candidate> candidates,
        SearchTrigger trigger,
        bool grab,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        var song = await LoadSongAsync(songId, cancellationToken).ConfigureAwait(false)
            ?? throw new SongNotFoundException(string.Concat("No song has the id ", songId.ToString(CultureInfo.InvariantCulture), "."));

        if (grab && _waiters.IsWaiting(songId))
        {
            // A search for this song is parked waiting for a download slot, with its candidates in hand.
            return new SongSearchResult(0, SearchOutcome.Cancelled, [], null, "Already waiting for a download slot");
        }

        if (grab && await _queue.HasActiveForSongAsync(songId, cancellationToken).ConfigureAwait(false))
        {
            return new SongSearchResult(0, SearchOutcome.Cancelled, [], null, "Already downloading");
        }

        var run = await _runs.StartAsync(songId, trigger, cancellationToken).ConfigureAwait(false);
        var sources = candidates.Select(candidate => candidate.SourceType).Distinct(StringComparer.Ordinal).ToList();
        var queries = candidates.Select(candidate => candidate.Query).OfType<string>().Distinct(StringComparer.Ordinal).ToList();

        try
        {
            var providers = _providers.Where(provider => sources.Contains(provider.SourceType)).ToList();
            var blockedKeys = await LoadBlockedKeysAsync(providers, songId, cancellationToken).ConfigureAwait(false);
            var ignored = await _users.GetIgnoredAsync(cancellationToken).ConfigureAwait(false);
            var context = await BuildContextAsync(song, trigger, blockedKeys, ignored, cancellationToken).ConfigureAwait(false);
            var decisions = _engine.Evaluate(context, candidates);

            await StoreCandidatesAsync(song, run.Id, decisions, keepAllLinks: false, cancellationToken).ConfigureAwait(false);

            var accepted = decisions.Count(decision => decision.Accepted);
            long? queueItemId = grab && accepted > 0
                ? await GrabBestAsync(run.Id, 1, cancellationToken).ConfigureAwait(false)
                : null;

            var (outcome, message) = queueItemId is { } id
                ? (SearchOutcome.Grabbed, string.Concat("Grabbed candidate ", id.ToString(CultureInfo.InvariantCulture), "."))
                : accepted == 0
                    ? (SearchOutcome.NoAcceptableCandidate, string.Concat(decisions.Count.ToString(CultureInfo.InvariantCulture), " candidates, none acceptable: ", Explain(decisions)))
                    : (SearchOutcome.Cancelled, grab ? "Nothing could be grabbed" : "Judged only");

            await _runs.FinishAsync(run.Id, outcome, sources, queries, message, cancellationToken).ConfigureAwait(false);
            LogRun(_logger, songId, trigger, run.Id, queries.Count, candidates.Count, accepted, outcome);

            return new SongSearchResult(run.Id, outcome, decisions, queueItemId, message);
        }
        catch (Exception exception) when (!CancellationRules.IsCallerCancellation(exception, cancellationToken))
        {
            // A provider's own timeout lands here too: it is a failed judgement, not a cancelled one.
            await FinishQuietlyAsync(run.Id, SearchOutcome.Failed, sources, queries, exception.Message).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException)
        {
            await FinishQuietlyAsync(run.Id, SearchOutcome.Cancelled, sources, queries, "The judgement was cancelled.").ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// The body of a search, from the run being open to it being closed. Kept apart from
    /// <see cref="SearchAsync"/> so every way out of it — including the exceptions — is finished there.
    /// </summary>
    private async Task<SongSearchResult> RunAsync(
        Song song,
        SearchTrigger trigger,
        bool grab,
        long searchRunId,
        List<string> sources,
        List<string> queries,
        CancellationToken cancellationToken)
    {
        var songId = song.Id;
        var available = new List<ISourceProvider>();
        var reasons = new List<string>();

        foreach (var provider in _providers)
        {
            var (isAvailable, reason) = await provider.GetAvailabilityAsync(cancellationToken).ConfigureAwait(false);

            if (isAvailable)
            {
                available.Add(provider);
            }
            else if (!string.IsNullOrWhiteSpace(reason))
            {
                reasons.Add(reason);
            }
        }

        if (available.Count == 0)
        {
            var unavailableMessage = reasons.Count > 0
                ? string.Join("; ", reasons)
                : "No source is available.";

            await _runs
                .FinishAsync(searchRunId, SearchOutcome.SourceUnavailable, [], [], unavailableMessage, cancellationToken)
                .ConfigureAwait(false);

            LogRun(_logger, songId, trigger, searchRunId, 0, 0, 0, SearchOutcome.SourceUnavailable);

            return new SongSearchResult(searchRunId, SearchOutcome.SourceUnavailable, [], null, unavailableMessage);
        }

        // Everything the engine needs that does not depend on what came back, loaded once so the
        // early-stop callback during the search can judge a pool without touching the database.
        var blockedKeys = await LoadBlockedKeysAsync(available, songId, cancellationToken).ConfigureAwait(false);
        var ignored = await _users.GetIgnoredAsync(cancellationToken).ConfigureAwait(false);
        var context = await BuildContextAsync(song, trigger, blockedKeys, ignored, cancellationToken).ConfigureAwait(false);

        var candidates = new List<Candidate>();
        string? sourceMessage = null;

        // Peer reputation is read as candidates arrive, so the early-stop checks judge a pool the way
        // the final evaluation will: a candidate from a peer on cooldown does not stop the ladder.
        var reputationCache = new ReputationCache(_users);
        context = context with { Reputation = reputationCache.Known };

        // The sources run in tier order (MATCHING_ENGINE §6.4): Soulseek first, then YouTube and then
        // torrents and usenet (the other way round with search.torrents_before_youtube), each tier only when
        // the ones before it found nothing the engine accepts, or with search.best_quality_first nothing
        // that meets the cutoff. A manual (interactive) search fans out over
        // every tier, because the user asked for the whole pool. The order is the context's, so it is
        // the same one the scores use even if the setting changes while this search runs.
        foreach (var tier in available
            .GroupBy(provider => DecisionEngine.SourceTierOf(provider.SourceType, context.TorrentsBeforeYouTube))
            .OrderBy(group => group.Key))
        {
            foreach (var provider in tier)
            {
                sources.Add(provider.SourceType);

                var request = new SongSearchRequest(
                    song.Id,
                    song.Title,
                    song.ArtistCredit,
                    context.MainArtists,
                    context.AlbumTitle,
                    song.DurationMs,
                    context.SongFlags)
                {
                    // The interactive search runs every query so the user sees the whole pool; an
                    // automatic run stops early once a candidate is good enough (MATCHING_ENGINE §6.4).
                    IsPoolGoodEnough = trigger == SearchTrigger.Manual ? null : PoolIsGoodEnough(context, reputationCache),
                    MbRecordingId = song.MbRecordingId,
                    AlbumKind = song.AlbumContext?.Kind,
                    AlbumMbReleaseId = song.AlbumContext?.MbReleaseId,
                    AlbumTrackNo = song.AlbumContext?.TrackNo,
                };

                var result = await provider.SearchAsync(request, cancellationToken).ConfigureAwait(false);

                candidates.AddRange(result.Candidates);
                queries.AddRange(result.Queries);

                if (result.Candidates.Count == 0 && !string.IsNullOrWhiteSpace(result.Message))
                {
                    sourceMessage = result.Message;
                }
            }

            // Judged with the reputation of the peers so far loaded, as the final evaluation will, so a
            // candidate it would reject for a cooldown does not stop the ladder.
            if (trigger != SearchTrigger.Manual)
            {
                await reputationCache.LoadAsync(candidates, cancellationToken).ConfigureAwait(false);

                if (_engine.Evaluate(context, candidates).Any(decision => DecisionEngine.EndsSearch(context, decision)))
                {
                    break;
                }
            }
        }

        await reputationCache.LoadAsync(candidates, cancellationToken).ConfigureAwait(false);

        var decisions = _engine.Evaluate(context, candidates);

        await StoreCandidatesAsync(song, searchRunId, decisions, keepAllLinks: trigger == SearchTrigger.Manual && !grab, cancellationToken).ConfigureAwait(false);

        var accepted = decisions.Count(decision => decision.Accepted);
        long? queueItemId = null;
        var slotWaitExpired = false;
        var satisfiedDuringWait = false;
        SearchOutcome outcome;
        string? message;

        if (grab && accepted > 0)
        {
            var slotTimedOut = false;
            string? satisfied = null;
            var attempt = default(SlotGrab);

            if (trigger == SearchTrigger.Manual)
            {
                queueItemId = await GrabBestAsync(searchRunId, 1, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // An automatic grab only starts when a download slot is free. The candidates this run
                // accepted are kept and grabbed when one frees; searching again would only spend the
                // Soulseek budget on the same answer.
                attempt = await GrabWhenSlotIsFreeAsync(songId, searchRunId, cancellationToken)
                    .ConfigureAwait(false);

                (slotTimedOut, queueItemId, satisfied) = (attempt.TimedOut, attempt.QueueItemId, attempt.Satisfied);
            }

            if (slotTimedOut)
            {
                // Not a failed search and not a cancel: the backoff ignores NoFreeSlot, so the song stays
                // wanted for the next Missing Search. The command that ran it completes, see
                // SongSearchResult.SlotWaitExpired.
                outcome = SearchOutcome.NoFreeSlot;
                message = attempt.NoPlace
                    ? NoPlaceMessage
                    : _slotWait.WaitForSlot ? SlotWaitExpiredMessage() : "No free download slot";
                slotWaitExpired = _slotWait.WaitForSlot;
            }
            else if (satisfied is not null)
            {
                // The song got what it needed while the search waited: nothing is grabbed for it.
                outcome = SearchOutcome.Cancelled;
                message = satisfied;
                satisfiedDuringWait = true;
            }
            else if (queueItemId is null)
            {
                if (await _queue.HasActiveForSongAsync(songId, cancellationToken).ConfigureAwait(false))
                {
                    // A grab that beat this run to the song: nothing is wrong with the candidates.
                    outcome = SearchOutcome.Cancelled;
                    message = "Already downloading";
                }
                else
                {
                    outcome = SearchOutcome.NoAcceptableCandidate;
                    message = string.Concat(
                        "Nothing could be grabbed: ",
                        Explain(decisions),
                        " (the accepted candidates are blocklisted or their users are ignored).");
                }
            }
            else
            {
                outcome = SearchOutcome.Grabbed;
                message = string.Concat("Grabbed candidate ", queueItemId.Value.ToString(CultureInfo.InvariantCulture), ".");
            }
        }
        else if (candidates.Count == 0)
        {
            outcome = SearchOutcome.NoResults;
            message = sourceMessage ?? "No candidate was found.";
        }
        else if (accepted == 0)
        {
            outcome = SearchOutcome.NoAcceptableCandidate;
            message = string.Concat(decisions.Count.ToString(CultureInfo.InvariantCulture), " candidates, none acceptable: ", Explain(decisions));
        }
        else
        {
            // An interactive search asks for the candidates only: an accepted one is left alone, but
            // the run did its job. The enum has no "judged only" outcome, so it is recorded as Cancelled
            // (the backoff ignores it); the message says what actually happened, and the interactive
            // endpoint's callers must not read the outcome as a user cancel.
            outcome = SearchOutcome.Cancelled;
            message = string.Concat(
                accepted.ToString(CultureInfo.InvariantCulture),
                " acceptable of ",
                decisions.Count.ToString(CultureInfo.InvariantCulture),
                " results");
        }

        await _runs.FinishAsync(searchRunId, outcome, sources, queries, message, cancellationToken).ConfigureAwait(false);

        LogRun(_logger, songId, trigger, searchRunId, queries.Count, candidates.Count, accepted, outcome);

        return new SongSearchResult(searchRunId, outcome, decisions, queueItemId, message)
        {
            SlotWaitExpired = slotWaitExpired,
            SatisfiedDuringWait = satisfiedDuringWait,
        };
    }

    /// <summary>
    /// Closes a run that ended in an exception. It never throws: the failure that is being reported
    /// must reach the caller unchanged.
    /// </summary>
    private async Task FinishQuietlyAsync(
        long searchRunId,
        SearchOutcome outcome,
        IReadOnlyList<string> sources,
        IReadOnlyList<string> queries,
        string message)
    {
        try
        {
            await _runs
                .FinishAsync(searchRunId, outcome, sources, queries, message, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogFinishFailed(_logger, searchRunId, exception);
        }
    }

    /// <summary>
    /// The callback a source calls after each query, so an automatic search stops as soon as the pool
    /// already holds a candidate worth grabbing at once (MATCHING_ENGINE §6.4).
    /// </summary>
    /// <remarks>
    /// The pool is judged with the reputation of its peers loaded (once per peer for the whole run, see
    /// <see cref="ReputationCache"/>), so a candidate from a peer on cooldown does not count as good
    /// enough. The callback is synchronous, so a peer not seen before is read with a blocking call;
    /// the sources call it between queries, never while the service uses the database.
    /// </remarks>
    private Func<IReadOnlyList<Candidate>, bool> PoolIsGoodEnough(DecisionContext context, ReputationCache reputation) =>
        pool =>
        {
            reputation.Load(pool);

            return _engine.Evaluate(context, pool)
                .Any(decision => _engine.IsGoodEnough(decision) && DecisionEngine.EndsSearch(context, decision));
        };

    /// <summary>Whether another grab may start: the downloads in flight are below the configured limit.</summary>
    private async Task<bool> HasFreeSlotAsync(CancellationToken cancellationToken)
    {
        var active = await _database.QueueItems
            .AsNoTracking()
            .CountAsync(
                item => item.State == QueueItemState.Queued
                    || item.State == QueueItemState.RemotelyQueued
                    || item.State == QueueItemState.Downloading,
                cancellationToken)
            .ConfigureAwait(false);

        return active < _options.CurrentValue.MaxActiveDownloads;
    }

    /// <summary>
    /// Grabs the best accepted candidate of a run when a download slot is free. Only a search that runs
    /// as a <c>SongSearch</c> command (<see cref="SlotWaitContext.WaitForSlot"/>) waits for one, for up
    /// to <see cref="SearchOptions.SlotWaitMinutes"/>; any other caller (the batch loops, which wait
    /// for a slot before each song themselves) fails fast.
    /// </summary>
    /// <remarks>
    /// The wait holds no search budget and no transaction, polls every
    /// <see cref="SearchOptions.SlotWaitSeconds"/>, honours the cancellation token, and hands its
    /// executor place back so a few waiting searches cannot starve every other command. The place is
    /// taken back <em>before</em> the grab, and the check and the grab happen under one process-wide
    /// gate that is never held while waiting for a place.
    /// </remarks>
    private async Task<SlotGrab> GrabWhenSlotIsFreeAsync(
        long songId,
        long searchRunId,
        CancellationToken cancellationToken)
    {
        if (!_slotWait.WaitForSlot)
        {
            return await TryGrabNowAsync(songId, searchRunId, cancellationToken).ConfigureAwait(false);
        }

        var started = _timeProvider.GetUtcNow();
        var announced = false;
        var result = default(SlotGrab);

        _waiters.Add(songId);

        try
        {
            result = await WaitLoopAsync(songId, searchRunId, started, () => announced = true, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _waiters.Remove(songId);
        }

        if (announced)
        {
            var waited = (int)(_timeProvider.GetUtcNow() - started).TotalSeconds;

            await TryReportAsync(
                    result.TimedOut
                        ? result.NoPlace ? NoPlaceMessage : SlotWaitExpiredMessage()
                        : result.Satisfied
                            ?? string.Concat("Grabbed after waiting ", waited.ToString(CultureInfo.InvariantCulture), " s for a slot"))
                .ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>What the search ends with when the whole wait passed and every download slot was still taken.</summary>
    private string SlotWaitExpiredMessage() =>
        string.Concat(
            "No free download slot after ",
            FormatWait(_options.CurrentValue.SlotWaitMinutes),
            "; the song stays wanted for the next Missing Search");

    /// <summary>A wait in the unit a person reads it in: <c>2 h</c> for a whole number of hours, else minutes.</summary>
    private static string FormatWait(int minutes) =>
        minutes % 60 == 0
            ? string.Concat((minutes / 60).ToString(CultureInfo.InvariantCulture), " h")
            : string.Concat(minutes.ToString(CultureInfo.InvariantCulture), " min");

    /// <summary>How an attempt to grab for a waiting search ended.</summary>
    /// <param name="TimedOut">Whether every download slot was still taken.</param>
    /// <param name="QueueItemId">The grab that started, when one did.</param>
    /// <param name="Satisfied">Why nothing was grabbed because the song no longer needs it, when that is so.</param>
    /// <param name="NoPlace">Whether the wait was not started because the executor could not spare the command's place.</param>
    private readonly record struct SlotGrab(bool TimedOut, long? QueueItemId, string? Satisfied = null, bool NoPlace = false);

    /// <summary>What the search ends with when the executor cannot spare its place, so it must not wait holding it.</summary>
    private const string NoPlaceMessage = "No free download slot; the song stays wanted for the next Missing Search";

    private async Task<SlotGrab> WaitLoopAsync(
        long songId,
        long searchRunId,
        DateTimeOffset started,
        Action onAnnounced,
        CancellationToken cancellationToken)
    {
        var options = _options.CurrentValue;
        var deadline = started + TimeSpan.FromMinutes(options.SlotWaitMinutes);
        IAsyncDisposable? lease = null;
        var announced = false;

        // A user's cancel ends the wait and nothing else: only the polling and the delay see it. The
        // grab (the search before it and the transfer after) keeps the stopping token, so a cancel that
        // lands while a grab is under way lets it finish and be recorded.
        using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _slotWait.CancelWait);
        var waitToken = waitCancellation.Token;

        try
        {
            while (true)
            {
                if (lease is not null && await HasFreeSlotAsync(waitToken).ConfigureAwait(false))
                {
                    // Work again only with a place of our own, and before anything is grabbed.
                    var held = lease;
                    lease = null;
                    await held.DisposeAsync().ConfigureAwait(false);

                    // Getting a place back can take as long as the commands in front hold theirs: the
                    // deadline is looked at again with the place in hand, before anything is grabbed.
                    if (_timeProvider.GetUtcNow() >= deadline)
                    {
                        return new SlotGrab(true, null);
                    }
                }

                if (lease is null)
                {
                    var attempt = await TryGrabNowAsync(songId, searchRunId, cancellationToken).ConfigureAwait(false);

                    if (!attempt.TimedOut)
                    {
                        return attempt;
                    }
                }

                var remaining = deadline - _timeProvider.GetUtcNow();

                if (remaining <= TimeSpan.Zero)
                {
                    return new SlotGrab(true, null);
                }

                waitToken.ThrowIfCancellationRequested();

                // Inside a command the wait is spent without the executor place. When none can be spared
                // (too many commands already wait), waiting while holding it would starve the rest: the
                // search ends at once and the song stays wanted for the next Missing Search.
                if (lease is null && _slotWait.YieldWorker is { } yieldWorker)
                {
                    lease = yieldWorker();

                    if (lease is null)
                    {
                        return new SlotGrab(true, null, NoPlace: true);
                    }
                }

                if (!announced)
                {
                    announced = true;
                    onAnnounced();
                    LogWaitingForSlot(_logger, searchRunId);
                    await TryReportAsync("Waiting for a free download slot").ConfigureAwait(false);
                }

                var pause = TimeSpan.FromSeconds(options.SlotWaitSeconds);

                await Task.Delay(pause < remaining ? pause : remaining, _timeProvider, waitToken)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            if (lease is not null)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Grabs now when a slot is free (under the gate); <c>TimedOut</c> here means "no slot".</summary>
    private async Task<SlotGrab> TryGrabNowAsync(
        long songId,
        long searchRunId,
        CancellationToken cancellationToken)
    {
        await SlotGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        var hold = new SlotGateHold(SlotGate);
        _gateHold = hold;

        try
        {
            // A song that waited for a slot may have become the user's meanwhile (a reference scan linked
            // it): it is checked again here, right before anything is grabbed.
            if (await IsOwnedThroughReferenceAsync(songId, cancellationToken).ConfigureAwait(false))
            {
                return new SlotGrab(false, null, ReferenceOwnedMessage);
            }

            // The same for a file that arrived meanwhile: a song that now meets its cutoff needs nothing.
            if (await SatisfiedMessageAsync(songId, cancellationToken).ConfigureAwait(false) is { } satisfied)
            {
                return new SlotGrab(false, null, satisfied);
            }

            if (await HasFreeSlotAsync(cancellationToken).ConfigureAwait(false))
            {
                var item = await GrabBestAsync(searchRunId, 1, cancellationToken).ConfigureAwait(false);

                // The slot went to another grab while this one was trying a second candidate: no slot.
                return hold.SlotTaken && item is null ? new SlotGrab(true, null) : new SlotGrab(false, item);
            }

            return new SlotGrab(true, null);
        }
        finally
        {
            _gateHold = null;
            hold.Release();
        }
    }

    /// <summary>
    /// Why a search that waited for a slot has nothing left to grab: the song was removed, or it holds a
    /// file that meets its profile's cutoff now (the same rule that stops a search before it starts).
    /// <see langword="null"/> when the song still needs the grab.
    /// </summary>
    private async Task<string?> SatisfiedMessageAsync(long songId, CancellationToken cancellationToken)
    {
        var song = await _database.Songs
            .AsNoTracking()
            .Include(candidate => candidate.File)
            .FirstOrDefaultAsync(candidate => candidate.Id == songId, cancellationToken)
            .ConfigureAwait(false);

        if (song is null)
        {
            return "The song was removed while the search waited for a download slot";
        }

        return song.File is { } held
            ? await CutoffMessageAsync(song, held, cancellationToken).ConfigureAwait(false)
            : null;
    }

    /// <summary>
    /// The gate's hold for one grab. The gate exists so "is a slot free?" and "take it" cannot be split by
    /// another grab; the queue item is what takes the slot, so once it is written the gate is let go of
    /// and a long download (YouTube runs the whole of yt-dlp inside <c>GrabAsync</c>) no longer keeps
    /// every other automatic grab waiting. A second candidate takes the gate again and looks again.
    /// </summary>
    private sealed class SlotGateHold(SemaphoreSlim gate)
    {
        private bool _held = true;

        /// <summary>Gets a value indicating whether a second look found every slot taken.</summary>
        public bool SlotTaken { get; private set; }

        /// <summary>Gets a value indicating whether the hold still has the gate.</summary>
        public bool Held => _held;

        public void Release()
        {
            if (_held)
            {
                _held = false;
                gate.Release();
            }
        }

        public async Task ReacquireAsync(CancellationToken cancellationToken)
        {
            if (!_held)
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                _held = true;
            }
        }

        public void MarkSlotTaken() => SlotTaken = true;
    }

    /// <summary>Reports progress on the command; a failed report is logged, never allowed to lose the run.</summary>
    private async Task TryReportAsync(string message)
    {
        if (_slotWait.ReportProgressAsync is not { } report)
        {
            return;
        }

        try
        {
            await report(message).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogProgressFailed(_logger, exception);
        }
    }

    /// <inheritdoc />
    public async Task<long?> GrabBestAsync(long searchRunId, int attempt, CancellationToken cancellationToken)
    {
        // The run's song, not a candidate's: a bundled grab leaves records of other songs on the same run.
        var songId = await _database.SearchRuns
            .AsNoTracking()
            .Where(run => run.Id == searchRunId)
            .Select(run => run.SongId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        // The run stored its candidates in the engine's order, which is not always the score's.
        var candidates = await _database.Candidates
            .Where(candidate => candidate.SearchRunId == searchRunId && candidate.SongId == songId && candidate.Accepted && !candidate.Grabbed)
            .OrderBy(candidate => candidate.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (candidates.Count == 0)
        {
            return null;
        }

        // The run may be old: a reference scan can have linked the song since it was searched. The
        // user's own file is never replaced, so nothing is grabbed for it.
        if (await IsOwnedThroughReferenceAsync(songId, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var ignored = await _users.GetIgnoredAsync(cancellationToken).ConfigureAwait(false);

        // The same song-aware key set the engine judged the candidates against: an entry recorded for
        // another song must not block this one here any more than it did there.
        var blocked = new HashSet<string>(StringComparer.Ordinal);

        foreach (var sourceType in candidates.Select(candidate => candidate.SourceType).Distinct(StringComparer.Ordinal))
        {
            blocked.UnionWith(
                await _blocklist
                    .GetActiveKeysAsync(sourceType, songId, cancellationToken)
                    .ConfigureAwait(false));
        }

        // What the import may have learned since the run judged its candidates: a title the fingerprint
        // named instead of the song, or enough compilation files that passed on their title alone and were
        // another recording. Only then is the song read.
        var learnedSong = await LoadLearnedSongAsync(songId, blocked, cancellationToken).ConfigureAwait(false);

        // One search run may only try so many candidates, over every call that grabs from it: the run's
        // own queue items are what it has tried (a bundled song's items are not the run's attempts), and
        // the caller's number still counts when some of them were deleted. A call past the budget gets
        // one try, for a retry the user asked for.
        var tried = await _database.QueueItems
            .AsNoTracking()
            .CountAsync(item => item.SearchRunId == searchRunId && item.SongId == songId, cancellationToken)
            .ConfigureAwait(false);
        attempt = Math.Max(attempt, tried + 1);

        var budget = Math.Max(1, _options.CurrentValue.MaxAutoAttemptsPerSearch - attempt + 1);
        var failures = 0;

        while (candidates.Count > 0)
        {
            // With search.best_quality_first, better files that never come could take every try of every run:
            // the last try, unless it is the only one, goes to the highest score.
            var candidate = failures + 1 == budget && attempt + failures > 1
                ? candidates.MaxBy(left => left.Score)!
                : candidates[0];
            candidates.Remove(candidate);

            if (candidate.Provider is { } provider && ignored.Contains(provider))
            {
                continue;
            }

            if (blocked.Contains(candidate.BlocklistKey))
            {
                continue;
            }

            // The same folder and file name another user shared was a different recording (learned by the
            // import): a candidate accepted before that rejection is skipped here, in the same run.
            if (candidate.SourceType == SourceTypes.Soulseek
                && BlocklistKeys.SoulseekFile(candidate.RemotePath) is { } learned
                && blocked.Contains(learned))
            {
                continue;
            }

            // The same goes for a file titled like a recording the import learned is not the song, and for a
            // compilation file that only its title let through once two such files were other recordings.
            if (learnedSong is not null && learnedSong.Rejects(candidate))
            {
                continue;
            }

            // A container whose link was cleared or is past its day cannot be fetched: that is no failure
            // of the candidate and spends none of the budget. If nothing else is grabbable the run ends
            // with null and the song's own backoff searches again.
            if (LinkIsGone(candidate))
            {
                continue;
            }

            // The gate was let go of during the previous candidate's download: take it again and make
            // sure a slot is still free before this one writes its queue item.
            if (_gateHold is { Held: false } hold)
            {
                await hold.ReacquireAsync(cancellationToken).ConfigureAwait(false);

                if (!await HasFreeSlotAsync(cancellationToken).ConfigureAwait(false))
                {
                    hold.MarkSlotTaken();

                    return null;
                }
            }

            try
            {
                return await GrabCandidateAsync(candidate.Id, attempt + failures, userPicked: false, bundle: true, siblings: null, cancellationToken).ConfigureAwait(false);
            }
            catch (AlreadyDownloadingException)
            {
                // Another grab for this song won the race. Trying the next candidate would fail the
                // same way, so the run reports it and stops.
                LogAlreadyDownloading(_logger, candidate.SongId);
                return null;
            }
            catch (GrabFailedException exception)
            {
                // The failed candidate is marked grabbed, so the loop moves on to the next best one.
                LogGrabFailed(_logger, candidate.Id, exception.Message);

                if (exception.InnerException is ISourceGrabFailure { NeverStarted: true })
                {
                    // The peer could not be reached, so nothing was started: no failed item, no blocklist
                    // row, and the next candidate may be somebody who is online.
                    // It spends none of the attempt budget: the candidate list bounds the loop.
                    continue;
                }

                if (exception.InnerException is ISourceGrabFailure { BlocklistCandidate: false })
                {
                    // The source's own bad moment — a bot check, a rate limit, a missing tool: the
                    // candidate is not dead, so it is not blocklisted, and the next one would fail the
                    // same way. The item is already failed with the classified message; the song's own
                    // backoff owns the retry.
                    return null;
                }

                if (exception.InnerException is ISourceGrabFailure { BlocklistCandidate: true } failure)
                {
                    // The candidate is dead — geo-restricted, age-gated, gone: blocklist it for this
                    // song so no later run tries it again, then move on to the next best candidate.
                    await _blocklist
                        .AddAsync(
                            new BlocklistItem
                            {
                                SongId = candidate.SongId,
                                SourceType = candidate.SourceType,
                                BlocklistKey = candidate.BlocklistKey,
                                Reason = failure.Message,
                            },
                            cancellationToken)
                        .ConfigureAwait(false);

                    blocked.Add(candidate.BlocklistKey);
                }
                failures++;

                if (failures >= budget)
                {
                    LogBudgetSpent(_logger, searchRunId, attempt, failures);
                    break;
                }
            }
        }

        return null;
    }

    /// <inheritdoc />
    public Task<long> GrabCandidateAsync(
        long candidateRecordId,
        int attempt,
        CancellationToken cancellationToken) =>
        GrabCandidateAsync(candidateRecordId, attempt, userPicked: true, bundle: true, siblings: null, cancellationToken);

    /// <summary>
    /// Grabs one candidate; a container grab with <paramref name="bundle"/> set also takes every other
    /// wanted song the container holds. A bundled song's own grab passes
    /// the grab's other songs as <paramref name="siblings"/>, so its history row names them too.
    /// </summary>
    private async Task<long> GrabCandidateAsync(
        long candidateRecordId,
        int attempt,
        bool userPicked,
        bool bundle,
        IReadOnlyList<BundledSongData>? siblings,
        CancellationToken cancellationToken)
    {
        var record = await _database.Candidates
            .FirstOrDefaultAsync(candidate => candidate.Id == candidateRecordId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                string.Concat("No candidate has the id ", candidateRecordId.ToString(CultureInfo.InvariantCulture), "."));

        if (await _queue.HasActiveForSongAsync(record.SongId, cancellationToken).ConfigureAwait(false))
        {
            // A fast path only: the unique index on the queue item is what actually enforces this.
            throw new AlreadyDownloadingException(
                string.Concat(
                    "Song ",
                    record.SongId.ToString(CultureInfo.InvariantCulture),
                    " already has a download in flight."));
        }

        var candidate = JsonSerializer.Deserialize<Candidate>(record.Normalised, Json)
            ?? throw new InvalidOperationException("The stored candidate could not be read back.");

        var provider = _providers.FirstOrDefault(source => source.SourceType == record.SourceType)
            ?? throw new GrabFailedException(
                string.Concat("No source is registered for the type '", record.SourceType, "'."));

        // A container's download links are kept for a day (R-082). A candidate whose links were cleared
        // — grabbed, failed, rejected, or past that day — cannot be fetched again.
        if (LinkIsGone(record, candidate))
        {
            throw new GrabFailedException(LinkGoneMessage) { LinkGone = true };
        }

        // The other wanted songs in the same container are found before the grab, so the client
        // selects their files (and SABnzbd keeps them) from the start.
        var bundled = bundle
            ? await ContainerBundler.FindAsync(_database, record.SongId, candidate, cancellationToken).ConfigureAwait(false)
            : [];

        if (bundled.Count > 0)
        {
            candidate = candidate with
            {
                Release = candidate.Release! with { AlsoWanted = [.. bundled.Select(song => song.Match.File.Path)] },
            };
        }

        siblings ??= [.. bundled.Select(song => new BundledSongData(song.Song.Id, song.Song.Title))];

        var now = _timeProvider.GetUtcNow().UtcDateTime;

        // The per-grab folder must be known before the row is written, so it is named after a fresh
        // guid rather than after the queue item's id — that way the item and the folder it downloads
        // into are written in one save, and a failure can never leave a queue item with no folder.
        var item = new QueueItem
        {
            SongId = record.SongId,
            CandidateId = record.Id,
            SearchRunId = record.SearchRunId,
            SourceType = record.SourceType,
            SourceInstanceId = record.SourceInstanceId,
            State = QueueItemState.Queued,
            Attempt = attempt,
            UserPicked = userPicked,
            SizeBytes = candidate.SizeBytes,
            Destination = string.Concat("wondarr/", Guid.NewGuid().ToString("N")),
            NextCheckAt = now,
        };

        try
        {
            await _queue.AddAsync(item, cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException exception) when (IsActiveDownloadConflict(exception))
        {
            // Another grab for this song got its row in first. The failed insert is detached so it
            // cannot be retried by a later save on this context: nothing is left behind.
            _database.Entry(item).State = EntityState.Detached;

            throw new AlreadyDownloadingException(
                string.Concat(
                    "Song ",
                    record.SongId.ToString(CultureInfo.InvariantCulture),
                    " already has a download in flight."),
                exception);
        }

        // The queue item takes the slot, and a Queued item counts against the limit: nothing else needs
        // the gate while the source works, however long that takes.
        _gateHold?.Release();

        GrabHandle handle;

        try
        {
            handle = await provider.GrabAsync(candidate, item.Destination, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (CancellationRules.IsCallerCancellation(exception, cancellationToken))
        {
            // The item is already in the queue: leaving it Queued would make it look like a live
            // download, so it is failed with the cancelled token on purpose.
            await FailItemAsync(item, record, "Cancelled before the peer answered").ConfigureAwait(false);

            throw;
        }
        catch (Exception exception) when (exception is ISourceGrabFailure { NeverStarted: true })
        {
            // Nothing started: the item is dropped rather than failed, so the queue and the notifications
            // never hear of a download that did not happen. The peer's record notes that it was not there.
            await DiscardItemAsync(item, record).ConfigureAwait(false);

            if (record.Provider is { Length: > 0 } peer && record.SourceType == SourceTypes.Soulseek)
            {
                try
                {
                    await _users.RecordFailureAsync(peer, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception writeFailure)
                {
                    LogPeerFailureWriteFailed(_logger, record.Id, writeFailure);
                }
            }

            throw new GrabFailedException(
                string.Concat("Grabbing '", record.DisplayName, "' from ", record.SourceType, " failed: ", exception.Message),
                exception);
        }
        catch (Exception exception)
        {
            await FailItemAsync(item, record, exception.Message).ConfigureAwait(false);

            throw new GrabFailedException(
                string.Concat("Grabbing '", record.DisplayName, "' from ", record.SourceType, " failed: ", exception.Message),
                exception);
        }

        item.Handle = handle.Value;
        record.Grabbed = true;

        // The client has the release now and the handle holds no link: the stored one goes (R-082).
        ClearLinks(record);

        // The item, the candidate's flag and the history row are one unit: the queue item must not
        // claim a handle the history does not know about, or the other way round.
        _database.History.Add(new HistoryItem
        {
            SongId = record.SongId,
            EventType = HistoryEventType.Grabbed,
            SourceInstanceId = record.SourceInstanceId,
            QualityId = candidate.QualityId,
            Data = JsonSerializer.Serialize(
                new GrabHistoryData(
                    record.Id,
                    record.SearchRunId,
                    record.SourceType,
                    record.Provider,
                    record.DisplayName,
                    record.Score,
                    candidate.Query,
                    item.Destination,
                    candidate.Release?.Title,
                    siblings.Count,
                    siblings.Count == 0 ? null : siblings),
                Json),
        });

        try
        {
            // Not cancellable: the source has the release, so the handle, the history row and the flag are
            // written down whatever happens to the caller's token from here on.
            await _database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // The transfer is real even though it could not be written down: the item must not be
            // marked failed for a bookkeeping error, and the queue tracker will find the transfer.
            LogPersistFailed(_logger, record.Id, exception);

            throw;
        }

        // Announce the grab only once it is on disk and the handle is recorded. Handlers are isolated
        // by the aggregator, so this cannot fail the grab, and it is deliberately the last thing here.
        await _events
            .PublishAsync(new SongGrabbedEvent(item.Id, record.SongId), CancellationToken.None)
            .ConfigureAwait(false);

        if (bundled.Count > 0)
        {
            var leadTitle = await _database.Songs
                .AsNoTracking()
                .Where(song => song.Id == record.SongId)
                .Select(song => song.Title)
                .FirstAsync(cancellationToken)
                .ConfigureAwait(false);
            var lead = new BundledSongData(record.SongId, leadTitle);

            foreach (var song in bundled)
            {
                BundledSongData[] others = [lead, .. siblings.Where(other => other.SongId != song.Song.Id)];

                await GrabBundledAsync(record, candidate, song, others, attempt, cancellationToken).ConfigureAwait(false);
            }
        }

        return item.Id;
    }

    /// <summary>
    /// One bundled song's own candidate record, queue item and grab on the container already grabbed.
    /// A song that started downloading meanwhile, or whose grab fails, is skipped: the first song's
    /// grab stands either way.
    /// </summary>
    private async Task GrabBundledAsync(
        CandidateRecord grabbed,
        Candidate container,
        BundledSong song,
        IReadOnlyList<BundledSongData> siblings,
        int attempt,
        CancellationToken cancellationToken)
    {
        var candidate = ContainerBundler.CandidateFor(container, song);
        var record = new CandidateRecord
        {
            SearchRunId = grabbed.SearchRunId,
            SongId = song.Song.Id,
            SourceType = candidate.SourceType,
            SourceInstanceId = candidate.SourceInstanceId,
            BlocklistKey = candidate.BlocklistKey,
            DisplayName = candidate.DisplayName,
            RemotePath = candidate.RemotePath,
            Provider = candidate.Provider,
            QualityId = candidate.QualityId,
            SizeBytes = candidate.SizeBytes,
            DurationMs = candidate.DurationMs,
            Normalised = JsonSerializer.Serialize(candidate, Json),
            // The container's score, for the queue's ordering; the breakdown described the first
            // song's match, not this one's, so it is not copied.
            Score = grabbed.Score,
            Accepted = true,
        };

        try
        {
            _database.Candidates.Add(record);
            await _database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            await GrabCandidateAsync(record.Id, attempt, userPicked: false, bundle: false, siblings, cancellationToken).ConfigureAwait(false);
            LogBundled(_logger, song.Song.Id, grabbed.SongId, record.Id);
        }
        catch (Exception exception) when (exception is AlreadyDownloadingException or GrabFailedException or DbUpdateException)
        {
            // A record that never reached the database must not ride along on a later save.
            if (_database.Entry(record).State == EntityState.Added)
            {
                _database.Entry(record).State = EntityState.Detached;
            }
            else if (exception is AlreadyDownloadingException or GrabFailedException && _database.Entry(record).State != EntityState.Detached)
            {
                // A refused record counts as tried, so it is never picked again, and it holds the link.
                record.Grabbed = true;
                ClearLinks(record);
                await _database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            LogBundleFailed(_logger, song.Song.Id, grabbed.SongId, exception.Message);
        }
    }

    /// <summary>
    /// Removes a queue item whose grab never started, and marks its candidate tried so the same run does
    /// not offer it again. Never throws.
    /// </summary>
    private async Task DiscardItemAsync(QueueItem item, CandidateRecord record)
    {
        record.Grabbed = true;
        ClearLinks(record);
        _database.QueueItems.Remove(item);

        try
        {
            await _database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogFailWriteFailed(_logger, item.Id, exception);
        }
    }

    /// <summary>Marks a queue item failed without a usable cancellation token, and never throws.</summary>
    private async Task FailItemAsync(QueueItem item, CandidateRecord record, string message)
    {
        item.State = QueueItemState.Failed;
        item.Message = message;
        item.FinishedAt = _timeProvider.GetUtcNow().UtcDateTime;

        // The candidate counts as grabbed even though the grab failed: retrying the same file is what
        // the attempt loop is for, and the next attempt takes the next candidate.
        record.Grabbed = true;
        ClearLinks(record);

        try
        {
            await _queue.UpdateAsync(item, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogFailWriteFailed(_logger, item.Id, exception);
        }
    }

    /// <summary>Whether a stored container candidate has lost its download link or outlived <see cref="ContainerRelease.LinkRetention"/>.</summary>
    private bool LinkIsGone(CandidateRecord record)
    {
        try
        {
            return JsonSerializer.Deserialize<Candidate>(record.Normalised, Json) is { } candidate && LinkIsGone(record, candidate);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private bool LinkIsGone(CandidateRecord record, Candidate candidate) =>
        candidate.Release is { } release
        && (!release.HasLink() || _timeProvider.GetUtcNow().UtcDateTime - record.CreatedAt > ContainerRelease.LinkRetention);

    /// <summary>Removes the download links from a stored candidate; a snapshot that cannot be read is left as it is.</summary>
    private static void ClearLinks(CandidateRecord record)
    {
        try
        {
            if (JsonSerializer.Deserialize<Candidate>(record.Normalised, Json) is { Release: { } release } candidate && release.HasLink())
            {
                record.Normalised = JsonSerializer.Serialize(candidate.WithoutLinks(), Json);
            }
        }
        catch (JsonException)
        {
            // Not one of ours; nothing in it to clear.
        }
    }

    /// <summary>
    /// Whether a failed insert is the "one active download per song" index rather than anything else.
    /// SQLite names the index's columns in the message, so the check is on that name.
    /// </summary>
    private static bool IsActiveDownloadConflict(DbUpdateException exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current.Message.Contains("queue_item.song_id", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a reference file currently identifies the song and no managed file replaced it, so the user
    /// owns it — unless the user asked for that file to be replaced (Replace in the Match queue, or its
    /// library's "Replace files below the cutoff"): then the song is searched like any other, and the
    /// cutoff decides (DECISIONS build session 14 #32).
    /// </summary>
    private async Task<bool> IsOwnedThroughReferenceAsync(long songId, CancellationToken cancellationToken) =>
        await IsHeldThroughReferenceAsync(songId, cancellationToken).ConfigureAwait(false)
        && !await ReferenceReplacement.IsReplaceableAsync(_database, songId, cancellationToken).ConfigureAwait(false);

    /// <summary>Whether a reference file currently identifies the song and no managed file replaced it.</summary>
    private async Task<bool> IsHeldThroughReferenceAsync(long songId, CancellationToken cancellationToken) =>
        await _database.ReferenceFiles
            .AsNoTracking()
            .AnyAsync(
                file => file.SongId == songId
                    && (file.State == ReferenceFileState.Identified

                        // A file that is missing right now still owns the song through the grace period
                        // (the song keeps its reference file), so an unmounted share never causes a grab.
                        || (file.State == ReferenceFileState.Missing
                            && _database.SongFiles.Any(held =>
                                held.SongId == songId && held.SourceType == SourceTypes.Reference)))

                    // A managed file the song got later (a hand-made grab, a download that came first) is
                    // Wondarr's to upgrade, whatever the reference row still says.
                    && !_database.SongFiles.Any(held =>
                        held.SongId == songId && held.SourceType != SourceTypes.Reference),
                cancellationToken)
            .ConfigureAwait(false);

    /// <summary>
    /// Why an automatic search has nothing to do for a song that holds a file: it already meets its
    /// profile's cutoff and the profile lets nothing better replace it. <see langword="null"/> when the
    /// song may still be upgraded.
    /// </summary>
    private async Task<string?> CutoffMessageAsync(Song song, SongFile held, CancellationToken cancellationToken)
    {
        var profile = await _database.QualityProfiles
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == song.QualityProfileId, cancellationToken)
            .ConfigureAwait(false);

        if (profile is null || !profile.UpgradeAllowed || !profile.MeetsCutoff(held.QualityId))
        {
            return null;
        }

        var quality = await _database.Qualities
            .AsNoTracking()
            .Where(candidate => candidate.Id == held.QualityId)
            .Select(candidate => candidate.Name)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        return string.Concat(
            "Already at the cutoff: the current file (",
            quality ?? held.QualityId.ToString(CultureInfo.InvariantCulture),
            ") meets the ",
            profile.Name,
            " profile, so nothing is searched for.");
    }

    /// <summary>Loads the song with everything the decision context needs.</summary>
    private async Task<Song?> LoadSongAsync(long songId, CancellationToken cancellationToken) =>
        await _database.Songs
            .AsNoTracking()
            .IncludeFilingGraph()
            .FirstOrDefaultAsync(song => song.Id == songId, cancellationToken)
            .ConfigureAwait(false);

    /// <summary>
    /// The song's title, flags and artists with what its blocklist has learned, or <see langword="null"/> when
    /// it has learned nothing a grab would act on (and then the song is not read at all).
    /// </summary>
    private async Task<LearnedSong?> LoadLearnedSongAsync(
        long songId,
        IReadOnlySet<string> blocked,
        CancellationToken cancellationToken)
    {
        var otherTitles = BlocklistKeys.OtherTitles(blocked);
        var compilationMisses = BlocklistKeys.CompilationMisses(blocked);

        if (otherTitles.Count == 0 && compilationMisses < LearnedEvidence.CompilationMissLimit)
        {
            return null;
        }

        var song = await _database.Songs
            .AsNoTracking()
            .Include(entry => entry.Artists)
                .ThenInclude(credit => credit.Artist)
            .FirstOrDefaultAsync(entry => entry.Id == songId, cancellationToken)
            .ConfigureAwait(false);

        if (song is null)
        {
            return null;
        }

        var flags = ParseFlags(song.VersionFlags);

        return new LearnedSong(
            song.Title,
            flags,
            [
                .. song.Artists
                    .Where(credit => credit.Role == ArtistRole.Main)
                    .OrderBy(credit => credit.Position)
                    .Select(credit => credit.Artist.Name),
            ],
            LearnedTitles.For(otherTitles, song.Title, flags),
            compilationMisses);
    }

    /// <summary>The keys the song is currently blocked on, for every source that is about to be asked.</summary>
    private async Task<IReadOnlySet<string>> LoadBlockedKeysAsync(
        IReadOnlyList<ISourceProvider> providers,
        long songId,
        CancellationToken cancellationToken)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var provider in providers)
        {
            var providerKeys = await _blocklist
                .GetActiveKeysAsync(provider.SourceType, songId, cancellationToken)
                .ConfigureAwait(false);

            keys.UnionWith(providerKeys);
        }

        return keys;
    }

    /// <summary>Builds the context the engine judges every candidate against.</summary>
    private async Task<DecisionContext> BuildContextAsync(
        Song song,
        SearchTrigger trigger,
        IReadOnlySet<string> blockedKeys,
        IReadOnlySet<string> ignored,
        CancellationToken cancellationToken)
    {
        var profile = await _database.QualityProfiles
            .AsNoTracking()
            .Include(candidate => candidate.CutoffQuality)
            .FirstOrDefaultAsync(candidate => candidate.Id == song.QualityProfileId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                string.Concat(
                    "The song's quality profile ",
                    song.QualityProfileId.ToString(CultureInfo.InvariantCulture),
                    " does not exist."));

        var qualities = await _database.Qualities
            .AsNoTracking()
            .ToDictionaryAsync(quality => quality.Id, cancellationToken)
            .ConfigureAwait(false);

        // The library's conversion rules decide whether a container the tag writer cannot handle
        // (APE, WavPack, WMA) is worth grabbing: a rule that converts it saves it.
        var outputPolicy = await _database.Libraries
            .AsNoTracking()
            .Where(library => library.Id == song.LibraryId)
            .Select(library => library.OutputPolicy)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        return new DecisionContext
        {
            OutputPolicy = LibraryOutputPolicy.Parse(outputPolicy),
            SongTitle = song.Title,
            MainArtists =
            [
                .. song.Artists
                    .Where(credit => credit.Role == ArtistRole.Main)
                    .OrderBy(credit => credit.Position)
                    .Select(credit => credit.Artist.Name),
            ],
            SongDurationMs = song.DurationMs,
            SongFlags = ParseFlags(song.VersionFlags),
            AlbumTitle = song.AlbumContext?.AlbumTitle,
            AlbumKind = song.AlbumContext?.Kind,
            TrackNo = song.AlbumContext?.TrackNo,
            Profile = profile,
            Qualities = qualities,
            CurrentFileQualityId = song.File?.QualityId,
            CurrentFileIdentityScore = await ReadHeldIdentityAsync(song.File, cancellationToken).ConfigureAwait(false),
            IsManualGrab = trigger == SearchTrigger.Manual,
            IsBlocklisted = key => blockedKeys.Contains(key),
            OtherRecordingTitles = BlocklistKeys.OtherTitles(blockedKeys),
            CompilationMisses = BlocklistKeys.CompilationMisses(blockedKeys),
            IgnoredUsers = ignored,
            MaxContainerSizeBytes = _options.CurrentValue.MaxContainerSizeMb * 1024L * 1024L,
            TorrentsBeforeYouTube = _options.CurrentValue.TorrentsBeforeYouTube,
            BestQualityFirst = _options.CurrentValue.BestQualityFirst,
        };
    }

    /// <summary>
    /// The identity sub-score of the candidate that produced the file the song already holds, or
    /// <see langword="null"/> when nothing can say: no file, no source ref, no candidate id in it, no
    /// stored candidate row, or a breakdown without the value. Malformed JSON is
    /// <see langword="null"/> too, never an error — the search must not fail over a column it can
    /// re-derive nothing from (MATCHING_ENGINE §6.6).
    /// </summary>
    /// <param name="file">The file the song holds, when it holds one.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The held candidate's identity sub-score, or <see langword="null"/>.</returns>
    private async Task<int?> ReadHeldIdentityAsync(SongFile? file, CancellationToken cancellationToken)
    {
        if (file?.SourceRef is not { Length: > 0 } sourceRef)
        {
            return null;
        }

        HeldSourceReference? reference;

        try
        {
            reference = JsonSerializer.Deserialize<HeldSourceReference>(sourceRef, Json);
        }
        catch (JsonException)
        {
            return null;
        }

        if (reference?.CandidateId is not { } candidateId)
        {
            return null;
        }

        var record = await _database.Candidates
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == candidateId, cancellationToken)
            .ConfigureAwait(false);

        if (record is null)
        {
            return null;
        }

        try
        {
            using var breakdown = JsonDocument.Parse(record.ScoreBreakdown);

            return breakdown.RootElement.ValueKind == JsonValueKind.Object
                && breakdown.RootElement.TryGetProperty("identity", out var identity)
                && identity.TryGetInt32(out var value)
                ? value
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The part of <c>song_file.source_ref</c> the identity rule needs.</summary>
    /// <param name="CandidateId">The stored candidate that produced the file, when one did.</param>
    private sealed record HeldSourceReference(long? CandidateId);

    /// <summary>
    /// The decisions to store, best first: all of them up to the limit, and past it the best of the run with
    /// a fifth of the limit kept for each source. Soulseek alone can answer with hundreds of files that score
    /// above every torrent, and a source with nothing in the list looks as if it had found nothing. The list
    /// is the engine's order, so with best quality first the highest score can sit past the cut; the last try
    /// goes to it, and it is kept.
    /// </summary>
    private static IEnumerable<CandidateDecision> StoredShare(IReadOnlyList<CandidateDecision> decisions, int limit)
    {
        if (decisions.Count <= limit)
        {
            return decisions;
        }

        var kept = decisions
            .Select((decision, index) => (decision.Candidate.SourceType, Index: index))
            .GroupBy(entry => entry.SourceType, StringComparer.Ordinal)
            .SelectMany(source => source.Take(limit / 5))
            .Select(entry => entry.Index)
            .ToHashSet();

        // Accepted ones come first; a rejected one keeps its score but is never tried.
        var highest = 0;

        for (var index = 1; index < decisions.Count && decisions[index].Accepted; index++)
        {
            if (decisions[index].Score.Total > decisions[highest].Score.Total)
            {
                highest = index;
            }
        }

        kept.Add(highest);

        for (var index = 0; index < decisions.Count && kept.Count < limit; index++)
        {
            kept.Add(index);
        }

        return decisions.Where((_, index) => kept.Contains(index));
    }

    /// <summary>
    /// Stores the best of what the run saw, with the score and every rejection. A container's download
    /// links (they can carry a passkey) are stored only on a candidate that can still be grabbed: an
    /// accepted one, or any of an interactive search's (<paramref name="keepAllLinks"/>), whose results
    /// the user may grab for <see cref="ContainerRelease.LinkRetention"/>. A rejected automatic
    /// candidate is stored without them (R-082).
    /// </summary>
    private async Task StoreCandidatesAsync(
        Song song,
        long searchRunId,
        IReadOnlyList<CandidateDecision> decisions,
        bool keepAllLinks,
        CancellationToken cancellationToken)
    {
        var stored = StoredShare(decisions, _options.CurrentValue.MaxStoredCandidates)
            .Select(decision => new CandidateRecord
            {
                SongId = song.Id,
                SourceType = decision.Candidate.SourceType,
                SourceInstanceId = decision.Candidate.SourceInstanceId,
                BlocklistKey = decision.Candidate.BlocklistKey,
                DisplayName = decision.Candidate.DisplayName,
                RemotePath = decision.Candidate.RemotePath,
                Provider = decision.Candidate.Provider,
                QualityId = decision.Candidate.QualityId,
                SizeBytes = decision.Candidate.SizeBytes,
                DurationMs = decision.Candidate.DurationMs,
                Normalised = JsonSerializer.Serialize(keepAllLinks || decision.Accepted ? decision.Candidate : decision.Candidate.WithoutLinks(), Json),
                Score = decision.Score.Total,
                ScoreBreakdown = JsonSerializer.Serialize(decision.Score, Json),
                Rejections = JsonSerializer.Serialize(
                    decision.Rejections.Select(rejection => new RejectionData(rejection.Reason.ToWireName(), rejection.Message)),
                    Json),
                Accepted = decision.Accepted,
            })
            .ToList();

        await _runs.AddCandidatesAsync(searchRunId, stored, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>"12 candidates, none acceptable: 7 × versionMismatch, 5 × durationOutOfTolerance".</summary>
    private static string Explain(IReadOnlyList<CandidateDecision> decisions)
    {
        var counts = decisions
            .SelectMany(decision => decision.Rejections)
            .GroupBy(rejection => rejection.Reason.ToWireName(), StringComparer.Ordinal)
            .OrderByDescending(group => group.Count())
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => string.Concat(
                group.Count().ToString(CultureInfo.InvariantCulture),
                " × ",
                group.Key));

        var explained = string.Join(", ", counts);

        return explained.Length == 0 ? "every candidate failed a rule" : explained;
    }

    /// <summary>What a grab needs to apply the song's learned evidence to a stored candidate.</summary>
    /// <param name="Title">The song's title.</param>
    /// <param name="Flags">The song's version flags.</param>
    /// <param name="MainArtists">The song's main artists, in credit order.</param>
    /// <param name="OtherTitles">The titles the fingerprint check named in the song's place, folded.</param>
    /// <param name="CompilationMisses">How many compilation files that passed on their title alone were other recordings.</param>
    private sealed record LearnedSong(
        string Title,
        VersionFlags Flags,
        IReadOnlyList<string> MainArtists,
        LearnedTitles OtherTitles,
        int CompilationMisses)
    {
        /// <summary>Whether the stored candidate is one the engine would now turn away for what was learned.</summary>
        /// <param name="record">The stored candidate.</param>
        public bool Rejects(CandidateRecord record)
        {
            Candidate? candidate;

            try
            {
                candidate = JsonSerializer.Deserialize<Candidate>(record.Normalised, Json);
            }
            catch (JsonException)
            {
                // A row without its snapshot cannot be judged again; the engine accepted it, so it stays.
                return false;
            }

            if (candidate is null)
            {
                return false;
            }

            return OtherTitles.OtherTitleOf(candidate) is not null
                || (CompilationMisses >= LearnedEvidence.CompilationMissLimit
                    && DecisionEngine.PassesArtistOnTitleAlone(MainArtists, Title, Flags, candidate));
        }
    }

    /// <summary>The song's stored version flags as a mask; unknown names are ignored.</summary>
    private static VersionFlags ParseFlags(IEnumerable<string> names)
    {
        var flags = VersionFlags.None;

        foreach (var name in names)
        {
            if (VersionFlagNames.TryParse(name, out var single))
            {
                flags |= single;
            }
        }

        return flags;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The waiting-for-a-slot progress could not be reported; the search goes on")]
    private static partial void LogProgressFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Search run {SearchRunId} found a candidate and is waiting for a download slot")]
    private static partial void LogWaitingForSlot(ILogger logger, long searchRunId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Song {SongId} bundled with song {GrabbedSongId}'s grab (candidate {CandidateId})")]
    private static partial void LogBundled(ILogger logger, long songId, long grabbedSongId, long candidateId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Song {SongId} could not be bundled with song {GrabbedSongId}'s grab: {Reason}")]
    private static partial void LogBundleFailed(ILogger logger, long songId, long grabbedSongId, string reason);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Search {SearchRunId} for song {SongId} ({Trigger}): {Queries} queries, {Candidates} candidates, {Accepted} accepted → {Outcome}")]
    private static partial void LogRun(
        ILogger logger,
        long songId,
        SearchTrigger trigger,
        long searchRunId,
        int queries,
        int candidates,
        int accepted,
        SearchOutcome outcome);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Candidate {CandidateId} could not be grabbed: {Reason}")]
    private static partial void LogGrabFailed(ILogger logger, long candidateId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Song {SongId} is already downloading; the grab was left to the download in flight")]
    private static partial void LogAlreadyDownloading(ILogger logger, long songId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Search {SearchRunId} spent its attempt budget ({Failures} failed grabs) at attempt {Attempt}; no further candidate will be tried")]
    private static partial void LogBudgetSpent(ILogger logger, long searchRunId, int attempt, int failures);

    [LoggerMessage(Level = LogLevel.Error, Message = "Search run {SearchRunId} could not be closed")]
    private static partial void LogFinishFailed(ILogger logger, long searchRunId, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Queue item {QueueItemId} could not be marked failed; the poll will correct it")]
    private static partial void LogFailWriteFailed(ILogger logger, long queueItemId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The unreachable peer of candidate {CandidateId} could not be noted in its reputation")]
    private static partial void LogPeerFailureWriteFailed(ILogger logger, long candidateId, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "The grab of candidate {CandidateId} succeeded but could not be written down; the queue tracker will find the transfer")]
    private static partial void LogPersistFailed(ILogger logger, long candidateId, Exception exception);

    /// <summary>One rejection as it is stored: the camel-case wire name and the message.</summary>
    private sealed record RejectionData(string Reason, string Message);

    /// <summary>The history payload of a grab.</summary>
    private sealed record GrabHistoryData(
        long CandidateId,
        long SearchRunId,
        string SourceType,
        string? Provider,
        string DisplayName,
        int Score,
        string? Query,
        string Destination,
        string? Release = null,
        int BundledWith = 0,
        IReadOnlyList<BundledSongData>? BundledSongs = null);

    /// <summary>
    /// The reputation of every peer seen in one run, read once per peer. <see cref="Known"/> is the
    /// dictionary a <see cref="DecisionContext"/> carries; it fills in place as peers are loaded.
    /// </summary>
    private sealed class ReputationCache(ISoulseekUserService users)
    {
        private readonly HashSet<string> _asked = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, UserReputation> Known { get; } = new(StringComparer.OrdinalIgnoreCase);

        public async Task LoadAsync(IEnumerable<Candidate> candidates, CancellationToken cancellationToken)
        {
            var missing = Unasked(candidates);
            if (missing.Count == 0)
            {
                return;
            }

            Add(missing, await users.GetReputationAsync(missing, cancellationToken).ConfigureAwait(false));
        }

        public void Load(IEnumerable<Candidate> candidates)
        {
            var missing = Unasked(candidates);
            if (missing.Count == 0)
            {
                return;
            }

            Add(missing, users.GetReputationAsync(missing, CancellationToken.None).GetAwaiter().GetResult());
        }

        private List<string> Unasked(IEnumerable<Candidate> candidates) => candidates
            .Select(candidate => candidate.Provider)
            .Where(provider => !string.IsNullOrEmpty(provider))
            .Select(provider => provider!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(provider => !_asked.Contains(provider))
            .ToList();

        private void Add(List<string> asked, IReadOnlyDictionary<string, UserReputation> loaded)
        {
            _asked.UnionWith(asked);

            foreach (var (name, reputation) in loaded)
            {
                Known[name] = reputation;
            }
        }
    }

    /// <summary>One other song that rode along on a container grab, as the history shows it.</summary>
    private sealed record BundledSongData(long SongId, string Title);
}
