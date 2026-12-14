using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Wondarr.Core.Media;

/// <summary>Which part of the file the fingerprint is taken from.</summary>
public enum FingerprintWindow
{
    /// <summary>The first <see cref="MediaToolsOptions.FingerprintLengthSeconds"/> seconds — the normal case.</summary>
    Start,

    /// <summary>The middle of the track, for files whose opening is talk-over, silence or a long intro.</summary>
    Middle,
}

/// <summary>One Chromaprint fingerprint, ready for the AcoustID lookup (MATCHING_ENGINE.md §6.5 step 3).</summary>
/// <param name="Success">Whether a fingerprint was produced.</param>
/// <param name="Fingerprint">The compressed base64 fingerprint, or <c>null</c>.</param>
/// <param name="DurationSeconds">The <b>whole track's</b> length in whole seconds, which is what AcoustID wants.</param>
/// <param name="Window">Which part of the file was fingerprinted.</param>
/// <param name="Error">The line that explains a failure, or <c>null</c>.</param>
/// <param name="TimedOut">Whether the failure is a tool that ran out of time, which says nothing about the file.</param>
public sealed record FingerprintResult(
    bool Success,
    string? Fingerprint,
    int DurationSeconds,
    FingerprintWindow Window,
    string? Error,
    bool TimedOut = false);

/// <summary>One raw Chromaprint fingerprint: the 32-bit items themselves, one per 0.1238 s.</summary>
/// <param name="Success">Whether a fingerprint was produced.</param>
/// <param name="Items">The items, or <c>null</c> on a failure.</param>
/// <param name="Error">The line that explains a failure, or <c>null</c>.</param>
/// <param name="TimedOut">Whether the failure is a tool that ran out of time, which says nothing about the file.</param>
public sealed record RawFingerprintResult(
    bool Success,
    IReadOnlyList<uint>? Items,
    string? Error,
    bool TimedOut = false);

/// <summary>Fingerprints a downloaded file.</summary>
public interface IFingerprinter
{
    /// <summary>The longest stretch of a file a raw fingerprint covers, in seconds.</summary>
    public const int MaxRawSeconds = 1200;

    /// <summary>Fingerprints the start of a file as raw items, for comparing it against another clip.</summary>
    /// <param name="path">The file to fingerprint.</param>
    /// <param name="maxSeconds">How much of the start to cover; 0 means the whole file (capped at <see cref="MaxRawSeconds"/>).</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The items, or why there are none.</returns>
    Task<RawFingerprintResult> RawFingerprintAsync(string path, int maxSeconds, CancellationToken cancellationToken);

    /// <summary>Fingerprints one window of a file.</summary>
    /// <param name="path">The file to fingerprint.</param>
    /// <param name="window">The start of the file, or its middle.</param>
    /// <param name="trackDurationMs">The track's known length, which sets the duration AcoustID is told.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The fingerprint, or why there is none.</returns>
    Task<FingerprintResult> FingerprintAsync(
        string path,
        FingerprintWindow window,
        int trackDurationMs,
        CancellationToken cancellationToken);
}

/// <summary>
/// Wraps the bundled <c>fpcalc</c>. The first attempt covers the start of the file; when AcoustID does
/// not recognise it — DJ talk-over, a long intro, a cold open — the middle of the file is tried instead
/// (MATCHING_ENGINE.md §6.5 step 3).
/// </summary>
/// <remarks>
/// fpcalc has no offset option, so the middle window is cut out with ffmpeg into a temporary WAV first.
/// The temporary file is deleted whether or not fpcalc succeeded. The same cut is the second try for the
/// start of a file fpcalc itself could not read: fpcalc stops at the first bad frame, ffmpeg skips past it.
/// </remarks>
public sealed partial class Fingerprinter : IFingerprinter
{
    /// <summary>The rate the middle window is cut at: Chromaprint's own reference rate.</summary>
    private const int WindowSampleRate = 44100;

    /// <summary>The rate a raw fingerprint's cut is made at: Chromaprint's own working rate, which keeps the temporary file small.</summary>
    private const int RawSampleRate = 11025;

    private readonly IProcessRunner _runner;
    private readonly IOptionsMonitor<MediaToolsOptions> _options;
    private readonly ILogger<Fingerprinter> _logger;

    /// <summary>Initialises a new instance of the <see cref="Fingerprinter"/> class.</summary>
    /// <param name="runner">Runs fpcalc and ffmpeg without a shell.</param>
    /// <param name="options">The configured binary paths, timeout and fingerprint length.</param>
    /// <param name="logger">Logs unreadable fpcalc output at Debug.</param>
    public Fingerprinter(
        IProcessRunner runner,
        IOptionsMonitor<MediaToolsOptions> options,
        ILogger<Fingerprinter> logger)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<FingerprintResult> FingerprintAsync(
        string path,
        FingerprintWindow window,
        int trackDurationMs,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var options = _options.CurrentValue;
        var timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
        var length = options.FingerprintLengthSeconds;

        // AcoustID has to be told the length of the whole track, in whole seconds — never the length of
        // the window, and never fpcalc's own duration (0.00 when it read from a pipe).
        var durationSeconds = trackDurationMs / 1000;

        if (window == FingerprintWindow.Start)
        {
            var result = await _runner.RunAsync(
                    options.FpcalcPath,
                    ["-json", "-length", length.ToString(CultureInfo.InvariantCulture), path],
                    timeout,
                    cancellationToken)
                .ConfigureAwait(false);

            var direct = Read(result, window, durationSeconds);

            // A timeout says nothing about the file, and a fingerprint needs no second try.
            if (direct.Success || direct.TimedOut)
            {
                return direct;
            }

            // fpcalc reads the file straight through and gives up at the first bad frame (exit 2 or 3,
            // "Error reading from the audio source"), however much of it plays. ffmpeg skips past bad
            // frames, so the same window cut out by ffmpeg can still be fingerprinted. If that fails
            // too, the answer is fpcalc's own.
            LogRetryThroughFfmpeg(_logger, path, direct.Error);

            try
            {
                var retried = await CutAndFingerprintAsync(
                        path, window, 0, length, durationSeconds, options, timeout, cancellationToken)
                    .ConfigureAwait(false);

                return retried.Success ? retried : direct;
            }
            catch (MediaToolMissingException)
            {
                return direct;
            }
        }

        var start = Math.Max(0, (trackDurationMs / 2 - (length * 500)) / 1000);

        return await CutAndFingerprintAsync(
                path, window, start, length, durationSeconds, options, timeout, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Cuts <paramref name="length"/> seconds from <paramref name="start"/> into a temporary WAV with ffmpeg
    /// and fingerprints that.
    /// </summary>
    private async Task<FingerprintResult> CutAndFingerprintAsync(
        string path,
        FingerprintWindow window,
        int start,
        int length,
        int durationSeconds,
        MediaToolsOptions options,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var temporary = Path.Combine(
            Path.GetTempPath(),
            $"wondarr-fpcalc-{Guid.NewGuid():N}.wav");

        try
        {
            var cut = await CutAsync(path, start, length, temporary, options, timeout, cancellationToken)
                .ConfigureAwait(false);

            if (cut.TimedOut || cut.ExitCode != 0)
            {
                return Failure(
                    window,
                    durationSeconds,
                    MediaProbe.FirstErrorLine(cut.StandardError)
                        ?? (cut.TimedOut ? "ffmpeg timed out" : $"ffmpeg exited {cut.ExitCode}"),
                    cut.TimedOut);
            }

            // No -length: the temporary WAV is already exactly as long as the window should be.
            var result = await _runner.RunAsync(
                    options.FpcalcPath,
                    ["-json", temporary],
                    timeout,
                    cancellationToken)
                .ConfigureAwait(false);

            return Read(result, window, durationSeconds);
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    private Task<ProcessResult> CutAsync(
        string path,
        int start,
        int length,
        string temporary,
        MediaToolsOptions options,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        int channels = 2,
        int sampleRate = WindowSampleRate) =>
        _runner.RunAsync(
            options.FfmpegPath,
            [
                "-nostdin",
                "-v", "error",
                "-ss", start.ToString(CultureInfo.InvariantCulture),
                "-t", length.ToString(CultureInfo.InvariantCulture),
                "-i", path,
                "-ac", channels.ToString(CultureInfo.InvariantCulture),
                "-ar", sampleRate.ToString(CultureInfo.InvariantCulture),
                "-f", "wav",
                temporary,
            ],
            timeout,
            cancellationToken);

    /// <inheritdoc />
    public async Task<RawFingerprintResult> RawFingerprintAsync(
        string path,
        int maxSeconds,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var options = _options.CurrentValue;
        var timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
        var length = maxSeconds <= 0
            ? IFingerprinter.MaxRawSeconds
            : Math.Min(maxSeconds, IFingerprinter.MaxRawSeconds);

        var result = await _runner.RunAsync(
                options.FpcalcPath,
                ["-raw", "-json", "-length", length.ToString(CultureInfo.InvariantCulture), path],
                timeout,
                cancellationToken)
            .ConfigureAwait(false);

        var direct = ReadRaw(result);

        // A timeout says nothing about the file, and a fingerprint needs no second try.
        if (direct.Success || direct.TimedOut)
        {
            return direct;
        }

        // The same second try as the AcoustID fingerprint: ffmpeg skips the bad frames fpcalc stops at.
        LogRetryThroughFfmpeg(_logger, path, direct.Error);

        var temporary = Path.Combine(Path.GetTempPath(), $"wondarr-fpcalc-{Guid.NewGuid():N}.wav");

        try
        {
            var cut = await CutAsync(path, 0, length, temporary, options, timeout, cancellationToken, 1, RawSampleRate)
                .ConfigureAwait(false);

            if (cut.TimedOut || cut.ExitCode != 0)
            {
                return direct;
            }

            var again = await _runner.RunAsync(
                    options.FpcalcPath,
                    ["-raw", "-json", "-length", length.ToString(CultureInfo.InvariantCulture), temporary],
                    timeout,
                    cancellationToken)
                .ConfigureAwait(false);

            var retried = ReadRaw(again);

            return retried.Success ? retried : direct;
        }
        catch (MediaToolMissingException)
        {
            return direct;
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    private RawFingerprintResult ReadRaw(ProcessResult result)
    {
        if (result.TimedOut)
        {
            return new RawFingerprintResult(false, null, "fpcalc timed out", TimedOut: true);
        }

        if (result.ExitCode != 0)
        {
            return new RawFingerprintResult(
                false,
                null,
                MediaProbe.FirstErrorLine(result.StandardError) ?? $"fpcalc exited {result.ExitCode}");
        }

        var items = RawItems(result.StandardOutput);

        return items is null
            ? new RawFingerprintResult(
                false,
                null,
                MediaProbe.FirstErrorLine(result.StandardError) ?? "fpcalc returned no fingerprint")
            : new RawFingerprintResult(true, items, null);
    }

    /// <summary>
    /// Reads the <c>fingerprint</c> member of <c>fpcalc -raw -json</c>: an array of numbers (or one
    /// comma-separated string), each a signed or unsigned 32-bit value.
    /// </summary>
    private List<uint>? RawItems(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);

            if (!document.RootElement.TryGetProperty("fingerprint", out var property))
            {
                return null;
            }

            var items = new List<uint>();

            if (property.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in property.EnumerateArray())
                {
                    if (element.ValueKind != JsonValueKind.Number
                        || !element.TryGetInt64(out var value)
                        || !TryItem(value, out var item))
                    {
                        return null;
                    }

                    items.Add(item);
                }
            }
            else if (property.ValueKind == JsonValueKind.String)
            {
                foreach (var part in (property.GetString() ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!long.TryParse(part, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
                        || !TryItem(value, out var item))
                    {
                        return null;
                    }

                    items.Add(item);
                }
            }
            else
            {
                return null;
            }

            return items.Count == 0 ? null : items;
        }
        catch (JsonException exception)
        {
            LogUnreadableOutput(_logger, exception);

            return null;
        }
    }

    /// <summary>A 32-bit item printed as a signed or an unsigned number.</summary>
    private static bool TryItem(long value, out uint item)
    {
        item = 0;

        if (value is < int.MinValue or > uint.MaxValue)
        {
            return false;
        }

        item = unchecked((uint)value);

        return true;
    }

    private FingerprintResult Read(ProcessResult result, FingerprintWindow window, int durationSeconds)
    {
        if (result.TimedOut)
        {
            return Failure(window, durationSeconds, "fpcalc timed out", timedOut: true);
        }

        if (result.ExitCode != 0)
        {
            return Failure(
                window,
                durationSeconds,
                MediaProbe.FirstErrorLine(result.StandardError) ?? $"fpcalc exited {result.ExitCode}");
        }

        var fingerprint = Fingerprint(result.StandardOutput);

        return fingerprint is null
            ? Failure(
                window,
                durationSeconds,
                MediaProbe.FirstErrorLine(result.StandardError) ?? "fpcalc returned no fingerprint")
            : new FingerprintResult(true, fingerprint, durationSeconds, window, null);
    }

    private string? Fingerprint(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var value = document.RootElement.TryGetProperty("fingerprint", out var property)
                && property.ValueKind == JsonValueKind.String
                    ? property.GetString()
                    : null;

            return string.IsNullOrEmpty(value) ? null : value;
        }
        catch (JsonException exception)
        {
            LogUnreadableOutput(_logger, exception);

            return null;
        }
    }

    private static FingerprintResult Failure(
        FingerprintWindow window,
        int durationSeconds,
        string error,
        bool timedOut = false) =>
        new(false, null, durationSeconds, window, error, timedOut);

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // A leftover temporary file is not worth failing an import over.
        }
        catch (UnauthorizedAccessException)
        {
            // Same.
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "fpcalc could not fingerprint {Path} ({Error}); trying the start of it again through ffmpeg.")]
    private static partial void LogRetryThroughFfmpeg(ILogger logger, string path, string? error);

    [LoggerMessage(Level = LogLevel.Debug, Message = "fpcalc did not print JSON.")]
    private static partial void LogUnreadableOutput(ILogger logger, Exception exception);
}
