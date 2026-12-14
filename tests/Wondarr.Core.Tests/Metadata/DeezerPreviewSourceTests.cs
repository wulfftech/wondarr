using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Wondarr.Core.Media;
using Wondarr.Core.Metadata;
using Wondarr.Core.Metadata.Deezer;
using Wondarr.Core.Tests.Media;
using NSubstitute;
using Xunit;

namespace Wondarr.Core.Tests.Metadata;

/// <summary>Where a song's Deezer preview comes from, and what is refused on the way (M-93). Nothing here touches the network.</summary>
public sealed class DeezerPreviewSourceTests : IDisposable
{
    private const string SignedUrl = "https://cdns-preview-a.dzcdn.net/stream/c-abc-1.mp3?hdnea=exp=1~acl=*~hmac=SECRETTOKEN";

    private static readonly uint[] Items = [1, 2, 3, 4, 5];

    private readonly IDeezerClient _deezer = Substitute.For<IDeezerClient>();
    private readonly IFingerprinter _fingerprinter = Substitute.For<IFingerprinter>();
    private readonly RecordingLogger<DeezerPreviewSource> _logger = new();
    private readonly StubHandler _handler = new();
    private readonly DeezerPreviewOptions _options = new();

    public DeezerPreviewSourceTests()
    {
        _deezer.GetFreshPreviewUrlAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(SignedUrl);
        _fingerprinter.RawFingerprintAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new RawFingerprintResult(true, Items, null));
    }

    public void Dispose() => _handler.Dispose();

    [Fact]
    public async Task Uses_the_deezer_id_first_and_says_the_track_was_identified()
    {
        _deezer.GetTrackAsync(10, Arg.Any<CancellationToken>()).Returns(Track(10, 369));

        var clip = await Source().GetClipAsync(Request(deezerId: 10, isrcs: ["GBDUW0000059"]), CancellationToken.None);

        clip.Should().NotBeNull();
        clip!.Identified.Should().BeTrue();
        clip.Items.Should().Equal(Items);
        await _deezer.DidNotReceive().GetTrackByIsrcAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _deezer.DidNotReceive().SearchTracksAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Falls_to_the_isrcs_in_order_and_stops_at_three()
    {
        _deezer.GetTrackByIsrcAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((DeezerTrack?)null);

        var clip = await Source().GetClipAsync(
            Request(isrcs: ["A1", " ", "B2", "C3", "D4", "E5"]),
            CancellationToken.None);

        clip.Should().BeNull();
        Received.InOrder(() =>
        {
            _deezer.GetTrackByIsrcAsync("A1", Arg.Any<CancellationToken>());
            _deezer.GetTrackByIsrcAsync("B2", Arg.Any<CancellationToken>());
            _deezer.GetTrackByIsrcAsync("C3", Arg.Any<CancellationToken>());
        });
        await _deezer.DidNotReceive().GetTrackByIsrcAsync("D4", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_isrc_hit_is_identified()
    {
        _deezer.GetTrackByIsrcAsync("A1", Arg.Any<CancellationToken>()).Returns(Track(20, 370));

        var clip = await Source().GetClipAsync(Request(isrcs: ["A1"]), CancellationToken.None);

        clip!.Identified.Should().BeTrue();
    }

    [Fact]
    public async Task A_track_found_by_id_or_isrc_whose_length_is_too_far_off_is_not_used()
    {
        _deezer.GetTrackAsync(10, Arg.Any<CancellationToken>()).Returns(Track(10, 373));
        _deezer.GetTrackByIsrcAsync("A1", Arg.Any<CancellationToken>()).Returns(Track(11, 300));

        var clip = await Source().GetClipAsync(Request(deezerId: 10, isrcs: ["A1"]), CancellationToken.None);

        clip.Should().BeNull();
        await _deezer.DidNotReceive().GetFreshPreviewUrlAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Searches_by_name_last_and_says_the_track_was_only_found_by_name()
    {
        _deezer.SearchTracksAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Search(Hit(30, "Get Lucky", "Daft Punk", 369)));

        var clip = await Source().GetClipAsync(Request(), CancellationToken.None);

        clip!.Identified.Should().BeFalse();
        await _deezer.Received(1).SearchTracksAsync("Daft Punk Get Lucky", 25, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_search_hit_must_match_artist_title_flags_and_length()
    {
        _deezer.SearchTracksAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Search(
                Hit(31, "Get Lucky", "Diskoflex", 369),
                Hit(32, "Get Unlucky", "Daft Punk", 369),
                Hit(33, "Get Lucky (Live)", "Daft Punk", 369),
                Hit(34, "Get Lucky", "Daft Punk", 400)));

        var clip = await Source().GetClipAsync(Request(), CancellationToken.None);

        clip.Should().BeNull();
        await _deezer.DidNotReceive().GetFreshPreviewUrlAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_search_hit_ignoring_a_soft_version_hint_is_accepted()
    {
        _deezer.SearchTracksAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Search(Hit(35, "Get Lucky (feat. Pharrell Williams)", "Daft Punk", 370)));

        var clip = await Source().GetClipAsync(Request(), CancellationToken.None);

        clip.Should().NotBeNull();
    }

    [Fact]
    public async Task Does_nothing_when_disabled()
    {
        _options.Enabled = false;

        var clip = await Source().GetClipAsync(Request(deezerId: 10, isrcs: ["A1"]), CancellationToken.None);

        clip.Should().BeNull();
        _deezer.ReceivedCalls().Should().BeEmpty();
        _handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("http://cdns-preview-a.dzcdn.net/stream/a.mp3")]
    [InlineData("https://evil.example/stream/a.mp3")]
    [InlineData("https://notdzcdn.net/a.mp3")]
    [InlineData("https://dzcdn.net.evil.example/a.mp3")]
    [InlineData("https://user:pw@cdns-preview-a.dzcdn.net/a.mp3")]
    [InlineData("ftp://cdns-preview-a.dzcdn.net/a.mp3")]
    [InlineData("/relative/a.mp3")]
    [InlineData("")]
    public async Task Refuses_a_preview_url_that_is_not_https_on_dzcdn(string url)
    {
        _deezer.GetTrackAsync(10, Arg.Any<CancellationToken>()).Returns(Track(10, 369));
        _deezer.GetFreshPreviewUrlAsync(10, Arg.Any<CancellationToken>()).Returns(url);

        var clip = await Source().GetClipAsync(Request(deezerId: 10), CancellationToken.None);

        clip.Should().BeNull();
        _handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("https://dzcdn.net/a.mp3")]
    [InlineData("https://CDNS-PREVIEW-A.DZCDN.NET/a.mp3")]
    public async Task Accepts_dzcdn_and_its_subdomains(string url)
    {
        _deezer.GetTrackAsync(10, Arg.Any<CancellationToken>()).Returns(Track(10, 369));
        _deezer.GetFreshPreviewUrlAsync(10, Arg.Any<CancellationToken>()).Returns(url);

        var clip = await Source().GetClipAsync(Request(deezerId: 10), CancellationToken.None);

        clip.Should().NotBeNull();
    }

    [Fact]
    public async Task Does_not_follow_a_redirect()
    {
        _deezer.GetTrackAsync(10, Arg.Any<CancellationToken>()).Returns(Track(10, 369));
        _handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri("https://evil.example/a.mp3") },
        };

        var clip = await Source().GetClipAsync(Request(deezerId: 10), CancellationToken.None);

        clip.Should().BeNull();
        _handler.Requests.Should().ContainSingle();
        TempFiles().Should().BeEmpty();
    }

    [Fact]
    public async Task Refuses_a_clip_over_two_megabytes_by_its_header_and_by_its_stream()
    {
        _deezer.GetTrackAsync(10, Arg.Any<CancellationToken>()).Returns(Track(10, 369));

        _handler.Respond = _ => Ok(new byte[DeezerPreviewSource.MaxClipBytes + 1]);
        (await Source().GetClipAsync(Request(deezerId: 10), CancellationToken.None)).Should().BeNull();

        _handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new MemoryStream(new byte[DeezerPreviewSource.MaxClipBytes + 1])),
        };
        (await Source().GetClipAsync(Request(deezerId: 10), CancellationToken.None)).Should().BeNull();

        TempFiles().Should().BeEmpty();
        await _fingerprinter.DidNotReceive().RawFingerprintAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Deletes_the_temporary_file_after_a_success_and_after_an_unreadable_clip()
    {
        _deezer.GetTrackAsync(10, Arg.Any<CancellationToken>()).Returns(Track(10, 369));
        string? seen = null;
        var existedDuringFingerprint = false;
        _fingerprinter.RawFingerprintAsync(Arg.Any<string>(), 0, Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                seen = call.Arg<string>();
                existedDuringFingerprint = File.Exists(seen);

                return new RawFingerprintResult(true, Items, null);
            });

        (await Source().GetClipAsync(Request(deezerId: 10), CancellationToken.None)).Should().NotBeNull();

        existedDuringFingerprint.Should().BeTrue();
        Path.GetFileName(seen!).Should().MatchRegex("^wondarr-preview-[0-9a-f]{32}\\.mp3$");
        File.Exists(seen).Should().BeFalse();

        _fingerprinter.RawFingerprintAsync(Arg.Any<string>(), 0, Arg.Any<CancellationToken>())
            .Returns(new RawFingerprintResult(false, null, "fpcalc exited 3"));

        (await Source().GetClipAsync(Request(deezerId: 10), CancellationToken.None)).Should().BeNull();
        TempFiles().Should().BeEmpty();
    }

    [Fact]
    public async Task Deletes_the_temporary_file_when_the_download_fails_or_the_caller_cancels()
    {
        _deezer.GetTrackAsync(10, Arg.Any<CancellationToken>()).Returns(Track(10, 369));

        _handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new ThrowingStream()),
        };
        (await Source().GetClipAsync(Request(deezerId: 10), CancellationToken.None)).Should().BeNull();
        TempFiles().Should().BeEmpty();

        using var cancelled = new CancellationTokenSource();
        _fingerprinter.RawFingerprintAsync(Arg.Any<string>(), 0, Arg.Any<CancellationToken>())
            .Returns<Task<RawFingerprintResult>>(_ =>
            {
                cancelled.Cancel();

                throw new OperationCanceledException(cancelled.Token);
            });
        _handler.Respond = _ => Ok([1, 2, 3]);

        var act = () => Source().GetClipAsync(Request(deezerId: 10), cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        TempFiles().Should().BeEmpty();
    }

    [Fact]
    public async Task Any_failure_is_no_clip_and_the_signed_url_is_never_logged()
    {
        _deezer.GetTrackAsync(10, Arg.Any<CancellationToken>()).Returns(Track(10, 369));
        _handler.Respond = _ => throw new HttpRequestException($"The request to {SignedUrl} failed");

        var clip = await Source().GetClipAsync(Request(deezerId: 10), CancellationToken.None);

        clip.Should().BeNull();
        _logger.Entries.Should().NotBeEmpty();
        _logger.Entries.Should().OnlyContain(entry => entry.Level == LogLevel.Debug);
        _logger.Entries.Select(entry => entry.Message).Should().NotContain(message =>
            message.Contains("SECRETTOKEN", StringComparison.Ordinal)
            || message.Contains("hdnea", StringComparison.Ordinal)
            || message.Contains("hmac", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_deezer_api_failure_is_no_clip()
    {
        _deezer.GetTrackAsync(10, Arg.Any<CancellationToken>())
            .Returns<Task<DeezerTrack?>>(_ => throw new MetadataProviderException("deezer", HttpStatusCode.TooManyRequests, "quota"));

        var clip = await Source().GetClipAsync(Request(deezerId: 10), CancellationToken.None);

        clip.Should().BeNull();
    }

    [Fact]
    public async Task A_failure_ends_the_lookup_but_a_clean_miss_falls_through()
    {
        _deezer.GetTrackAsync(10, Arg.Any<CancellationToken>()).Returns((DeezerTrack?)null);
        _deezer.GetTrackByIsrcAsync("A1", Arg.Any<CancellationToken>())
            .Returns<Task<DeezerTrack?>>(_ => throw new MetadataProviderException("deezer", HttpStatusCode.ServiceUnavailable, "down"));

        var clip = await Source().GetClipAsync(Request(deezerId: 10, isrcs: ["A1", "B2"]), CancellationToken.None);

        clip.Should().BeNull();
        await _deezer.Received(1).GetTrackByIsrcAsync("A1", Arg.Any<CancellationToken>());
        await _deezer.DidNotReceive().GetTrackByIsrcAsync("B2", Arg.Any<CancellationToken>());
        await _deezer.DidNotReceive().SearchTracksAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_search_hit_without_an_artist_does_not_throw()
    {
        _deezer.SearchTracksAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Search(
                new DeezerTrack { Id = 40, Title = "Get Lucky", Duration = 369, Artist = null! },
                Hit(41, "Get Lucky", "Daft Punk", 369)));

        var clip = await Source().GetClipAsync(Request(), CancellationToken.None);

        clip.Should().NotBeNull();
        await _deezer.Received(1).GetFreshPreviewUrlAsync(41, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task No_preview_url_is_no_clip()
    {
        _deezer.GetTrackAsync(10, Arg.Any<CancellationToken>()).Returns(Track(10, 369));
        _deezer.GetFreshPreviewUrlAsync(10, Arg.Any<CancellationToken>()).Returns((string?)null);

        (await Source().GetClipAsync(Request(deezerId: 10), CancellationToken.None)).Should().BeNull();
    }

    private DeezerPreviewSource Source() =>
        new(
            _deezer,
            new StubFactory(_handler),
            _fingerprinter,
            new TestOptionsMonitor<DeezerPreviewOptions>(_options),
            _logger);

    private static DeezerPreviewRequest Request(long? deezerId = null, string[]? isrcs = null) =>
        new(deezerId, isrcs ?? [], "Get Lucky", ["Daft Punk"], VersionFlags.None, 369_000, 3_000);

    private static DeezerTrack Track(long id, int seconds) => new() { Id = id, Duration = seconds, Title = "Get Lucky" };

    private static DeezerTrack Hit(long id, string title, string artist, int seconds) =>
        new() { Id = id, Title = title, Duration = seconds, Artist = new DeezerArtist { Name = artist } };

    private static DeezerSearchResult Search(params DeezerTrack[] tracks) => new() { Data = tracks };

    private static HttpResponseMessage Ok(byte[] body) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    private static string[] TempFiles() =>
        Directory.GetFiles(Path.GetTempPath(), "wondarr-preview-*.mp3");

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            name.Should().Be(DeezerPreviewSource.HttpClientName);

            return new HttpClient(handler, disposeHandler: false);
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => Ok([1, 2, 3, 4]);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);

            return Task.FromResult(Respond(request));
        }
    }

    private sealed class ThrowingStream : MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("reset");

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException("reset");
    }
}
