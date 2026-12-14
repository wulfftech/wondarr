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

/// <summary>Step 4 of M-93: a file AcoustID cannot vouch for is held against its Deezer preview.</summary>
public sealed class DownloadVerifierPreviewTests
{
    private static readonly MediaInfo Mp3 = new("mp3", "mp3", 320, 44100, null, 2, 369000, false, 9_000_000);

    private static readonly uint[] Track = Items(1, 600);
    private static readonly uint[] SameClip = Track[100..320];
    private static readonly uint[] OtherClip = Items(2, 220);

    [Fact]
    public async Task A_matching_preview_verifies_the_file_and_skips_the_artist_check()
    {
        var (verifier, preview, fingerprinter) = Create(Clip(SameClip, identified: false), tagReader: new FakeTagReader("Diskoflex"));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Passed);
        result.FingerprintVerified.Should().BeTrue();
        result.Reason.Should().Be("Not in AcoustID; the audio matches the song's Deezer preview");
        result.DifferentRecording.Should().BeFalse();
        result.OtherArtist.Should().BeFalse();
        preview.Requests.Should().ContainSingle();
        fingerprinter.RawCalls.Should().Be(1);
    }

    [Fact]
    public async Task A_matching_preview_verifies_a_file_when_acoustid_is_not_configured()
    {
        var (verifier, _, _) = Create(
            Clip(SameClip, identified: true),
            lookup: new AcoustIdLookupResult(AcoustIdStatus.NotConfigured, [], null));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.FingerprintVerified.Should().BeTrue();
        result.Reason.Should().Be("AcoustID not configured; the audio matches the song's Deezer preview");
    }

    [Theory]
    [InlineData(false, VerificationOutcome.NeedsReview)]
    [InlineData(true, VerificationOutcome.Failed)]
    public async Task An_identified_mismatch_leaves_a_file_that_names_the_artist_for_review(bool strict, VerificationOutcome expected)
    {
        var (verifier, _, _) = Create(Clip(OtherClip, identified: true), strict: strict, tagReader: new FakeTagReader("Daft Punk"));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(expected);
        result.Reason.Should().Be("Not in AcoustID, and the audio does not match the song's Deezer preview");
        result.DifferentRecording.Should().BeFalse("a wrong Deezer id must not teach the import to block titles");
        result.FingerprintVerified.Should().BeFalse();
        result.LearnedMbRecordingId.Should().BeNull();
    }

    [Fact]
    public async Task An_identified_mismatch_with_no_tag_reader_leaves_the_file_for_review()
    {
        var (verifier, _, _) = Create(Clip(OtherClip, identified: true));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.NeedsReview);
    }

    [Fact]
    public async Task An_identified_mismatch_does_not_save_a_file_that_names_another_artist()
    {
        var (verifier, _, _) = Create(Clip(OtherClip, identified: true), tagReader: new FakeTagReader("Diskoflex"));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Failed);
        result.Reason.Should().Be("Not in AcoustID, and the artist tag names another artist (Diskoflex)");
        result.OtherArtist.Should().BeTrue();
    }

    [Fact]
    public async Task An_identified_mismatch_with_no_artist_named_still_asks_for_review()
    {
        var (verifier, _, _) = Create(Clip(OtherClip, identified: true), tagReader: new FakeTagReader(null));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.NeedsReview);
        result.Reason.Should().Be("Not in AcoustID, and the audio does not match the song's Deezer preview");
    }

    [Fact]
    public async Task A_mismatch_against_a_track_found_only_by_name_changes_nothing()
    {
        var (verifier, _, _) = Create(Clip(OtherClip, identified: false), tagReader: new FakeTagReader("Daft Punk"));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Passed);
        result.Reason.Should().Be("Not in AcoustID; verified by probe, duration and the artist tag (Daft Punk)");
    }

    [Fact]
    public async Task An_inconclusive_comparison_changes_nothing()
    {
        var noisy = Noisy(SameClip, 0.27);
        var (verifier, _, _) = Create(Clip(noisy, identified: true));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Passed);
        result.Reason.Should().Be("Not in AcoustID; verified by probe and duration only");
    }

    [Fact]
    public async Task A_mismatch_on_a_file_longer_than_the_raw_cap_is_inconclusive_but_a_match_counts()
    {
        var longFile = Mp3 with { DurationMs = 1_201_000 };
        var request = Request() with { SongDurationMs = 1_201_000 };

        var (mismatching, _, _) = Create(Clip(OtherClip, identified: true), media: longFile);
        var mismatch = await mismatching.VerifyAsync(request, CancellationToken.None);

        mismatch.Outcome.Should().Be(VerificationOutcome.Passed);
        mismatch.Reason.Should().Be("Not in AcoustID; verified by probe and duration only");

        var (matching, _, _) = Create(Clip(SameClip, identified: true), media: longFile);
        var match = await matching.VerifyAsync(request, CancellationToken.None);

        match.FingerprintVerified.Should().BeTrue();
    }

    [Fact]
    public async Task No_clip_changes_nothing()
    {
        var (verifier, _, fingerprinter) = Create(clip: null, tagReader: new FakeTagReader("Daft Punk"));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Reason.Should().Be("Not in AcoustID; verified by probe, duration and the artist tag (Daft Punk)");
        fingerprinter.RawCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_file_whose_whole_fingerprint_cannot_be_read_changes_nothing()
    {
        var (verifier, _, fingerprinter) = Create(Clip(SameClip, identified: true));
        fingerprinter.Raw = new RawFingerprintResult(false, null, "fpcalc exited 3");

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Reason.Should().Be("Not in AcoustID; verified by probe and duration only");
    }

    [Fact]
    public async Task The_request_carries_the_songs_ids_and_the_files_length()
    {
        var (verifier, preview, _) = Create(clip: null);

        await verifier.VerifyAsync(
            Request() with { DeezerId = 42, Isrcs = ["GBDUW0000059"] },
            CancellationToken.None);

        var asked = preview.Requests.Should().ContainSingle().Subject;
        asked.DeezerId.Should().Be(42);
        asked.Isrcs.Should().Equal("GBDUW0000059");
        asked.FileDurationMs.Should().Be(369000);
        asked.DurationToleranceMs.Should().Be(3000);
    }

    [Fact]
    public async Task A_verified_acoustid_pass_never_asks_deezer()
    {
        var (verifier, preview, _) = Create(Clip(SameClip, true), lookup: LookupOf("lookup-match.json"));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.FingerprintVerified.Should().BeTrue();
        preview.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task An_acoustid_failure_never_asks_deezer()
    {
        var (verifier, preview, _) = Create(Clip(SameClip, true), lookup: LookupOf("lookup-other-recording.json"));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Failed);
        preview.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task An_acoustid_deferral_never_asks_deezer()
    {
        var (verifier, preview, _) = Create(
            Clip(SameClip, true),
            lookup: new AcoustIdLookupResult(AcoustIdStatus.Unavailable, [], null));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.Deferred);
        preview.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_low_acoustid_score_never_asks_deezer()
    {
        var (verifier, preview, _) = Create(Clip(SameClip, true), lookup: LookupOf("lookup-low-score.json"));

        var result = await verifier.VerifyAsync(Request(), CancellationToken.None);

        result.Outcome.Should().Be(VerificationOutcome.NeedsReview);
        preview.Requests.Should().BeEmpty();
    }

    private static DeezerPreviewClip Clip(uint[] items, bool identified) => new(items, identified);

    private static AcoustIdLookupResult LookupOf(string name) =>
        DownloadVerifierTests.Fixture(name);

    private static VerificationRequest Request() =>
        new("/downloads/Get Lucky.mp3", "833f00e1-781f-4edd-90e4-e52712618862", "Get Lucky", ["Daft Punk"], 369000, VersionFlags.None, DurationToleranceMs: 3000);

    private static (DownloadVerifier Verifier, FakePreview Preview, FakeRawFingerprinter Fingerprinter) Create(
        DeezerPreviewClip? clip,
        AcoustIdLookupResult? lookup = null,
        bool strict = false,
        ITagReader? tagReader = null,
        MediaInfo? media = null)
    {
        var fingerprinter = new FakeRawFingerprinter { Raw = new RawFingerprintResult(true, Track, null) };
        var preview = new FakePreview(clip);
        var client = new FakeClient(lookup ?? new AcoustIdLookupResult(AcoustIdStatus.Ok, [], null));

        var verifier = new DownloadVerifier(
            new FakeProbe(media ?? Mp3),
            fingerprinter,
            client,
            new FixedOptions(new AcoustIdOptions { ClientKey = "test-key-0123456789", Strict = strict }),
            NullLogger<DownloadVerifier>.Instance,
            tagReader,
            preview);

        return (verifier, preview, fingerprinter);
    }

    private static uint[] Items(int seed, int count)
    {
        var random = new Random(seed);
        var items = new uint[count];

        for (var i = 0; i < count; i++)
        {
            items[i] = unchecked((uint)random.NextInt64(0, 1L << 32));
        }

        return items;
    }

    private static uint[] Noisy(uint[] items, double rate)
    {
        var random = new Random(99);

        return [.. items.Select(item =>
        {
            for (var bit = 0; bit < 32; bit++)
            {
                if (random.NextDouble() < rate)
                {
                    item ^= 1u << bit;
                }
            }

            return item;
        })];
    }

    private sealed class FakeProbe(MediaInfo info) : IMediaProbe
    {
        public Task<MediaProbeResult> ProbeAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(new MediaProbeResult(true, info, null));
    }

    private sealed class FakeRawFingerprinter : IFingerprinter
    {
        public RawFingerprintResult Raw { get; set; } = new(false, null, "none");

        public int RawCalls { get; private set; }

        public Task<FingerprintResult> FingerprintAsync(
            string path,
            FingerprintWindow window,
            int trackDurationMs,
            CancellationToken cancellationToken) =>
            Task.FromResult(new FingerprintResult(true, "FINGERPRINT", trackDurationMs / 1000, window, null));

        public Task<RawFingerprintResult> RawFingerprintAsync(string path, int maxSeconds, CancellationToken cancellationToken)
        {
            RawCalls++;

            return Task.FromResult(Raw);
        }
    }

    private sealed class FakeClient(AcoustIdLookupResult lookup) : IAcoustIdClient
    {
        public Task<AcoustIdLookupResult> LookupAsync(string fingerprint, int durationSeconds, CancellationToken cancellationToken) =>
            Task.FromResult(lookup);

        public Task<AcoustIdLookupResult> CheckKeyAsync(string clientKey, CancellationToken cancellationToken) =>
            Task.FromResult(lookup);
    }

    private sealed class FakePreview(DeezerPreviewClip? clip) : IDeezerPreviewSource
    {
        public List<DeezerPreviewRequest> Requests { get; } = [];

        public Task<DeezerPreviewClip?> GetClipAsync(DeezerPreviewRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);

            return Task.FromResult(clip);
        }
    }

    private sealed class FixedOptions(AcoustIdOptions value) : IOptionsMonitor<AcoustIdOptions>
    {
        public AcoustIdOptions CurrentValue => value;

        public AcoustIdOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<AcoustIdOptions, string?> listener) => null;
    }
}
