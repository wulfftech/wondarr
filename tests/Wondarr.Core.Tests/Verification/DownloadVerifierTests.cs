using System.Text.Json;
using Wondarr.Core.Media;
using Wondarr.Core.Metadata;
using Wondarr.Core.Metadata.AcoustId;
using Wondarr.Core.Metadata.Deezer;
using Wondarr.Core.Tagging;
using Wondarr.Core.Verification;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Wondarr.Core.Tests.Verification;

/// <summary>
/// The verification rules of MATCHING_ENGINE.md §6.5: every branch of the probe, duration, fingerprint
/// and AcoustID steps, so that "zero wrong-recording imports" holds when the file name lied.
/// </summary>
public sealed class DownloadVerifierTests
{
    private const string GetLuckyId = "833f00e1-781f-4edd-90e4-e52712618862";
    private const string DuplicateId = "b7c6d5e4-f3a2-4b1c-9d8e-7f6a5b4c3d2e";
    private const string LittleLionManId = "a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d";
    private const string LiveTakeId = "0f5c8b1e-6a3f-4c0a-8d8e-2b6f1a9c7d33";

    private static readonly MediaInfo Mp3 = new(
        Codec: "mp3",
        Container: "mp3",
        BitrateKbps: 320,
        SampleRate: 44100,
        BitDepth: null,
        Channels: 2,
        DurationMs: 369000,
        IsLossless: false,
        SizeBytes: 9_000_000);

    [Fact]
    public async Task Fails_when_the_file_does_not_decode()
    {
        var (verifier, _, fingerprinter, client) = Create(probe: new MediaProbeResult(false, null, "Invalid data found"));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Failed);
        result.Reason.Should().Be("Not decodable: Invalid data found");
        result.MeasuredQualityId.Should().BeNull();
        fingerprinter.Windows.Should().BeEmpty();
        client.Lookups.Should().BeEmpty();
    }

    [Fact]
    public async Task Fails_when_the_duration_is_off()
    {
        var (verifier, _, fingerprinter, _) = Create(probe: Probed(Mp3 with { DurationMs = 248000 }));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Failed);
        result.Reason.Should().Be("Duration 248 s is 121 s off the song's 369 s (tolerance 3 s)");
        result.Media.Should().NotBeNull();
        fingerprinter.Windows.Should().BeEmpty();
    }

    [Fact]
    public async Task Fails_when_fpcalc_produces_no_fingerprint()
    {
        var (verifier, _, _, client) = Create(
            fingerprinter: new FakeFingerprinter(
                new FingerprintResult(false, null, 369, FingerprintWindow.Start, "fpcalc exited 1")));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Failed);
        result.Reason.Should().Be("Fingerprint failed: fpcalc exited 1");
        client.Lookups.Should().BeEmpty();
    }

    [Fact]
    public async Task Passes_unverified_when_acoustid_is_not_configured()
    {
        var (verifier, _, _, _) = Create(lookup: new AcoustIdLookupResult(AcoustIdStatus.NotConfigured, [], null));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Passed);
        result.FingerprintVerified.Should().BeFalse();
        result.Reason.Should().Be("AcoustID not configured; verified by probe and duration only");
    }

    [Theory]
    [InlineData(AcoustIdStatus.RateLimited)]
    [InlineData(AcoustIdStatus.Unavailable)]
    public async Task Defers_when_acoustid_cannot_answer(AcoustIdStatus status)
    {
        var (verifier, _, _, _) = Create(lookup: new AcoustIdLookupResult(status, [], null));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Deferred);
        result.Reason.Should().Be("AcoustID unavailable; will retry");
    }

    [Fact]
    public async Task Defers_when_acoustid_rejects_the_client_key()
    {
        var (verifier, _, _, _) = Create(lookup: new AcoustIdLookupResult(AcoustIdStatus.InvalidKey, [], "invalid API key"));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Deferred);
        result.Reason.Should().StartWith("AcoustID rejected the client key").And.Contain("Metadata services");
        result.KeyRejected.Should().BeTrue("the import bounds how long it waits on a key that will not mend itself");
    }

    [Fact]
    public async Task Defers_without_blaming_the_file_when_ffprobe_or_the_decode_check_times_out()
    {
        var (verifier, _, fingerprinter, client) = Create(
            probe: new MediaProbeResult(false, null, "ffprobe timed out", TimedOut: true));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Deferred);
        result.Reason.Should().Contain("in time");
        result.TimedOut.Should().BeTrue("the import bounds how often it tries a file that is always too slow");
        result.KeyRejected.Should().BeFalse();
        fingerprinter.Windows.Should().BeEmpty();
        client.Lookups.Should().BeEmpty();
    }

    [Fact]
    public async Task Defers_without_blaming_the_file_when_fpcalc_times_out()
    {
        var (verifier, _, _, client) = Create(
            fingerprinter: new FakeFingerprinter(
                new FingerprintResult(false, null, 369, FingerprintWindow.Start, "fpcalc timed out", TimedOut: true)));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Deferred);
        result.TimedOut.Should().BeTrue();
        result.Media.Should().NotBeNull();
        client.Lookups.Should().BeEmpty();
    }

    [Fact]
    public async Task Fails_when_acoustid_rejects_the_fingerprint()
    {
        var (verifier, _, _, _) = Create(
            lookup: new AcoustIdLookupResult(AcoustIdStatus.InvalidFingerprint, [], "invalid fingerprint"));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Failed);
        result.Reason.Should().Be("invalid fingerprint");
    }

    [Fact]
    public async Task Passes_when_the_songs_recording_is_the_one_that_matched()
    {
        var (verifier, _, _, _) = Create(lookup: Fixture("lookup-match.json"));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Passed);
        result.FingerprintVerified.Should().BeTrue();
        result.MatchedRecordingId.Should().Be(GetLuckyId);
        result.LearnedMbRecordingId.Should().BeNull();
        result.AcoustId.Should().Be("9ff43b6a-4f16-427c-93c2-92307ca505e0");
        result.FingerprintScore.Should().Be(0.962);
        result.MeasuredQualityId.Should().Be(MeasuredQuality.FromMediaInfo(Mp3));
        result.Media.Should().Be(Mp3);
    }

    [Fact]
    public async Task A_transcoded_file_is_reported_at_its_source_quality()
    {
        // The probe still runs — the file has to decode and be the right length — but a YouTube
        // grab transcoded to AAC is ranked as the Opus stream it was, not the AAC it became.
        var (verifier, _, _, _) = Create(lookup: Fixture("lookup-match.json"));

        var result = await verifier.VerifyAsync(
            Request() with { SourceQualityId = 28 },
            CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Passed);
        result.MeasuredQualityId.Should().Be(28);
        result.MeasuredQualityId.Should().NotBe(MeasuredQuality.FromMediaInfo(Mp3));
        result.Media.Should().Be(Mp3);
    }

    [Fact]
    public async Task Needs_review_for_a_score_below_the_accept_threshold()
    {
        var (verifier, _, _, _) = Create(lookup: Fixture("lookup-low-score.json"));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.NeedsReview);
        result.Reason.Should().Be("Fingerprint score 0.61 is below 0.7");
        result.FingerprintVerified.Should().BeFalse();
    }

    [Fact]
    public async Task Fails_for_a_score_below_the_accept_threshold_when_strict()
    {
        var (verifier, _, _, _) = Create(lookup: Fixture("lookup-low-score.json"), strict: true);

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Failed);
        result.Reason.Should().Be("Fingerprint score 0.61 is below 0.7");
    }

    [Fact]
    public async Task Fails_when_the_fingerprint_belongs_to_another_recording()
    {
        var (verifier, _, fingerprinter, client) = Create(lookup: Fixture("lookup-other-recording.json"));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Failed);
        result.Reason.Should().Be(
            $"Fingerprint belongs to a different recording: Get Lucky (live) ({LiveTakeId}), score 0.95");

        // The start of the file named a different recording, so the middle of the file was tried once.
        fingerprinter.Windows.Should().Equal(FingerprintWindow.Start, FingerprintWindow.Middle);
        client.Lookups.Should().HaveCount(2);
    }

    [Fact]
    public async Task Marks_a_clear_different_recording_so_the_import_can_learn_from_it()
    {
        var (verifier, _, _, _) = Create(lookup: Fixture("lookup-other-recording.json"));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Failed);
        result.DifferentRecording.Should().BeTrue();
    }

    [Fact]
    public async Task Hands_on_the_title_of_a_surely_identified_other_recording()
    {
        var other = Lookup("Instant Crush", "Daft Punk", 337.0);
        var (verifier, _, _, _) = Create(lookup: other, secondLookup: other);

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.DifferentRecording.Should().BeTrue();
        result.OtherRecordingTitle.Should().Be("Instant Crush");
    }

    [Fact]
    public async Task Hands_on_no_title_when_the_other_recording_scores_below_the_accept_score()
    {
        var unsure = new AcoustIdLookupResult(
            AcoustIdStatus.Ok,
            [new AcoustIdResult("9d8c7b6a-5f4e-4d3c-8b2a-1f0e9d8c7b6a", 0.5, [new AcoustIdRecording("f0e1d2c3-b4a5-4968-8776-655443322110", "Instant Crush", 337.0, ["Daft Punk"])])],
            null);
        var (verifier, _, _, _) = Create(lookup: unsure, secondLookup: unsure);

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Failed);
        result.DifferentRecording.Should().BeTrue();
        result.OtherRecordingTitle.Should().BeNull("a title is blocked for good, so only a sure fingerprint may name it");
    }

    [Fact]
    public async Task Does_not_mark_a_failure_when_the_wanted_recording_is_among_the_results_at_a_low_score()
    {
        var weak = new AcoustIdLookupResult(
            AcoustIdStatus.Ok,
            [new AcoustIdResult("9d8c7b6a-5f4e-4d3c-8b2a-1f0e9d8c7b6a", 0.2, [new AcoustIdRecording(GetLuckyId, "Other Title", 369.0, ["Daft Punk"])])],
            null);
        var (verifier, _, _, _) = Create(lookup: weak, secondLookup: weak);

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Failed);
        result.Reason.Should().Contain("different recording");
        result.DifferentRecording.Should().BeFalse();
    }

    [Fact]
    public async Task Does_not_mark_a_length_or_a_decode_failure()
    {
        var (lengthVerifier, _, _, _) = Create(probe: Probed(Mp3 with { DurationMs = 248000 }));
        var (decodeVerifier, _, _, _) = Create(probe: new MediaProbeResult(false, null, "Invalid data found"));

        var length = await lengthVerifier.VerifyAsync(Request(), CancellationToken.None);
        var decode = await decodeVerifier.VerifyAsync(Request(), CancellationToken.None);

        length.Outcome.Should().Be(VerificationOutcome.Failed);
        length.DifferentRecording.Should().BeFalse();
        decode.Outcome.Should().Be(VerificationOutcome.Failed);
        decode.DifferentRecording.Should().BeFalse();
    }

    [Fact]
    public async Task Rejects_a_live_recording_when_the_song_is_the_studio_take()
    {
        // Deezer-only song: nothing but the title, the artist, the flags and the length can decide.
        var (verifier, _, _, _) = Create(lookup: Fixture("lookup-other-recording.json"));

        var result = await verifier.VerifyAsync(
            Request(mbid: null, title: "Get Lucky"),
            CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Failed);
        result.Reason.Should().Contain("Get Lucky (live)");
        result.FingerprintVerified.Should().BeFalse();
    }

    [Fact]
    public async Task Passes_for_a_same_title_duplicate_without_changing_the_mbid()
    {
        var (verifier, _, _, _) = Create(lookup: Fixture("lookup-same-title-duplicate.json"));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Passed);
        result.FingerprintVerified.Should().BeTrue();
        result.MatchedRecordingId.Should().Be(DuplicateId);
        result.MatchedRecordingId.Should().NotBe(GetLuckyId);
        result.LearnedMbRecordingId.Should().BeNull();
        result.Reason.Should().Be($"Matched a same-titled recording {DuplicateId} (MusicBrainz duplicate)");
    }

    [Fact]
    public async Task Passes_for_a_same_title_duplicate_that_names_only_a_featured_artist()
    {
        var (verifier, _, _, _) = Create(lookup: Lookup("Get Lucky", "Pharrell Williams", 369));

        var result = await verifier.VerifyAsync(
            Request() with { CreditedArtists = ["Daft Punk", "Pharrell Williams"] },
            CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Passed);
        result.FingerprintVerified.Should().BeTrue();
    }

    [Fact]
    public async Task Learns_the_main_artists_recording_when_a_featured_artists_is_listed_first()
    {
        var lookup = new AcoustIdLookupResult(
            AcoustIdStatus.Ok,
            [
                new AcoustIdResult("acoustid-1", 0.98,
                [
                    new AcoustIdRecording("guest-recording", "Get Lucky", 369, ["Pharrell Williams"]),
                    new AcoustIdRecording("main-recording", "Get Lucky", 369, ["Daft Punk"]),
                ]),
            ],
            null);
        var (verifier, _, _, _) = Create(lookup: lookup);

        var result = await verifier.VerifyAsync(
            Request(mbid: null) with { CreditedArtists = ["Daft Punk", "Pharrell Williams"] },
            CancellationToken.None);

        result.LearnedMbRecordingId.Should().Be("main-recording");
    }

    [Fact]
    public async Task Learns_the_mbid_for_a_deezer_only_song()
    {
        var (verifier, _, _, _) = Create(lookup: Fixture("lookup-same-title-duplicate.json"));

        var result = await verifier.VerifyAsync(Request(mbid: null), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Passed);
        result.FingerprintVerified.Should().BeTrue();
        result.LearnedMbRecordingId.Should().Be(DuplicateId);
        result.MatchedRecordingId.Should().BeNull();
    }

    [Fact]
    public async Task A_file_acoustid_does_not_know_passes_when_its_artist_tag_names_the_artist()
    {
        var (verifier, _, _, _) = Create(lookup: Fixture("lookup-empty.json"), tagReader: new FakeTagReader("Daft Punk"));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Passed);
        result.FingerprintVerified.Should().BeFalse();
        result.Reason.Should().Be("Not in AcoustID; verified by probe, duration and the artist tag (Daft Punk)");
    }

    [Fact]
    public async Task A_converted_file_is_judged_by_the_name_it_was_downloaded_under()
    {
        var (verifier, _, _, _) = Create(lookup: Fixture("lookup-empty.json"), tagReader: new FakeTagReader(null));

        var result = await verifier.VerifyAsync(
            Request() with
            {
                Path = "/downloads/Get Lucky - Daft Punk.wondarr-convert.mp3",
                OriginalPath = "/downloads/Get Lucky - Daft Punk.flac",
            },
            CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Passed);
        result.Reason.Should().Contain("file name (Daft Punk)");
    }

    [Fact]
    public async Task A_file_acoustid_does_not_know_fails_when_it_names_another_artist()
    {
        var (verifier, _, _, _) = Create(lookup: Fixture("lookup-empty.json"), tagReader: new FakeTagReader("Diskoflex"));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Failed);
        result.Reason.Should().Be("Not in AcoustID, and the artist tag names another artist (Diskoflex)");
        result.DifferentRecording.Should().BeFalse("only a fingerprint says which recording a file is");
        result.OtherArtist.Should().BeTrue("the import counts it as a file that was not the song");
    }

    [Theory]
    [InlineData(false, VerificationOutcome.NeedsReview)]
    [InlineData(true, VerificationOutcome.Failed)]
    public async Task A_file_acoustid_does_not_know_that_names_no_artist_is_left_for_review(bool strict, VerificationOutcome expected)
    {
        var (verifier, _, _, _) = Create(lookup: Fixture("lookup-empty.json"), strict: strict, tagReader: new FakeTagReader(null));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(expected);
        result.Reason.Should().Be("Not in AcoustID, and nothing in the file names the artist");
    }

    [Fact]
    public async Task Without_acoustid_a_file_that_names_another_artist_fails_too()
    {
        var (verifier, _, _, _) = Create(
            lookup: new AcoustIdLookupResult(AcoustIdStatus.NotConfigured, [], null),
            tagReader: new FakeTagReader("Diskoflex"));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Failed);
        result.Reason.Should().Be("AcoustID not configured, and the artist tag names another artist (Diskoflex)");
    }

    [Fact]
    public async Task A_fingerprint_match_is_not_held_against_the_tags()
    {
        var (verifier, _, _, _) = Create(lookup: Fixture("lookup-match.json"), tagReader: new FakeTagReader("Someone Else"));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Passed);
        result.FingerprintVerified.Should().BeTrue();
    }

    [Fact]
    public async Task Passes_unverified_when_acoustid_does_not_know_the_fingerprint()
    {
        var (verifier, _, fingerprinter, _) = Create(lookup: Fixture("lookup-empty.json"));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Passed);
        result.FingerprintVerified.Should().BeFalse();
        result.Reason.Should().Be("Not in AcoustID; verified by probe and duration only");

        // Nothing was named at all, so there is nothing the middle window could correct.
        fingerprinter.Windows.Should().Equal(FingerprintWindow.Start);
    }

    [Fact]
    public async Task Passes_unverified_when_acoustid_knows_the_fingerprint_but_no_recording()
    {
        var (verifier, _, fingerprinter, _) = Create(lookup: Fixture("lookup-no-recordings.json"));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Passed);
        result.FingerprintVerified.Should().BeFalse();
        result.Reason.Should().Be("Not in AcoustID; verified by probe and duration only");
        fingerprinter.Windows.Should().Equal(FingerprintWindow.Start);
    }

    [Fact]
    public async Task Keeps_the_first_verdict_when_the_middle_window_is_no_better()
    {
        var (verifier, _, _, _) = Create(
            lookup: Fixture("lookup-other-recording.json"),
            secondLookup: Fixture("lookup-empty.json"));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        // An unknown middle fingerprint is not evidence that the start of the file was misread.
        result.Outcome.Should().Be(VerificationOutcome.Failed);
        result.Reason.Should().Contain("Get Lucky (live)");
    }

    [Fact]
    public async Task Keeps_the_middle_windows_verdict_when_it_matches()
    {
        var (verifier, _, fingerprinter, _) = Create(
            lookup: Fixture("lookup-other-recording.json"),
            secondLookup: Fixture("lookup-match.json"));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Passed);
        result.FingerprintVerified.Should().BeTrue();
        result.MatchedRecordingId.Should().Be(GetLuckyId);
        fingerprinter.Windows.Should().Equal(FingerprintWindow.Start, FingerprintWindow.Middle);
    }

    [Fact]
    public async Task The_middle_window_only_upgrades_a_verdict_to_a_verified_pass()
    {
        // The start names a live take (Failed); the middle gets a low score on the wanted MBID, which is
        // not a confirmation of anything and must not soften a positively identified wrong recording.
        var (verifier, _, fingerprinter, _) = Create(
            lookup: Fixture("lookup-other-recording.json"),
            secondLookup: Fixture("lookup-low-score.json"));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Failed);
        result.Reason.Should().Contain("Get Lucky (live)");
        result.FingerprintVerified.Should().BeFalse();
        fingerprinter.Windows.Should().Equal(FingerprintWindow.Start, FingerprintWindow.Middle);
    }

    [Fact]
    public async Task A_deezer_only_song_without_a_duration_is_held_against_the_probed_length()
    {
        // Deezer gave no length; the file's own duration is what the candidate recording is judged by.
        var (verifier, _, _, _) = Create(lookup: Fixture("lookup-same-title-duplicate.json"));

        var result = await verifier.VerifyAsync(Request(mbid: null, durationMs: null), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Passed);
        result.FingerprintVerified.Should().BeTrue();
        result.LearnedMbRecordingId.Should().Be(DuplicateId);
    }

    [Fact]
    public async Task A_deezer_only_song_without_a_duration_still_rejects_a_recording_of_another_length()
    {
        // The probed file is 240 s, the same-titled candidate is 369 s: not the same recording.
        var (verifier, _, _, _) = Create(
            probe: Probed(Mp3 with { DurationMs = 240_000 }),
            lookup: Fixture("lookup-same-title-duplicate.json"));

        var result = await verifier.VerifyAsync(Request(mbid: null, durationMs: null), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Failed);
    }

    [Fact]
    public async Task A_chapter_style_subtitle_on_the_recording_is_still_the_song()
    {
        // Backlog 2026-09-29-19, case 1: AcoustID titles the recording "MALAMENTE (Cap.1: Augurio)".
        var (verifier, _, _, _) = Create(
            probe: Probed(Mp3 with { DurationMs = 150_000 }),
            lookup: Fixture("lookup-non-version-subtitle.json"));

        var result = await verifier.VerifyAsync(
            Request(mbid: null, title: "Malamente", artist: "Rosalía", durationMs: 150_000),
            CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Passed);
        result.FingerprintVerified.Should().BeTrue();
        result.LearnedMbRecordingId.Should().Be("c1d2e3f4-a5b6-4c7d-8e9f-0a1b2c3d4e5f");
    }

    [Theory]
    [InlineData("Malamente [Chapter 3]")]
    [InlineData("Malamente - Capítulo IV: Augurio")]
    [InlineData("Malamente (Capitulo 1: Augurio)")]
    [InlineData("Malamente (CAP. 2)")]
    [InlineData("Malamente (Chap. 12)")]
    [InlineData("Malamente (Act II)")]
    [InlineData("Malamente (Acto 1)")]
    [InlineData("Malamente (ACTO 1)")]
    [InlineData("Malamente (Capítulo 2)")]
    [InlineData("Malamente (Capítulo IV: Augurio)")]
    public async Task Each_kind_of_chapter_suffix_is_dropped(string recordingTitle)
    {
        var (verifier, _, _, _) = Create(
            probe: Probed(Mp3 with { DurationMs = 150_000 }),
            lookup: Lookup(recordingTitle, "Rosalía", 150.2));

        var result = await verifier.VerifyAsync(
            Request(mbid: null, title: "Malamente", artist: "Rosalía", durationMs: 150_000),
            CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Passed);
    }

    [Theory]
    // Versions the parser knows.
    [InlineData("Get Lucky (Live)")]
    [InlineData("Get Lucky (Live at Coachella)")]
    [InlineData("Get Lucky - Live")]
    [InlineData("Get Lucky (Radio Edit)")]
    [InlineData("Get Lucky (Cap.1: Augurio) (Live)")]
    [InlineData("Get Lucky (Acoustic)")]
    [InlineData("Get Lucky (Demo) (Cap.1)")]
    // Versions it does not know: none of these may pass for the studio song.
    [InlineData("Get Lucky (Taylor's Version)")]
    [InlineData("Get Lucky (8-bit version)")]
    [InlineData("Get Lucky (En Vivo)")]
    [InlineData("Get Lucky (Ao Vivo)")]
    [InlineData("Get Lucky (Acústico)")]
    [InlineData("Get Lucky (Remixed by X)")]
    [InlineData("Get Lucky (Reprise)")]
    [InlineData("Get Lucky (Interlude)")]
    [InlineData("Get Lucky (Pt. 2)")]
    [InlineData("Get Lucky (Part 2)")]
    [InlineData("Get Lucky (Rework)")]
    [InlineData("Get Lucky (Mashup)")]
    [InlineData("Get Lucky (Session)")]
    [InlineData("Get Lucky (Alternate Take)")]
    // A chapter marker does not excuse a version word in the same suffix.
    [InlineData("Get Lucky (Cap.1: Piano Version)")]
    [InlineData("Get Lucky (Chapter 2: Reprise)")]
    [InlineData("Get Lucky (Cap. 3 - Orchestral)")]
    [InlineData("Get Lucky (Act II: Interlude)")]
    [InlineData("Get Lucky [Capítulo 4: Directo]")]
    [InlineData("Get Lucky (Cap.1: Remezcla)")]
    [InlineData("Get Lucky (Cap.1: Bootleg)")]
    [InlineData("Get Lucky (Cap.1: Recorded at Home)")]
    [InlineData("Get Lucky (Cap.1: Intro)")]
    [InlineData("Get Lucky (Cap.1: Megamix)")]
    // The chapter marker and the version word together: the parser and the strip rule agree.
    [InlineData("Get Lucky (Act 1: Live)")]
    [InlineData("Get Lucky (Cap 1 - Remix)")]
    [InlineData("Get Lucky (Chapter 1) (Live)")]
    // A chapter word followed by something that is not a number or a real roman numeral.
    [InlineData("Get Lucky (Cap Civil)")]
    [InlineData("Get Lucky (Act Clic)")]
    [InlineData("Get Lucky (Act I Love You)")]
    // Not a chapter marker followed by a number.
    [InlineData("Get Lucky (Chapter)")]
    [InlineData("Get Lucky (Capital 1)")]
    [InlineData("Get Lucky (Actually 2)")]
    public async Task A_subtitle_that_is_not_a_plain_chapter_marker_rejects_a_studio_song(string recordingTitle)
    {
        var (verifier, _, _, _) = Create(lookup: Lookup(recordingTitle, "Daft Punk", 369.0));

        var result = await verifier.VerifyAsync(Request(mbid: null), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Failed);
        result.Reason.Should().Contain("different recording");
    }

    [Fact]
    public async Task A_version_song_does_not_take_the_chapter_subtitled_studio_recording()
    {
        // The song is the live take; the recording is a chapter-subtitled studio one: the hard flags differ.
        var (verifier, _, _, _) = Create(lookup: Lookup("Get Lucky (Cap.1: Augurio)", "Daft Punk", 369.0));

        var result = await verifier.VerifyAsync(
            Request(mbid: null, title: "Get Lucky (Live)", flags: VersionFlags.Live),
            CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Failed);
    }

    [Theory]
    [InlineData("Other Song (Cap.1: Augurio)")]
    [InlineData("Other Song - Cap.1")]
    [InlineData("Get Lucky Tonight (Cap.1)")]
    [InlineData("Get Lucky (Cap.1) (Cap.2)")]
    [InlineData("Get Lucky (Cap.1) [Augurio]")]
    [InlineData("Get Lucky - Cap.1 - Augurio")]
    public async Task A_different_song_with_a_chapter_subtitle_rejects(string recordingTitle)
    {
        var (verifier, _, _, _) = Create(lookup: Lookup(recordingTitle, "Daft Punk", 369.0));

        var result = await verifier.VerifyAsync(Request(mbid: null), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Failed);
    }

    [Fact]
    public async Task A_chapter_subtitle_does_not_loosen_the_artist_rule()
    {
        var (verifier, _, _, _) = Create(lookup: Lookup("Get Lucky (Cap.1: Augurio)", "Somebody Else", 369.0));

        var result = await verifier.VerifyAsync(Request(mbid: null), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Failed);
    }

    [Fact]
    public async Task A_duplicate_ten_seconds_longer_than_the_song_passes_at_the_default_tolerance()
    {
        // Backlog 2026-09-29-19, case 2: "Little Lion Man" is 238 s, the MusicBrainz duplicate 247 s. The
        // file is 240 s, 2 s off the song (inside the default 3 s tolerance) and 7 s off the duplicate.
        var (verifier, _, _, _) = Create(
            probe: Probed(Mp3 with { DurationMs = 240_000 }),
            lookup: Fixture("lookup-duplicate-of-another-length.json"));

        var result = await verifier.VerifyAsync(
            Request(mbid: LittleLionManId, title: "Little Lion Man", artist: "Mumford & Sons", durationMs: 238_000),
            CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Passed);
        result.FingerprintVerified.Should().BeTrue();
        result.MatchedRecordingId.Should().Be("e5f6a7b8-c9d0-4e1f-a2b3-c4d5e6f7a8b9");
    }

    [Theory]
    [InlineData(250.0, true)]
    [InlineData(230.0, true)]
    [InlineData(250.5, false)]
    [InlineData(260.0, false)]
    [InlineData(200.0, false)]
    public async Task A_duplicate_must_be_within_ten_seconds_of_the_files_length(double duplicateSeconds, bool passes)
    {
        var (verifier, _, _, _) = Create(
            probe: Probed(Mp3 with { DurationMs = 240_000 }),
            lookup: Lookup("Little Lion Man", "Mumford & Sons", duplicateSeconds));

        var result = await verifier.VerifyAsync(
            Request(mbid: LittleLionManId, title: "Little Lion Man", artist: "Mumford & Sons", durationMs: 238_000),
            CancellationToken.None);

        result.Outcome.Should().Be(passes ? VerificationOutcome.Passed : VerificationOutcome.Failed);
    }

    [Fact]
    public async Task A_song_without_a_stored_length_gets_only_the_profile_tolerance_for_a_duplicate()
    {
        // 7 s off the file: inside the 10 s window of a song that has a length, outside the 3 s tolerance.
        var (verifier, _, _, _) = Create(
            probe: Probed(Mp3 with { DurationMs = 240_000 }),
            lookup: Fixture("lookup-duplicate-of-another-length.json"));

        var result = await verifier.VerifyAsync(
            Request(mbid: null, title: "Little Lion Man", artist: "Mumford & Sons", durationMs: null),
            CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Failed);
    }

    [Fact]
    public async Task A_song_without_a_stored_length_still_takes_a_duplicate_inside_the_profile_tolerance()
    {
        var (verifier, _, _, _) = Create(
            probe: Probed(Mp3 with { DurationMs = 245_000 }),
            lookup: Fixture("lookup-duplicate-of-another-length.json"));

        var result = await verifier.VerifyAsync(
            Request(mbid: null, title: "Little Lion Man", artist: "Mumford & Sons", durationMs: null),
            CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Passed);
    }

    [Fact]
    public async Task A_profile_tolerance_wider_than_ten_seconds_widens_the_duplicate_window()
    {
        var (verifier, _, _, _) = Create(
            probe: Probed(Mp3 with { DurationMs = 240_000 }),
            lookup: Lookup("Little Lion Man", "Mumford & Sons", 254.0));

        var result = await verifier.VerifyAsync(
            Request(mbid: LittleLionManId, title: "Little Lion Man", artist: "Mumford & Sons", durationMs: 238_000, toleranceMs: 15_000),
            CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Passed);
    }

    [Fact]
    public async Task A_recording_without_a_length_is_the_song_when_the_file_matches_the_songs_own_length()
    {
        // Production, 2026-12-30: the MusicBrainz recording has no length, so the right file was refused twice.
        var (verifier, _, _, _) = Create(
            probe: Probed(Mp3 with { DurationMs = 213_000 }),
            lookup: Lookup("Picking Up The Pieces", "Bob the Builder", null));

        var result = await verifier.VerifyAsync(
            Request(mbid: null, title: "Picking Up The Pieces (Album Version)", artist: "Bob The Builder", durationMs: 212_000),
            CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Passed);
        result.FingerprintVerified.Should().BeTrue();
        result.LearnedMbRecordingId.Should().Be("f0e1d2c3-b4a5-4968-8776-655443322110");
    }

    [Fact]
    public async Task A_duplicate_without_a_length_passes_without_changing_the_mbid()
    {
        var (verifier, _, _, _) = Create(lookup: Lookup("Get Lucky", "Daft Punk", null));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Passed);
        result.LearnedMbRecordingId.Should().BeNull();
    }

    [Theory]
    [InlineData("Get Lucky", "Daft Punk", null, 369_000)]
    [InlineData("Get Lucky", "Daft Punk", 369_000, 0)]
    [InlineData("Get Lucky (Live)", "Daft Punk", 369_000, 369_000)]
    [InlineData("Get Lucky", "Somebody Else", 369_000, 369_000)]
    [InlineData("Other Song", "Daft Punk", 369_000, 369_000)]
    public async Task A_recording_without_a_length_is_refused_when_nothing_else_vouches_for_it(
        string title, string artist, int? songMs, int fileMs)
    {
        // In order: no length on the song, none on the file, a live take, another artist, another title.
        var (verifier, _, _, _) = Create(
            probe: Probed(Mp3 with { DurationMs = fileMs }),
            lookup: Lookup(title, artist, null));

        var result = await verifier.VerifyAsync(Request(mbid: null, durationMs: songMs), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Failed);
    }

    [Fact]
    public async Task A_recording_with_a_matching_length_is_learned_before_one_without_a_length()
    {
        const string withLength = "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d";
        var lookup = new AcoustIdLookupResult(
            AcoustIdStatus.Ok,
            [
                new AcoustIdResult(
                    "9d8c7b6a-5f4e-4d3c-8b2a-1f0e9d8c7b6a",
                    0.95,
                    [
                        new AcoustIdRecording("f0e1d2c3-b4a5-4968-8776-655443322110", "Get Lucky", null, ["Daft Punk"]),
                        new AcoustIdRecording(withLength, "Get Lucky", 369.0, ["Daft Punk"]),
                    ]),
            ],
            null);
        var (verifier, _, _, _) = Create(lookup: lookup);

        var result = await verifier.VerifyAsync(Request(mbid: null), CancellationToken.None);

        result.LearnedMbRecordingId.Should().Be(withLength);
    }

    [Fact]
    public async Task A_recording_without_a_length_is_refused_beside_a_same_titled_one_of_another_length()
    {
        // Same title and artist at 300 s: the audio may be that version, whatever the other entry leaves out.
        var (verifier, _, _, _) = Create(lookup: Lookup(
            ("Get Lucky", "Daft Punk", null),
            ("Get Lucky", "Daft Punk", 300.0)));

        var result = await verifier.VerifyAsync(Request(mbid: null), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Failed);
    }

    [Fact]
    public async Task A_main_artists_recording_without_a_length_is_learned_before_a_credited_artists_with_one()
    {
        var (verifier, _, _, _) = Create(lookup: Lookup(
            ("Get Lucky", "Pharrell Williams", 369.0),
            ("Get Lucky", "Daft Punk", null)));

        var result = await verifier.VerifyAsync(
            Request(mbid: null) with { CreditedArtists = ["Daft Punk", "Pharrell Williams"] },
            CancellationToken.None);

        result.LearnedMbRecordingId.Should().Be("00000000-0000-4000-8000-000000000001");
    }

    /// <summary>One AcoustID result at 0.95 holding several recordings, their ids numbered from 0.</summary>
    private static AcoustIdLookupResult Lookup(params (string Title, string Artist, double? Seconds)[] recordings) =>
        new(
            AcoustIdStatus.Ok,
            [
                new AcoustIdResult(
                    "9d8c7b6a-5f4e-4d3c-8b2a-1f0e9d8c7b6a",
                    0.95,
                    [.. recordings.Select((entry, index) => new AcoustIdRecording($"00000000-0000-4000-8000-{index:000000000000}", entry.Title, entry.Seconds, [entry.Artist]))]),
            ],
            null);

    /// <summary>One AcoustID result at 0.95 holding one recording.</summary>
    private static AcoustIdLookupResult Lookup(string title, string artist, double? durationSeconds) =>
        new(
            AcoustIdStatus.Ok,
            [new AcoustIdResult("9d8c7b6a-5f4e-4d3c-8b2a-1f0e9d8c7b6a", 0.95, [new AcoustIdRecording("f0e1d2c3-b4a5-4968-8776-655443322110", title, durationSeconds, [artist])])],
            null);

    private static VerificationRequest Request(
        string? mbid = GetLuckyId,
        string title = "Get Lucky",
        int? durationMs = 369000,
        string artist = "Daft Punk",
        VersionFlags flags = VersionFlags.None,
        int toleranceMs = 3000) =>
        new("/downloads/Get Lucky.mp3", mbid, title, [artist], durationMs, flags, DurationToleranceMs: toleranceMs);

    private static MediaProbeResult Probed(MediaInfo info) => new(true, info, null);

    private static FingerprintResult Print(FingerprintWindow window, string fingerprint) =>
        new(true, fingerprint, 369, window, null);

    private static (
        DownloadVerifier Verifier,
        FakeMediaProbe Probe,
        FakeFingerprinter Fingerprinter,
        FakeAcoustIdClient Client) Create(
        MediaProbeResult? probe = null,
        FakeFingerprinter? fingerprinter = null,
        AcoustIdLookupResult? lookup = null,
        AcoustIdLookupResult? secondLookup = null,
        bool strict = false,
        ITagReader? tagReader = null,
        IDeezerPreviewSource? preview = null)
    {
        var fakeProbe = new FakeMediaProbe(probe ?? Probed(Mp3));
        var fakeFingerprinter = fingerprinter ?? new FakeFingerprinter(
            Print(FingerprintWindow.Start, "FINGERPRINT-START"),
            Print(FingerprintWindow.Middle, "FINGERPRINT-MIDDLE"));

        var fakeClient = new FakeAcoustIdClient(
            lookup ?? Fixture("lookup-empty.json"),
            secondLookup ?? Fixture("lookup-empty.json"));

        var options = new AcoustIdOptions { ClientKey = "test-key-0123456789", Strict = strict };

        var verifier = new DownloadVerifier(
            fakeProbe,
            fakeFingerprinter,
            fakeClient,
            new StaticOptionsMonitor<AcoustIdOptions>(options),
            NullLogger<DownloadVerifier>.Instance,
            tagReader,
            preview);

        return (verifier, fakeProbe, fakeFingerprinter, fakeClient);
    }

    /// <summary>Reads one recorded AcoustID response into the shape the client would have produced.</summary>
    internal static AcoustIdLookupResult Fixture(string name)
    {
        var path = Path.Combine(FindRepositoryRoot(), "tests", "fixtures", "acoustid", name);

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var results = new List<AcoustIdResult>();

        foreach (var result in document.RootElement.GetProperty("results").EnumerateArray())
        {
            var recordings = new List<AcoustIdRecording>();

            if (result.TryGetProperty("recordings", out var elements))
            {
                foreach (var recording in elements.EnumerateArray())
                {
                    recordings.Add(new AcoustIdRecording(
                        recording.GetProperty("id").GetString()!,
                        recording.TryGetProperty("title", out var title) ? title.GetString() : null,
                        recording.TryGetProperty("duration", out var duration) ? duration.GetDouble() : null,
                        [.. recording.GetProperty("artists").EnumerateArray()
                            .Select(artist => artist.GetProperty("name").GetString()!)]));
                }
            }

            results.Add(new AcoustIdResult(
                result.GetProperty("id").GetString()!,
                result.GetProperty("score").GetDouble(),
                recordings));
        }

        return new AcoustIdLookupResult(AcoustIdStatus.Ok, results, null);
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "tests", "fixtures")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException($"Could not find tests/fixtures above {AppContext.BaseDirectory}");
    }

    /// <summary>A probe that answers with what the test queued.</summary>
    private sealed class FakeMediaProbe : IMediaProbe
    {
        private readonly MediaProbeResult _result;

        public FakeMediaProbe(MediaProbeResult result) => _result = result;

        public Task<MediaProbeResult> ProbeAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(_result);
    }

    /// <summary>A fingerprinter that hands out the queued fingerprints and records which window was asked for.</summary>
    private sealed class FakeFingerprinter : IFingerprinter
    {
        private readonly Queue<FingerprintResult> _results;

        public FakeFingerprinter(params FingerprintResult[] results) => _results = new Queue<FingerprintResult>(results);

        /// <summary>The windows asked for, in order.</summary>
        public List<FingerprintWindow> Windows { get; } = [];

        /// <summary>The raw fingerprint handed out for the whole file.</summary>
        public RawFingerprintResult Raw { get; set; } = new(false, null, "nothing was queued");

        /// <summary>How many raw fingerprints were asked for.</summary>
        public int RawCalls { get; private set; }

        public Task<RawFingerprintResult> RawFingerprintAsync(string path, int maxSeconds, CancellationToken cancellationToken)
        {
            RawCalls++;

            return Task.FromResult(Raw);
        }

        public Task<FingerprintResult> FingerprintAsync(
            string path,
            FingerprintWindow window,
            int trackDurationMs,
            CancellationToken cancellationToken)
        {
            Windows.Add(window);

            return Task.FromResult(_results.Count > 0
                ? _results.Dequeue()
                : new FingerprintResult(false, null, trackDurationMs / 1000, window, "nothing was queued"));
        }
    }

    /// <summary>An AcoustID client that hands out the queued lookups and records the fingerprints it was given.</summary>
    private sealed class FakeAcoustIdClient : IAcoustIdClient
    {
        private readonly Queue<AcoustIdLookupResult> _lookups;

        public FakeAcoustIdClient(params AcoustIdLookupResult[] lookups) => _lookups = new Queue<AcoustIdLookupResult>(lookups);

        /// <summary>The fingerprints asked about, in order.</summary>
        public List<string> Lookups { get; } = [];

        public Task<AcoustIdLookupResult> LookupAsync(
            string fingerprint,
            int durationSeconds,
            CancellationToken cancellationToken)
        {
            Lookups.Add(fingerprint);

            return Task.FromResult(_lookups.Count > 0
                ? _lookups.Dequeue()
                : new AcoustIdLookupResult(AcoustIdStatus.NotConfigured, [], null));
        }

        public Task<AcoustIdLookupResult> CheckKeyAsync(string clientKey, CancellationToken cancellationToken) =>
            Task.FromResult(new AcoustIdLookupResult(AcoustIdStatus.NotConfigured, [], null));
    }

    /// <summary>An <see cref="IOptionsMonitor{T}"/> over one instance.</summary>
    private sealed class StaticOptionsMonitor<T> : IOptionsMonitor<T>
    {
        public StaticOptionsMonitor(T value) => CurrentValue = value;

        public T CurrentValue { get; }

        public T Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}

/// <summary>Answers every read with one artist tag, or with no tags at all.</summary>
internal sealed class FakeTagReader(string? artist) : ITagReader
{
    public FileTags? Read(string path) => artist is null
        ? null
        : new FileTags(null, artist, null, null, null, null, null, null, null, null, null, null, null, null, null);
}
