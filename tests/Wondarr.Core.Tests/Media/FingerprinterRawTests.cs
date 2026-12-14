using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Wondarr.Core.Media;
using Xunit;

namespace Wondarr.Core.Tests.Media;

/// <summary>The raw fingerprint (<c>fpcalc -raw -json</c>) that the Deezer preview check compares.</summary>
public sealed class FingerprinterRawTests
{
    [Fact]
    public async Task Reads_signed_and_unsigned_items()
    {
        var runner = new FakeProcessRunner().Enqueue("{\"duration\": 30.0, \"fingerprint\": [-1, 4294967295, 0, -2147483648, 2147483648, 7]}");

        var result = await Create(runner).RawFingerprintAsync("/m/a.mp3", 0, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Items.Should().Equal(uint.MaxValue, uint.MaxValue, 0u, 2147483648u, 2147483648u, 7u);
    }

    [Fact]
    public async Task Reads_a_comma_separated_string()
    {
        var runner = new FakeProcessRunner().Enqueue("{\"fingerprint\": \"-1,5, 6\"}");

        var result = await Create(runner).RawFingerprintAsync("/m/a.mp3", 30, CancellationToken.None);

        result.Items.Should().Equal(uint.MaxValue, 5u, 6u);
    }

    [Theory]
    [InlineData(0, "1200")]
    [InlineData(30, "30")]
    [InlineData(5000, "1200")]
    public async Task Asks_for_the_requested_length_and_caps_a_whole_track(int seconds, string expected)
    {
        var runner = new FakeProcessRunner().Enqueue("{\"fingerprint\": [1]}");

        await Create(runner).RawFingerprintAsync("/m/a.mp3", seconds, CancellationToken.None);

        runner.Calls[0].FileName.Should().Be("fpcalc");
        runner.Calls[0].Arguments.Should().Equal("-raw", "-json", "-length", expected, "/m/a.mp3");
    }

    [Fact]
    public async Task A_value_outside_thirty_two_bits_is_no_fingerprint()
    {
        var runner = new FakeProcessRunner()
            .Enqueue("{\"fingerprint\": [4294967296]}")
            .Enqueue(1, "ffmpeg failed\n");

        var result = await Create(runner).RawFingerprintAsync("/m/a.mp3", 0, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("fpcalc returned no fingerprint");
    }

    [Fact]
    public async Task A_timeout_is_reported_without_a_second_try()
    {
        var runner = new FakeProcessRunner().Enqueue(new ProcessResult(-1, string.Empty, string.Empty, TimedOut: true));

        var result = await Create(runner).RawFingerprintAsync("/m/a.mp3", 0, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.TimedOut.Should().BeTrue();
        runner.Calls.Should().HaveCount(1);
    }

    [Fact]
    public async Task Retries_through_ffmpeg_for_a_file_fpcalc_gives_up_on_and_deletes_the_cut()
    {
        string? cut = null;
        var runner = new FakeProcessRunner
        {
            OnCall = call =>
            {
                if (call.FileName == "ffmpeg")
                {
                    cut = call.Arguments[^1];
                    File.WriteAllBytes(cut, [1]);
                }
            },
        }
            .Enqueue(new ProcessResult(3, string.Empty, "ERROR: error decoding the audio source\n", TimedOut: false))
            .Enqueue(string.Empty)
            .Enqueue("{\"fingerprint\": [9, 8]}");

        var result = await Create(runner).RawFingerprintAsync("/m/a.mp3", 0, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Items.Should().Equal(9u, 8u);
        runner.Calls.Select(call => call.FileName).Should().Equal("fpcalc", "ffmpeg", "fpcalc");
        runner.Calls[1].Arguments.Should().ContainInConsecutiveOrder("-ac", "1", "-ar", "11025");
        runner.Calls[2].Arguments.Should().Equal("-raw", "-json", "-length", "1200", cut!);
        File.Exists(cut).Should().BeFalse();
    }

    [Fact]
    public async Task Reports_fpcalcs_own_error_when_ffmpeg_cannot_help()
    {
        var runner = new FakeProcessRunner()
            .Enqueue(new ProcessResult(3, string.Empty, "ERROR: error decoding the audio source\n", TimedOut: false))
            .EnqueueMissing("ffmpeg");

        var result = await Create(runner).RawFingerprintAsync("/m/a.mp3", 0, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("ERROR: error decoding the audio source");
    }

    private static Fingerprinter Create(FakeProcessRunner runner) =>
        new(runner, new TestOptionsMonitor<MediaToolsOptions>(new MediaToolsOptions()), NullLogger<Fingerprinter>.Instance);
}
