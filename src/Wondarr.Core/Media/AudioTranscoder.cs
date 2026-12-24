using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wondarr.Core.Profiles;

namespace Wondarr.Core.Media;

/// <summary>One finished transcode: where the new file is and what it is.</summary>
/// <param name="Path">The file that was written.</param>
/// <param name="Extension">The container of the file at <paramref name="Path"/>, without the dot.</param>
public sealed record TranscodeResult(string Path, string Extension);

/// <summary>
/// Turns one audio file into another, per a library's <see cref="OutputPolicy"/>. The import
/// pipeline owns the decision; this only runs the encoder and report what it did.
/// </summary>
public interface ITranscoder
{
    /// <summary>
    /// Transcodes <paramref name="sourcePath"/> into <paramref name="destinationPath"/> as the
    /// policy says, or hands the source straight back when the policy keeps it.
    /// </summary>
    /// <param name="sourcePath">The file to read; never overwritten.</param>
    /// <param name="policy">What the target is: codec, mode, bitrate, sample rate.</param>
    /// <param name="destinationPath">Where the target is written; the folder must exist.</param>
    /// <param name="sourceIsLossless">Whether the source itself is lossless; only such a source may become FLAC or ALAC.</param>
    /// <param name="cancellationToken">Cancels the encoder run.</param>
    /// <returns>The file that now holds the audio, and its container.</returns>
    /// <exception cref="TranscodePolicyException">The policy asks for a target that is never written.</exception>
    /// <exception cref="TranscodeException">The encoder failed or timed out.</exception>
    Task<TranscodeResult> TranscodeAsync(
        string sourcePath,
        OutputPolicy policy,
        string destinationPath,
        bool sourceIsLossless,
        CancellationToken cancellationToken);
}

/// <summary>
/// A transcode the policy forbids: a lossless target from a lossy source (ADR-0006), which the
/// caller must refuse before anything is written.
/// </summary>
public sealed class TranscodePolicyException : Exception
{
    /// <summary>Initialises a new instance of the <see cref="TranscodePolicyException"/> class.</summary>
    /// <param name="message">Why the target is refused, as the user reads it.</param>
    public TranscodePolicyException(string message)
        : base(message)
    {
    }
}

/// <summary>The encoder run itself failed: it exited non-zero, or it was killed on timeout.</summary>
public sealed class TranscodeException : Exception
{
    /// <summary>Initialises a new instance of the <see cref="TranscodeException"/> class.</summary>
    /// <param name="message">Why the run failed, as the user reads it.</param>
    /// <param name="innerException">The underlying failure, when there is one.</param>
    public TranscodeException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The transcode step of the import pipeline: one <c>ffmpeg</c> run per file, no <c>-y</c> — a
/// target that already exists is a bug to look at, not a file to overwrite — and the media tools'
/// shared timeout. The arguments are built one item per switch, so a file name is never re-parsed
/// by a shell.
/// </summary>
public sealed partial class Transcoder : ITranscoder
{
    private readonly IProcessRunner _runner;
    private readonly IOptionsMonitor<MediaToolsOptions> _tools;
    private readonly ILogger<Transcoder> _logger;

    /// <summary>Initialises a new instance of the <see cref="Transcoder"/> class.</summary>
    /// <param name="runner">Runs the encoder.</param>
    /// <param name="tools">Where the <c>ffmpeg</c> binary is and how long it may run.</param>
    /// <param name="logger">Logs one line per transcode at Information.</param>
    public Transcoder(IProcessRunner runner, IOptionsMonitor<MediaToolsOptions> tools, ILogger<Transcoder> logger)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(logger);

        _runner = runner;
        _tools = tools;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<TranscodeResult> TranscodeAsync(
        string sourcePath,
        OutputPolicy policy,
        string destinationPath,
        bool sourceIsLossless,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        // Keeping the file is not a transcode: it is handed back untouched, and the caller imports
        // it as it is — under whatever extension it already has.
        if (policy.Codec == OutputCodec.Keep)
        {
            return new TranscodeResult(
                sourcePath,
                Path.GetExtension(sourcePath).TrimStart('.').ToLowerInvariant());
        }

        // Defence in depth: the import refuses a lossless target from a lossy source before it gets
        // here, so this catches a caller that built its own policy or destination. Never lossless
        // from lossy (ADR-0006), and never a .webm (ADR-0006).
        var extension = Path.GetExtension(destinationPath).TrimStart('.').ToLowerInvariant();

        if (extension == "webm")
        {
            throw new TranscodePolicyException("Never transcode to a .webm target (ADR-0006).");
        }

        if (!sourceIsLossless
            && (OutputPolicy.LosslessContainers.Contains(extension) || policy.Codec == OutputCodec.Alac))
        {
            throw new TranscodePolicyException(
                $"Never transcode to a lossless target (.{extension}): the source is lossy already (ADR-0006).");
        }

        var options = _tools.CurrentValue;
        var timeout = Timeout(options);
        var run = await _runner
            .RunAsync(options.FfmpegPath, BuildArguments(sourcePath, policy, destinationPath), timeout, cancellationToken)
            .ConfigureAwait(false);

        if (run.TimedOut)
        {
            throw new TranscodeException($"ffmpeg was killed after {timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s: {sourcePath}");
        }

        if (run.ExitCode != 0)
        {
            throw new TranscodeException($"ffmpeg exited {run.ExitCode.ToString(CultureInfo.InvariantCulture)}: {Trim(run.StandardError)}");
        }

        LogTranscoded(_logger, sourcePath, destinationPath, policy.Container);

        return new TranscodeResult(destinationPath, policy.Container);
    }

    /// <summary>
    /// The encoder command: <c>-i</c> the source, <c>-vn</c> (a cover image is embedded by the tag
    /// writer, not the encoder), <c>-map 0:a:0</c> (an embedded cover-art stream in a FLAC or MP3
    /// source never becomes a video stream in the target), the codec switches the policy chose,
    /// then <c>-n</c> and the target.
    /// </summary>
    private static List<string> BuildArguments(string sourcePath, OutputPolicy policy, string destinationPath)
    {
        // -nostdin: never read an inherited terminal. -n (added with the output below): never overwrite,
        // and never stop to ask whether to.
        // -hide_banner -v error: stderr holds only what went wrong, never the version banner.
        var arguments = new List<string> { "-nostdin", "-hide_banner", "-v", "error", "-i", sourcePath, "-vn", "-map", "0:a:0" };

        switch (policy.Codec, policy.Mode)
        {
            case (OutputCodec.Aac, OutputMode.Cbr):
                arguments.Add("-c:a");
                arguments.Add("aac");
                arguments.Add("-b:a");
                arguments.Add(policy.BitrateKbps.ToString(CultureInfo.InvariantCulture) + "k");
                break;

            // The 0–9 quality scale is LAME's (MP3-only); a policy built by hand that asks for an
            // AAC or Opus VBR is refused rather than silently run as CBR.
            case (OutputCodec.Aac, OutputMode.Vbr):
            case (OutputCodec.Opus, OutputMode.Vbr):
                throw new TranscodePolicyException(
                    "outputPolicy: VBR is the LAME quality scale and exists for MP3 only; use mode \"cbr\".");

            case (OutputCodec.Mp3, OutputMode.Cbr):
                arguments.Add("-c:a");
                arguments.Add("libmp3lame");
                arguments.Add("-b:a");
                arguments.Add(policy.BitrateKbps.ToString(CultureInfo.InvariantCulture) + "k");
                break;

            case (OutputCodec.Mp3, OutputMode.Vbr):
                arguments.Add("-c:a");
                arguments.Add("libmp3lame");
                arguments.Add("-q:a");
                arguments.Add(policy.VbrQuality.ToString(CultureInfo.InvariantCulture));
                break;

            // libopus writes VBR by default; -b:a is its target bitrate either way.
            case (OutputCodec.Opus, OutputMode.Cbr):
                arguments.Add("-c:a");
                arguments.Add("libopus");
                arguments.Add("-b:a");
                arguments.Add(policy.BitrateKbps.ToString(CultureInfo.InvariantCulture) + "k");
                break;

            // FLAC and ALAC have no bitrate to choose; the mode is the rule's, unused here.
            case (OutputCodec.Flac, _):
                arguments.Add("-c:a");
                arguments.Add("flac");
                break;

            case (OutputCodec.Alac, _):
                arguments.Add("-c:a");
                arguments.Add("alac");
                break;
        }

        if (policy.SampleRateHz is { } rate)
        {
            arguments.Add("-ar");
            arguments.Add(rate.ToString(CultureInfo.InvariantCulture));
        }

        arguments.Add("-n");
        arguments.Add(destinationPath);

        return arguments;
    }

    private static TimeSpan Timeout(MediaToolsOptions options) => TimeSpan.FromSeconds(options.TimeoutSeconds);

    /// <summary>
    /// The last line of the encoder's stderr, which is where ffmpeg says what stopped it; its closing
    /// "Conversion failed!" says nothing and is used only when there is no other line.
    /// </summary>
    private static string Trim(string standardError)
    {
        var lines = standardError.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return lines.LastOrDefault(line => !string.Equals(line, "Conversion failed!", StringComparison.Ordinal))
            ?? lines.LastOrDefault()
            ?? "the encoder wrote nothing";
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Transcoded {Source} to {Target} ({Container})")]
    private static partial void LogTranscoded(ILogger logger, string source, string target, string container);
}
