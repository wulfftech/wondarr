using System.Globalization;
using System.Text.RegularExpressions;
using Wondarr.Core.Identity;
using Wondarr.Core.Media;
using Wondarr.Core.Metadata;
using Wondarr.Core.Metadata.AcoustId;
using Wondarr.Core.Metadata.Deezer;
using Wondarr.Core.Tagging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Wondarr.Core.Verification;

/// <summary>What the import pipeline should do with a downloaded file (MATCHING_ENGINE.md §6.5 step 4).</summary>
public enum VerificationOutcome
{
    /// <summary>Import it.</summary>
    Passed,

    /// <summary>Import it with a low-confidence badge, or not, depending on the profile.</summary>
    NeedsReview,

    /// <summary>Reject it and try the next candidate.</summary>
    Failed,

    /// <summary>The verdict could not be reached — AcoustID is down or throttling; retry later.</summary>
    Deferred,
}

/// <summary>Everything verification needs to know about the file and the song it is supposed to be.</summary>
/// <param name="Path">The downloaded file to verify.</param>
/// <param name="SongMbRecordingId">The MusicBrainz recording the song wants, or <c>null</c> for a Deezer-only song.</param>
/// <param name="SongTitle">The song's title, as the user's source gave it.</param>
/// <param name="MainArtists">The song's main artists.</param>
/// <param name="SongDurationMs">The song's known length in milliseconds, or <c>null</c> when unknown.</param>
/// <param name="SongFlags">The version flags the song carries.</param>
/// <param name="DurationToleranceMs">How far the file may be from the song's length before it is the wrong file.</param>
/// <param name="SourceQualityId">
/// The quality of the file the download <em>was</em>, when the import transcoded it on the way in
/// (a YouTube grab is the Opus stream's OPUS-160 whatever the library's output policy turns it
/// into), or <see langword="null"/> to report what the probe measures.
/// </param>
/// <param name="DeezerId">The song's Deezer track id, which names the preview the audio is held against, or <c>null</c>.</param>
/// <param name="Isrcs">The song's ISRCs, the second way to the preview, or <c>null</c>.</param>
/// <param name="OriginalPath">
/// The downloaded file, when <paramref name="Path"/> is a converted copy under a temporary name, or
/// <c>null</c>. Its tags and its name are what may name the artist.
/// </param>
/// <param name="CreditedArtists">
/// Every artist the song credits, featured ones included: a same-titled recording AcoustID names may name any of
/// them when none names a main artist. <c>null</c> when only <paramref name="MainArtists"/> are known.
/// </param>
public sealed record VerificationRequest(
    string Path,
    string? SongMbRecordingId,
    string SongTitle,
    IReadOnlyList<string> MainArtists,
    int? SongDurationMs,
    VersionFlags SongFlags,
    int DurationToleranceMs,
    long? SourceQualityId = null,
    long? DeezerId = null,
    IReadOnlyList<string>? Isrcs = null,
    string? OriginalPath = null,
    IReadOnlyList<string>? CreditedArtists = null);

/// <summary>The verdict on one downloaded file, with the reason the history shows.</summary>
/// <param name="Outcome">What to do with the file.</param>
/// <param name="Reason">A human-readable line for the history; never a key or a fingerprint.</param>
/// <param name="Media">What ffprobe measured, or <c>null</c> when the file does not decode.</param>
/// <param name="MeasuredQualityId">The quality the file actually is, or <c>null</c> when it does not decode.</param>
/// <param name="AcoustId">The best matching AcoustID, or <c>null</c>.</param>
/// <param name="FingerprintScore">That AcoustID's score, or <c>null</c>.</param>
/// <param name="MatchedRecordingId">The recording the song's own MBID was confirmed against, or <c>null</c>.</param>
/// <param name="LearnedMbRecordingId">The recording a Deezer-only song learned its MBID from, or <c>null</c>.</param>
/// <param name="FingerprintVerified">Whether AcoustID recognised the file as the wanted recording.</param>
/// <param name="KeyRejected">
/// Whether a <see cref="VerificationOutcome.Deferred"/> verdict is because AcoustID refused the client
/// key. That will not mend itself, so the import bounds how long it keeps waiting on it.
/// </param>
/// <param name="DifferentRecording">
/// Whether a <see cref="VerificationOutcome.Failed"/> verdict is because AcoustID knows the file's
/// fingerprint as another recording. That is about the recording the source's file stands for, not
/// about one copy of it (a wrong length or a failed decode is), so the import learns from this
/// verdict alone.
/// </param>
/// <param name="OtherRecordingTitle">
/// The title of the recording AcoustID named instead, when <paramref name="DifferentRecording"/> is set and
/// the recording has a title. A file titled that is not the song either, so the import remembers it.
/// </param>
/// <param name="OtherArtist">
/// Whether a <see cref="VerificationOutcome.Failed"/> verdict is because the file's own tag or name names
/// another artist while AcoustID did not know it. Like <paramref name="DifferentRecording"/> it says the
/// source's file is not this song, so the import counts a compilation miss; there is no other title to learn.
/// </param>
/// <param name="TimedOut">
/// Whether a <see cref="VerificationOutcome.Deferred"/> verdict is because a media tool ran out of time. A
/// file that is always too slow never gets a verdict, so the import bounds how often it tries.
/// </param>
public sealed record VerificationResult(
    VerificationOutcome Outcome,
    string Reason,
    MediaInfo? Media,
    long? MeasuredQualityId,
    string? AcoustId,
    double? FingerprintScore,
    string? MatchedRecordingId,
    string? LearnedMbRecordingId,
    bool FingerprintVerified,
    bool KeyRejected = false,
    bool DifferentRecording = false,
    string? OtherRecordingTitle = null,
    bool OtherArtist = false,
    bool TimedOut = false);

/// <summary>Decides whether a downloaded file is the wanted recording.</summary>
public interface IDownloadVerifier
{
    /// <summary>Verifies one downloaded file.</summary>
    /// <param name="request">The file and the song it is supposed to be.</param>
    /// <param name="cancellationToken">Cancels the probe, the fingerprints and the lookups.</param>
    /// <returns>The verdict and the reason for it.</returns>
    Task<VerificationResult> VerifyAsync(VerificationRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// The verification step of the import pipeline (MATCHING_ENGINE.md §6.5): probe the file, check its
/// length, fingerprint it and ask AcoustID what it is. Every branch stops at the first failure and
/// explains itself, because the reason is what the history and the UI show.
/// </summary>
/// <remarks>
/// An AcoustID outage defers the file rather than importing it unverified: "we could not ask" is not
/// evidence that the file is right. A file AcoustID simply does not know is a different thing, and is
/// imported on probe and duration alone with <see cref="VerificationResult.FingerprintVerified"/> false.
/// </remarks>
public sealed partial class DownloadVerifier : IDownloadVerifier
{
    /// <summary>
    /// How far a same-titled recording's stored length may be from the file's measured length when the
    /// profile's tolerance is smaller (a MusicBrainz duplicate of the same song is often several seconds off).
    /// </summary>
    private const int DuplicateLengthWindowMs = 10_000;

    /// <summary>Words (and word prefixes, accents folded) that make a chapter-style suffix a version after all.</summary>
    private static readonly string[] ChapterBlockedWords =
    [
        "version", "versao", "take", "mix", "remix", "remezcla", "rework", "bootleg", "flip", "vip", "mashup",
        "record", "session", "piano", "orchestr", "reprise", "interlude", "skit", "intro", "outro", "vivo",
        "directo", "live", "acoustic", "acustic", "demo",
    ];

    private readonly IMediaProbe _probe;
    private readonly IFingerprinter _fingerprinter;
    private readonly IAcoustIdClient _client;
    private readonly IOptionsMonitor<AcoustIdOptions> _options;
    private readonly ILogger<DownloadVerifier> _logger;
    private readonly ITagReader? _tagReader;
    private readonly IDeezerPreviewSource? _preview;

    /// <summary>Initialises a new instance of the <see cref="DownloadVerifier"/> class.</summary>
    /// <param name="probe">Measures the file and checks that it decodes.</param>
    /// <param name="fingerprinter">Produces the Chromaprint fingerprints.</param>
    /// <param name="client">Answers what recording a fingerprint belongs to.</param>
    /// <param name="options">The score thresholds and the strict switch.</param>
    /// <param name="logger">Logs one line per file at Information.</param>
    /// <param name="tagReader">
    /// Reads the artist a file AcoustID cannot vouch for names. Without one (a test host) such a file
    /// passes on its length, as it did before the artist check.
    /// </param>
    /// <param name="preview">
    /// Finds the song's Deezer preview, which a file AcoustID cannot vouch for is held against. Without
    /// one (a test host) there is no such check.
    /// </param>
    public DownloadVerifier(
        IMediaProbe probe,
        IFingerprinter fingerprinter,
        IAcoustIdClient client,
        IOptionsMonitor<AcoustIdOptions> options,
        ILogger<DownloadVerifier> logger,
        ITagReader? tagReader = null,
        IDeezerPreviewSource? preview = null)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(fingerprinter);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _probe = probe;
        _fingerprinter = fingerprinter;
        _client = client;
        _options = options;
        _logger = logger;
        _tagReader = tagReader;
        _preview = preview;
    }

    /// <inheritdoc />
    public async Task<VerificationResult> VerifyAsync(
        VerificationRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var probed = await _probe.ProbeAsync(request.Path, cancellationToken).ConfigureAwait(false);

        // A tool that ran out of time has said nothing about the file: a long FLAC on a NAS busy with
        // a Plex transcode times out and is perfectly good. Ask again later, never blocklist it.
        if (probed.TimedOut)
        {
            return TimedOut($"Could not check the file in time: {probed.Error ?? "a media tool timed out"}");
        }

        // 1. It has to decode: real format and real bitrate are what the import runs on.
        if (!probed.Decodable || probed.Info is null)
        {
            return Failed($"Not decodable: {probed.Error ?? "the file has no audio stream"}");
        }

        var media = probed.Info;

        // A transcoded file is ranked as the source it came from (ADR-0008): the probe still runs —
        // the file has to decode and be the right length — but what the import records is the
        // quality of the stream that was downloaded, not the one the transcode wrote.
        var quality = request.SourceQualityId ?? MeasuredQuality.FromMediaInfo(media);

        // 2. It has to be as long as the song (a YouTube rip of a video with an intro fails here).
        if (request.SongDurationMs is { } songMs
            && media.DurationMs > 0
            && Math.Abs(media.DurationMs - songMs) > request.DurationToleranceMs)
        {
            var difference = Math.Abs(media.DurationMs - songMs);

            return Failed(
                $"Duration {Seconds(media.DurationMs)} s is {Seconds(difference)} s off the song's "
                    + $"{Seconds(songMs)} s (tolerance {Seconds(request.DurationToleranceMs)} s)",
                media,
                quality);
        }

        // 3. Fingerprint the start of the file.
        var fingerprint = await _fingerprinter
            .FingerprintAsync(request.Path, FingerprintWindow.Start, media.DurationMs, cancellationToken)
            .ConfigureAwait(false);

        if (fingerprint.TimedOut)
        {
            return TimedOut(
                $"Could not fingerprint the file in time: {fingerprint.Error ?? "a media tool timed out"}",
                media,
                quality);
        }

        if (!fingerprint.Success || fingerprint.Fingerprint is null)
        {
            return Failed(
                $"Fingerprint failed: {fingerprint.Error ?? "fpcalc returned no fingerprint"}",
                media,
                quality);
        }

        // 4. Ask AcoustID what it is.
        var lookup = await _client
            .LookupAsync(fingerprint.Fingerprint, fingerprint.DurationSeconds, cancellationToken)
            .ConfigureAwait(false);

        var options = _options.CurrentValue;
        var verdict = WithoutEvaluation(lookup);

        if (verdict is null)
        {
            verdict = Evaluate(request, lookup, options, media.DurationMs);

            // 5. The start of the file names a different recording. DJ talk-over and long intros do
            // that, so the middle of the file gets one more chance before the download is rejected.
            if (verdict.Outcome == VerificationOutcome.Failed && HasRecordings(lookup))
            {
                var second = await FingerprintMiddleAsync(request, media, cancellationToken).ConfigureAwait(false);

                if (second is not null)
                {
                    var secondLookup = await _client
                        .LookupAsync(second.Fingerprint!, second.DurationSeconds, cancellationToken)
                        .ConfigureAwait(false);

                    if (secondLookup.Status == AcoustIdStatus.Ok)
                    {
                        var secondVerdict = Evaluate(request, secondLookup, options, media.DurationMs);

                        // Only a verified pass replaces the first window's verdict: "AcoustID does not know
                        // the middle either" is not evidence that the start was misread, and a low score
                        // there would turn a positively identified wrong recording into a review.
                        if (secondVerdict.Outcome == VerificationOutcome.Passed && secondVerdict.FingerprintVerified)
                        {
                            verdict = secondVerdict;
                            lookup = secondLookup;
                        }
                    }
                }
            }
        }

        // 6. Only the length vouches for the file (AcoustID does not know it, or is not set up).
        var onLengthOnly = verdict.Outcome == VerificationOutcome.Passed && !verdict.FingerprintVerified;

        // 5b. AcoustID could not vouch for it, but Deezer has a 30 s clip of most songs: find the clip inside
        // the file. A match proves the recording, and the audio has then answered what the artist check asks.
        var previewVerdict = onLengthOnly
            ? await ComparePreviewAsync(request, media, cancellationToken).ConfigureAwait(false)
            : null;

        if (previewVerdict is { Verdict: PreviewVerdict.Match })
        {
            verdict = verdict with
            {
                Reason = $"{BasisOf(verdict)}; the audio matches the song's Deezer preview",
                FingerprintVerified = true,
            };
        }
        else if (onLengthOnly)
        {
            var basis = BasisOf(verdict);

            // The length alone vouches for the file, so it has to say whose song it is. Same-titled songs by
            // other artists are everywhere and AcoustID rarely knows obscure ones; on 2026-11-06, 11 of
            // production's 16 such imports were someone else's song.
            if (_tagReader is not null)
            {
                verdict = WithArtistEvidence(verdict, request, options);
            }

            // Another recording, said by a clip whose track Deezer's id or ISRC named: a pass on length
            // alone is no longer enough. Not a different recording as far as the import's learning goes:
            // a wrong Deezer id must not teach it to block titles.
            if (previewVerdict is { Verdict: PreviewVerdict.Mismatch } && verdict.Outcome != VerificationOutcome.Failed)
            {
                verdict = verdict with
                {
                    Outcome = options.Strict ? VerificationOutcome.Failed : VerificationOutcome.NeedsReview,
                    Reason = $"{basis}, and the audio does not match the song's Deezer preview",
                    FingerprintVerified = false,
                };
            }
        }

        LogVerified(_logger, request.Path, verdict.Outcome, verdict.Reason);

        return Finish(verdict, media, quality, lookup, keyRejected: lookup.Status == AcoustIdStatus.InvalidKey);
    }

    /// <summary>"Not in AcoustID" or "AcoustID not configured": what the verdict stood on before the later steps.</summary>
    private static string BasisOf(Verdict verdict) => verdict.Reason.Split(';')[0];

    /// <summary>
    /// Holds the file against the song's Deezer preview. Only a verdict that matters comes back: a match, or
    /// a mismatch against a track found by Deezer id or ISRC (a name-only mismatch can be another recording
    /// of the same title, so it says nothing). <c>null</c> for everything else.
    /// </summary>
    private async Task<PreviewComparison?> ComparePreviewAsync(
        VerificationRequest request,
        MediaInfo media,
        CancellationToken cancellationToken)
    {
        if (_preview is null || media.DurationMs <= 0)
        {
            return null;
        }

        var clip = await _preview
            .GetClipAsync(
                new DeezerPreviewRequest(
                    request.DeezerId,
                    request.Isrcs ?? [],
                    request.SongTitle,
                    request.MainArtists,
                    request.SongFlags,
                    media.DurationMs,
                    request.DurationToleranceMs),
                cancellationToken)
            .ConfigureAwait(false);

        if (clip is null)
        {
            return null;
        }

        var track = await _fingerprinter.RawFingerprintAsync(request.Path, 0, cancellationToken).ConfigureAwait(false);

        if (!track.Success || track.Items is null)
        {
            return null;
        }

        var comparison = PreviewMatcher.Compare(clip.Items, track.Items);

        return comparison.Verdict switch
        {
            PreviewVerdict.Match => comparison,

            // Past the cap the whole-file fingerprint stops, so the clip may lie in the part never read.
            PreviewVerdict.Mismatch when clip.Identified && media.DurationMs <= IFingerprinter.MaxRawSeconds * 1000 => comparison,
            _ => null,
        };
    }

    /// <summary>
    /// Holds a pass that only the length supports against what the file says about its artist
    /// (<see cref="ArtistEvidence"/>): another artist named fails it, as a different recording would, and
    /// no artist named at all leaves it for review (a failure when the profile is strict).
    /// </summary>
    private Verdict WithArtistEvidence(Verdict verdict, VerificationRequest request, AcoustIdOptions options)
    {
        if (request.MainArtists.Count == 0)
        {
            return verdict;
        }

        var named = request.OriginalPath ?? request.Path;
        var evidence = ArtistEvidence.Judge(_tagReader!.Read(named), named, request.MainArtists);

        // "Not in AcoustID" or "AcoustID not configured": what the verdict stood on before this step.
        var basis = BasisOf(verdict);

        return evidence.Kind switch
        {
            ArtistEvidenceKind.Named => verdict with
            {
                Reason = $"{basis}; verified by probe, duration and the {evidence.Source} ({evidence.Artist})",
            },
            ArtistEvidenceKind.Other => new Verdict(
                VerificationOutcome.Failed,
                $"{basis}, and the {evidence.Source} names another artist ({evidence.Artist})",
                OtherArtist: true),
            _ => new Verdict(
                options.Strict ? VerificationOutcome.Failed : VerificationOutcome.NeedsReview,
                $"{basis}, and nothing in the file names the artist"),
        };
    }

    /// <summary>Fingerprints the middle window, or <c>null</c> when fpcalc fails there too.</summary>
    private async Task<FingerprintResult?> FingerprintMiddleAsync(
        VerificationRequest request,
        MediaInfo media,
        CancellationToken cancellationToken)
    {
        var middle = await _fingerprinter
            .FingerprintAsync(request.Path, FingerprintWindow.Middle, media.DurationMs, cancellationToken)
            .ConfigureAwait(false);

        return middle.Success && middle.Fingerprint is not null ? middle : null;
    }

    /// <summary>The verdicts that need no evaluation, or <c>null</c> when the lookup has to be evaluated.</summary>
    private static Verdict? WithoutEvaluation(AcoustIdLookupResult lookup) => lookup.Status switch
    {
        AcoustIdStatus.NotConfigured => new Verdict(
            VerificationOutcome.Passed,
            "AcoustID not configured; verified by probe and duration only"),

        AcoustIdStatus.Unavailable or AcoustIdStatus.RateLimited => new Verdict(
            VerificationOutcome.Deferred,
            "AcoustID unavailable; will retry"),

        AcoustIdStatus.InvalidKey => new Verdict(
            VerificationOutcome.Deferred,
            "AcoustID rejected the client key; check it in Settings → General → Metadata services"),

        AcoustIdStatus.InvalidFingerprint or AcoustIdStatus.Error => new Verdict(
            VerificationOutcome.Failed,
            lookup.Error ?? "AcoustID could not read the fingerprint"),

        _ => null,
    };

    /// <summary>Applies the matching rules of MATCHING_ENGINE.md §6.5 to one lookup.</summary>
    private static Verdict Evaluate(
        VerificationRequest request,
        AcoustIdLookupResult lookup,
        AcoustIdOptions options,
        int probedDurationMs)
    {
        // Best first: the service sorts by score, but nothing promises that.
        var results = lookup.Results.OrderByDescending(result => result.Score).ToList();

        var wanted = request.SongMbRecordingId;
        if (!string.IsNullOrWhiteSpace(wanted))
        {
            var match = results.FirstOrDefault(result => result.Recordings.Any(
                recording => string.Equals(recording.Id, wanted, StringComparison.OrdinalIgnoreCase)));

            if (match is not null)
            {
                if (match.Score >= options.AcceptScore)
                {
                    return new Verdict(
                        VerificationOutcome.Passed,
                        $"Fingerprint matches the song's MusicBrainz recording {wanted} "
                            + $"(score {Score(match.Score)})",
                        FingerprintVerified: true,
                        MatchedRecordingId: wanted);
                }

                if (match.Score >= options.ReviewScore)
                {
                    var reason = $"Fingerprint score {Score(match.Score)} is below {Score(options.AcceptScore)}";

                    return options.Strict
                        ? new Verdict(VerificationOutcome.Failed, reason)
                        : new Verdict(VerificationOutcome.NeedsReview, reason);
                }
            }
        }

        // Either the song has no MBID yet (Deezer-only), or the wanted recording is not among the
        // results: the same song under another MusicBrainz id is still the song.
        var sameTitle = SameTitleMatch(request, results, options.AcceptScore, probedDurationMs);
        if (sameTitle is { } duplicate)
        {
            var recording = duplicate.Recording;

            return string.IsNullOrWhiteSpace(wanted)
                ? new Verdict(
                    VerificationOutcome.Passed,
                    $"Fingerprint matched \"{recording.Title}\" ({recording.Id}); "
                        + "learned the MusicBrainz recording",
                    FingerprintVerified: true,
                    LearnedMbRecordingId: recording.Id)
                : new Verdict(
                    VerificationOutcome.Passed,
                    $"Matched a same-titled recording {recording.Id} (MusicBrainz duplicate)",
                    FingerprintVerified: true,
                    MatchedRecordingId: recording.Id);
        }

        // AcoustID has no fingerprint for this recording at all — common for new or obscure music.
        return !HasRecordings(lookup)
            ? new Verdict(VerificationOutcome.Passed, "Not in AcoustID; verified by probe and duration only")
            : DifferentRecording(
                results,
                learnable: !WantedRecordingPresent(wanted, results)
                    && SameTitleMatch(request, results, 0, probedDurationMs) is null,
                options.AcceptScore);
    }

    /// <summary>Whether the song's own recording is among the results, at any score.</summary>
    private static bool WantedRecordingPresent(string? wanted, List<AcoustIdResult> results) =>
        !string.IsNullOrWhiteSpace(wanted)
        && results.Any(result => result.Recordings.Any(
            recording => string.Equals(recording.Id, wanted, StringComparison.OrdinalIgnoreCase)));

    /// <summary>The failure that names what the fingerprint actually is.</summary>
    /// <param name="results">The lookup's results, best first.</param>
    /// <param name="learnable">
    /// Whether the verdict says the file is another recording. False when the wanted recording, or a
    /// same-song recording at any score, is among the results: the file may be the right one with a weak match.
    /// </param>
    /// <param name="acceptScore">
    /// The score a match must reach to pass. The recording's title is only handed on when the fingerprint
    /// names it at least that surely: the import blocks every file titled that for the song, for good.
    /// </param>
    private static Verdict DifferentRecording(List<AcoustIdResult> results, bool learnable, double acceptScore)
    {
        var best = results.First(result => result.Recordings.Count > 0);
        var identified = best.Recordings[0];

        return new Verdict(
            VerificationOutcome.Failed,
            $"Fingerprint belongs to a different recording: {identified.Title ?? "unknown title"} "
                + $"({identified.Id}), score {Score(best.Score)}",
            DifferentRecording: learnable,
            OtherRecordingTitle: learnable && best.Score >= acceptScore && !string.IsNullOrWhiteSpace(identified.Title)
                ? identified.Title
                : null);
    }

    /// <summary>
    /// The best result holding a recording that is the same song: same bare title, an overlapping
    /// artist, the same hard version flags, and a length inside the tolerance. A recording that names a main
    /// artist wins over one that names only another credited artist, whichever AcoustID lists first.
    /// </summary>
    /// <remarks>
    /// The hard flags are what keep a live take from passing for the studio recording the song wants
    /// ("Get Lucky (live)" is not "Get Lucky"), which is most of what the fingerprint step is for.
    /// MusicBrainz has no length for some recordings. Such a one counts after those whose length agrees, and
    /// only when the song has a length, which step 2 held the file against, and no same-titled recording of
    /// the fingerprint has a length that disagrees: that one says the audio may be another version.
    /// </remarks>
    private static (AcoustIdResult Result, AcoustIdRecording Recording)? SameTitleMatch(
        VerificationRequest request,
        IReadOnlyList<AcoustIdResult> results,
        double acceptScore,
        int probedDurationMs)
    {
        var main = SameTitled(request, request.MainArtists, results, acceptScore);
        var credited = SameTitled(request, request.CreditedArtists ?? [], results, acceptScore);

        var takesNoLength = request.SongDurationMs is not null
            && probedDurationMs > 0
            && !main.Concat(credited).Any(entry => LengthAgrees(entry.Recording, request, probedDurationMs) == false);

        foreach (var group in new[] { main, credited })
        {
            foreach (var entry in group)
            {
                if (LengthAgrees(entry.Recording, request, probedDurationMs) == true)
                {
                    return entry;
                }
            }

            if (takesNoLength && group.Count > 0)
            {
                // None of them has a length: one that has would have agreed above, or disagreed.
                return group[0];
            }
        }

        return null;
    }

    /// <summary>The recordings, best result first, with the song's bare title and hard flags and one of the artists.</summary>
    private static List<(AcoustIdResult Result, AcoustIdRecording Recording)> SameTitled(
        VerificationRequest request,
        IReadOnlyList<string> artists,
        IReadOnlyList<AcoustIdResult> results,
        double acceptScore)
    {
        // The song's own flags, not the ones its title would parse to: the song is the authority.
        var songTitle = TextMatching.Normalize(VersionFlagParser.Parse(request.SongTitle).BaseTitle);
        var songHardFlags = request.SongFlags & VersionFlagNames.HardFlags;
        var songArtists = artists
            .Select(TextMatching.NormalizeArtist)
            .Where(artist => artist.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

        return
        [
            .. from result in results
               where result.Score >= acceptScore
               from recording in result.Recordings
               where IsSameSong(recording, songTitle, songHardFlags, songArtists)
               select (result, recording),
        ];
    }

    /// <summary>Whether the recording has the song's title, hard flags and an artist of it; its length is not looked at.</summary>
    private static bool IsSameSong(
        AcoustIdRecording recording,
        string songTitle,
        VersionFlags songHardFlags,
        HashSet<string> songArtists)
    {
        if (string.IsNullOrWhiteSpace(recording.Title))
        {
            return false;
        }

        var candidate = VersionFlagParser.Parse(recording.Title);

        return IsSongTitle(candidate.BaseTitle, songTitle)
            && (candidate.Flags & VersionFlagNames.HardFlags) == songHardFlags
            && recording.ArtistNames.Any(artist => songArtists.Contains(TextMatching.NormalizeArtist(artist)));
    }

    /// <summary>Whether the recording is as long as the file, or <c>null</c> when the service gave no length.</summary>
    private static bool? LengthAgrees(AcoustIdRecording recording, VerificationRequest request, int probedDurationMs)
    {
        if (recording.DurationSeconds is not { } durationSeconds)
        {
            return null;
        }

        // A song with a stored length has had the file held against it already (step 2), so the recording is
        // held against the file's measured length, not the song's: a MusicBrainz duplicate of the same song
        // can be several seconds longer or shorter than the song's own recording ("Little Lion Man": 238 s
        // and 247 s). The title, the artist and the hard flags above already agree, so the window is the
        // wider of the profile's tolerance and DuplicateLengthWindowMs. A song without a stored length has had
        // no such check, so the recording gets the plain profile tolerance.
        var windowMs = request.SongDurationMs is null
            ? request.DurationToleranceMs
            : Math.Max(request.DurationToleranceMs, DuplicateLengthWindowMs);

        return probedDurationMs > 0
            && Math.Abs((durationSeconds * 1000) - probedDurationMs) <= windowMs;
    }

    /// <summary>
    /// Whether an AcoustID recording's title (version hints already removed) is the song's: equal, or
    /// equal once <em>one</em> trailing chapter-style suffix is dropped ("MALAMENTE (Cap.1: Augurio)").
    /// </summary>
    /// <remarks>
    /// The parser only knows some version markers ("(Taylor's Version)", "(En Vivo)", "(Reprise)" and "(Pt. 2)"
    /// pass it unflagged), and a wrong match also teaches a Deezer-only song the wrong MusicBrainz id, so
    /// the suffix is dropped only when it starts with a chapter marker and a number or roman numeral and
    /// holds none of the version-ish words in <see cref="ChapterBlockedWords"/>.
    /// </remarks>
    private static bool IsSongTitle(string candidateBaseTitle, string songTitle)
    {
        if (string.Equals(TextMatching.Normalize(candidateBaseTitle), songTitle, StringComparison.Ordinal))
        {
            return true;
        }

        var match = TrailingSuffix().Match(candidateBaseTitle);

        if (!match.Success || !IsChapterSuffix(match.Groups["suffix"].Value))
        {
            return false;
        }

        var stripped = candidateBaseTitle[..match.Index];

        return stripped.Trim().Length > 0
            && string.Equals(TextMatching.Normalize(stripped), songTitle, StringComparison.Ordinal);
    }

    /// <summary>A suffix like "Cap.1: Augurio", "Chapter 3" or "Capítulo IV" that names no version.</summary>
    private static bool IsChapterSuffix(string suffix)
    {
        var folded = TextFolding.RemoveDiacritics(suffix).ToLowerInvariant();

        if (!ChapterMarker().IsMatch(folded))
        {
            return false;
        }

        foreach (var word in NonWord().Split(folded))
        {
            if (word.Length > 3 && word.EndsWith("mix", StringComparison.Ordinal))
            {
                return false;
            }

            foreach (var blocked in ChapterBlockedWords)
            {
                if (word.StartsWith(blocked, StringComparison.Ordinal))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>One trailing "(…)", "[…]" or " - …" suffix, its text in the <c>suffix</c> group.</summary>
    [GeneratedRegex(@"(?:\s*\((?<suffix>[^()]*)\)|\s*\[(?<suffix>[^\[\]]*)\]|\s+[-–—]\s+(?<suffix>(?:(?!\s[-–—]\s).)*))\s*$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex TrailingSuffix();

    /// <summary>
    /// A chapter word (cap, capítulo, chapter, chap, act, acto; accents already folded), then digits or a real
    /// roman numeral (i, v, x only), then the end of the suffix or one of <c>: . - – — )</c>: "Cap.1: X",
    /// "Act II", "Capítulo IV - X", but not "Act I Love You" or "Cap Civil".
    /// </summary>
    [GeneratedRegex(@"^\s*(?:capitulo|chapter|chap|cap|acto|act)\.?\s*(?:\d+|(?=[ivx])x{0,3}(?:ix|iv|v?i{0,3}))\s*(?:$|[:.\-–—)])", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ChapterMarker();

    [GeneratedRegex(@"[^a-z0-9]+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex NonWord();

    private static bool HasRecordings(AcoustIdLookupResult lookup) =>
        lookup.Results.Any(result => result.Recordings.Count > 0);

    /// <summary>"Could not reach a verdict": the import comes back to the file later.</summary>
    private static VerificationResult TimedOut(string reason, MediaInfo? media = null, long? quality = null) =>
        new(VerificationOutcome.Deferred, reason, media, quality, null, null, null, null, false, TimedOut: true);

    /// <summary>A failing verdict with nothing measured to report.</summary>
    private static VerificationResult Failed(string reason, MediaInfo? media = null, long? quality = null) =>
        new(VerificationOutcome.Failed, reason, media, quality, null, null, null, null, false);

    /// <summary>Folds the verdict, what was measured and the winning lookup into the result.</summary>
    private static VerificationResult Finish(
        Verdict verdict,
        MediaInfo media,
        long quality,
        AcoustIdLookupResult lookup,
        bool keyRejected = false)
    {
        var best = lookup.Results.Count > 0 ? lookup.Results.MaxBy(result => result.Score) : null;

        return new VerificationResult(
            verdict.Outcome,
            verdict.Reason,
            media,
            quality,
            best?.Id,
            best?.Score,
            verdict.MatchedRecordingId,
            verdict.LearnedMbRecordingId,
            verdict.FingerprintVerified,
            keyRejected,
            verdict.DifferentRecording,
            verdict.OtherRecordingTitle,
            verdict.OtherArtist);
    }

    /// <summary>Whole seconds, for the lines a human reads.</summary>
    private static string Seconds(int milliseconds) =>
        (milliseconds / 1000).ToString(CultureInfo.InvariantCulture);

    /// <summary>A score with at most two decimals, so "0.61" and "0.7" read as the service sent them.</summary>
    private static string Score(double score) => score.ToString("0.##", CultureInfo.InvariantCulture);

    [LoggerMessage(Level = LogLevel.Information, Message = "Verified {File}: {Outcome} — {Reason}")]
    private static partial void LogVerified(
        ILogger logger,
        string file,
        VerificationOutcome outcome,
        string reason);

    /// <summary>A verdict and the ids it may carry.</summary>
    private sealed record Verdict(
        VerificationOutcome Outcome,
        string Reason,
        bool FingerprintVerified = false,
        string? MatchedRecordingId = null,
        string? LearnedMbRecordingId = null,
        bool DifferentRecording = false,
        string? OtherRecordingTitle = null,
        bool OtherArtist = false);
}
