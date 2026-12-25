// Ported from yt-dlp (https://github.com/yt-dlp/yt-dlp), the download invocation its README documents
// (format selection, sleep flags, --print after_move:filepath), Unlicense.
// Ported from spotDL (https://github.com/spotDL/spotify-downloader), the pacing and retry strategy, MIT.

using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wondarr.Core.Media;
using Wondarr.Core.Searching;

namespace Wondarr.Sources.YouTube;

/// <summary>A completed download: the video id, the file yt-dlp moved into place, and its extension.</summary>
/// <param name="VideoId">The YouTube Music video id that was fetched.</param>
/// <param name="FilePath">The path yt-dlp printed with <c>--print after_move:filepath</c>.</param>
/// <param name="Extension">The file's extension, without the dot — always <c>opus</c>.</param>
public sealed record YtDlpDownload(string VideoId, string FilePath, string Extension);

/// <summary>A completed music video download: the merged MKV, its converted thumbnail, and the length yt-dlp reported.</summary>
/// <param name="VideoId">The YouTube video id that was fetched.</param>
/// <param name="FilePath">The path yt-dlp printed with <c>--print after_move:filepath</c>; always a <c>.mkv</c>.</param>
/// <param name="ThumbnailPath">Where yt-dlp writes the thumbnail it converted to <c>.jpg</c>; the file may not exist.</param>
/// <param name="DurationMs">The length yt-dlp reported for the video, in milliseconds, or <see langword="null"/> when it printed none.</param>
public sealed record YtDlpVideoDownload(string VideoId, string FilePath, string ThumbnailPath, int? DurationMs);

/// <summary>The result of the formats probe: yt-dlp's <c>-F</c> output and whether a JS runtime answered.</summary>
/// <param name="VideoId">The probed video id.</param>
/// <param name="StandardOutput">Everything <c>yt-dlp -F</c> wrote to stdout.</param>
/// <param name="HasJsRuntime">Whether the EJS runtime (Deno) was available for extraction.</param>
public sealed record YtDlpFormats(string VideoId, string StandardOutput, bool HasJsRuntime);

/// <summary>One video's details, as <c>yt-dlp -J</c> read them.</summary>
/// <param name="VideoId">The video id.</param>
/// <param name="Title">The video's title, or <see langword="null"/>.</param>
/// <param name="Channel">The channel that uploaded it, or <see langword="null"/>.</param>
/// <param name="UploadDate">The day it was uploaded, or <see langword="null"/>.</param>
/// <param name="DurationMs">Its length in milliseconds, or <see langword="null"/>.</param>
public sealed record YtDlpVideo(string VideoId, string? Title, string? Channel, DateOnly? UploadDate, int? DurationMs);

/// <summary>A classified yt-dlp failure; the kind decides retry-later vs blocklist.</summary>
public sealed class YtDlpException : Exception, ISourceGrabFailure
{
    /// <summary>Initialises a new instance of the <see cref="YtDlpException"/> class.</summary>
    /// <param name="videoId">The video id that was being fetched.</param>
    /// <param name="kind">The classified failure.</param>
    /// <param name="message">The detail; never contains a secret.</param>
    /// <param name="innerException">The underlying exception, or <see langword="null"/>.</param>
    public YtDlpException(string videoId, YtDlpErrorKind kind, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        VideoId = videoId;
        Kind = kind;
    }

    /// <summary>Gets the video id that failed.</summary>
    public string VideoId { get; }

    /// <summary>Gets the classified failure.</summary>
    public YtDlpErrorKind Kind { get; }

    /// <summary>Gets what the queue should do with the failure.</summary>
    public YtDlpErrorAction Action => YtDlpErrorTaxonomy.ActionFor(Kind);

    /// <inheritdoc />
    bool ISourceGrabFailure.BlocklistCandidate => Action == YtDlpErrorAction.Blocklist;
}

/// <summary>
/// Shells out to the bundled yt-dlp through <see cref="IProcessRunner"/>: downloads a video's best
/// audio as a lossless Opus remux, one download at a time (YouTube's tolerance), and classifies every
/// failure into the retry-later vs blocklist taxonomy.
/// </summary>
public sealed partial class YtDlpRunner : IYtDlpRunner, IDisposable
{
    private const string JsRuntimeWarning = "YouTube extraction without a JS runtime has been deprecated";

    /// <summary>The longest a details read may run: a person is waiting for it, not a queue.</summary>
    private const int VideoReadTimeoutSeconds = 60;

    /// <summary>What a details read says when a download kept yt-dlp for longer than <see cref="VideoReadGateWait"/>.</summary>
    private const string BusyMessage = "yt-dlp is busy with a download. Try again in a minute.";

    /// <summary>How long a details read waits for a download to finish before it gives up.</summary>
    private static readonly TimeSpan VideoReadGateWait = TimeSpan.FromSeconds(20);

    private readonly IProcessRunner _runner;
    private readonly IYtDlpBinary _binary;
    private readonly IOptionsMonitor<YouTubeOptions> _options;
    private readonly ILogger<YtDlpRunner> _logger;
    private readonly SemaphoreSlim _gate;

    /// <summary>Initialises a new instance of the <see cref="YtDlpRunner"/> class.</summary>
    /// <param name="runner">Runs yt-dlp without a shell.</param>
    /// <param name="binary">Says which yt-dlp binary to run: Wondarr's updated copy, the bundled one or the user's own.</param>
    /// <param name="options">The <c>youtube</c> section of <c>config.yml</c>.</param>
    /// <param name="logger">Logs the video id and the classified kind; never the command line.</param>
    public YtDlpRunner(
        IProcessRunner runner,
        IYtDlpBinary binary,
        IOptionsMonitor<YouTubeOptions> options,
        ILogger<YtDlpRunner> logger)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _binary = binary ?? throw new ArgumentNullException(nameof(binary));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        // The validator holds this at 1; the clamp is defence in depth so a misconfigured value can
        // never widen the gate past YouTube's tolerance.
        var concurrency = Math.Clamp(options.CurrentValue.Ytdlp.Concurrency, 1, 1);
        _gate = new SemaphoreSlim(concurrency, concurrency);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _gate.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>Downloads a video's best audio as an Opus remux into <paramref name="destinationDir"/>.</summary>
    /// <param name="videoId">The YouTube Music video id.</param>
    /// <param name="destinationDir">The per-grab folder the queue item names.</param>
    /// <param name="cancellationToken">Cancels the wait and the run.</param>
    /// <returns>The completed file's path and extension.</returns>
    /// <exception cref="YtDlpException">The run failed; the kind carries the classification.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public async Task<YtDlpDownload> DownloadAsync(
        string videoId,
        string destinationDir,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoId);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDir);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var options = _options.CurrentValue;
            var arguments = BuildDownloadArguments(videoId, destinationDir, options);

            ProcessResult result;

            try
            {
                result = await RunYtDlpAsync(arguments,
                    TimeSpan.FromSeconds(options.Ytdlp.TimeoutSeconds),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (MediaToolMissingException exception)
            {
                throw new YtDlpException(videoId, YtDlpErrorKind.ToolMissing, exception.Message, exception);
            }

            return HandleDownloadResult(videoId, result, options.Ytdlp.TimeoutSeconds);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<YtDlpVideoDownload> DownloadVideoAsync(
        string videoId,
        string destinationDir,
        int? maxHeight,
        CancellationToken cancellationToken,
        Func<Task>? started = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoId);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDir);

        if (maxHeight is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxHeight), "The height cap must be above 0, or null for no cap.");
        }

        // The same gate as the audio download: YouTube sees one client at a time.
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (started is not null)
            {
                await started().ConfigureAwait(false);
            }

            var options = _options.CurrentValue;
            var arguments = BuildVideoDownloadArguments(videoId, destinationDir, maxHeight, options);

            ProcessResult result;

            try
            {
                result = await RunYtDlpAsync(arguments,
                    TimeSpan.FromSeconds(options.Ytdlp.TimeoutSeconds),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (MediaToolMissingException exception)
            {
                throw new YtDlpException(videoId, YtDlpErrorKind.ToolMissing, exception.Message, exception);
            }

            return HandleVideoDownloadResult(videoId, result, options.Ytdlp.TimeoutSeconds);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<int?> ReadBestHeightAsync(string videoId, int? maxHeight, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoId);

        if (maxHeight is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxHeight), "The height cap must be above 0, or null for no cap.");
        }

        // The same gate as every other yt-dlp run: YouTube sees one client at a time.
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var options = _options.CurrentValue;
            var timeoutSeconds = Math.Min(options.Ytdlp.TimeoutSeconds, VideoReadTimeoutSeconds);
            ProcessResult result;

            try
            {
                result = await RunYtDlpAsync(BuildBestHeightArguments(videoId, maxHeight, options),
                    TimeSpan.FromSeconds(timeoutSeconds),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (MediaToolMissingException exception)
            {
                throw new YtDlpException(videoId, YtDlpErrorKind.ToolMissing, exception.Message, exception);
            }

            if (result.TimedOut)
            {
                throw new YtDlpException(
                    videoId,
                    YtDlpErrorKind.TimedOut,
                    $"yt-dlp was killed after {timeoutSeconds}s while reading the best picture height.");
            }

            if (result.ExitCode != 0)
            {
                throw Classify(videoId, result);
            }

            return ParseHeight(result.StandardOutput);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Probes a video's formats (<c>yt-dlp -F</c>): the health probe, and the check that warns when the
    /// EJS runtime is missing.
    /// </summary>
    /// <param name="videoId">The YouTube Music video id.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The probe's stdout and whether a JS runtime was available.</returns>
    /// <exception cref="YtDlpException">The probe failed; the kind carries the classification.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public async Task<YtDlpFormats> ProbeFormatsAsync(string videoId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoId);

        var options = _options.CurrentValue;

        // The probe shares the download gate: a -F probe racing a download adds requests against
        // the same YouTube tolerance the pacing flags exist for.
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            return await ProbeFormatsUngatedAsync(videoId, options, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<YtDlpVideo> ReadVideoAsync(string videoId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoId);

        var options = _options.CurrentValue;

        // The read shares the download gate, as the probe does; but a person is waiting, so it does not
        // queue behind a long download.
        if (!await _gate.WaitAsync(VideoReadGateWait, cancellationToken).ConfigureAwait(false))
        {
            throw new YtDlpException(videoId, YtDlpErrorKind.TimedOut, BusyMessage);
        }

        try
        {
            var timeoutSeconds = Math.Min(options.Ytdlp.TimeoutSeconds, VideoReadTimeoutSeconds);
            ProcessResult result;

            try
            {
                result = await RunYtDlpAsync(BuildVideoReadArguments(videoId, options),
                    TimeSpan.FromSeconds(timeoutSeconds),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (MediaToolMissingException exception)
            {
                throw new YtDlpException(videoId, YtDlpErrorKind.ToolMissing, exception.Message, exception);
            }

            if (result.TimedOut)
            {
                throw new YtDlpException(
                    videoId,
                    YtDlpErrorKind.TimedOut,
                    $"yt-dlp was killed after {timeoutSeconds}s while reading the video's details.");
            }

            if (result.ExitCode != 0)
            {
                throw Classify(videoId, result);
            }

            return ParseVideo(videoId, result.StandardOutput);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Reads the fields the form needs from <c>yt-dlp -J</c>'s one JSON object. A field that is missing or
    /// of another type is <see langword="null"/>: the form works without any of them.
    /// </summary>
    private static YtDlpVideo ParseVideo(string videoId, string standardOutput)
    {
        try
        {
            using var document = JsonDocument.Parse(standardOutput);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("The output is not one JSON object.");
            }

            var uploadDate = Text(root, "upload_date") is { } day
                && DateOnly.TryParseExact(day, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                    ? parsed
                    : (DateOnly?)null;

            int? durationMs = root.TryGetProperty("duration", out var duration)
                && duration.ValueKind == JsonValueKind.Number
                && duration.TryGetDouble(out var seconds)
                && seconds is > 0 and < int.MaxValue / 1000
                    ? (int)Math.Round(seconds * 1000)
                    : null;

            // The id asked for, not the one printed: only the asked-for id was checked as a YouTube id.
            return new YtDlpVideo(
                videoId,
                Text(root, "title"),
                Text(root, "channel") ?? Text(root, "uploader"),
                uploadDate,
                durationMs);
        }
        catch (JsonException exception)
        {
            throw new YtDlpException(
                videoId,
                YtDlpErrorKind.Unknown,
                "yt-dlp printed something other than the video's details.",
                exception);
        }
    }

    /// <summary>
    /// Runs the binary <see cref="IYtDlpBinary"/> names. A managed copy that cannot be started for a moment (yt-dlp's
    /// updater swaps the file with a rename and a chmod) is retried once with the bundled binary, so a download that
    /// starts inside that window does not fail.
    /// </summary>
    private async Task<ProcessResult> RunYtDlpAsync(
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var resolution = await _binary.ResolveAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            return await _runner.RunAsync(resolution.Path, arguments, timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (MediaToolMissingException) when (resolution.Source == YtDlpBinarySource.Managed)
        {
            LogManagedUnavailable(_logger);
            _binary.Invalidate();

            return await _runner
                .RunAsync(_options.CurrentValue.Ytdlp.BinaryPath, arguments, timeout, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The managed yt-dlp could not be started; retrying with the bundled one")]
    private static partial void LogManagedUnavailable(ILogger logger);

    private async Task<YtDlpFormats> ProbeFormatsUngatedAsync(
        string videoId,
        YouTubeOptions options,
        CancellationToken cancellationToken)
    {
        ProcessResult result;

        try
        {
            result = await RunYtDlpAsync(["-F", "--no-progress", "--", WatchUrl(videoId)],
                TimeSpan.FromSeconds(options.Ytdlp.TimeoutSeconds),
                cancellationToken).ConfigureAwait(false);
        }
        catch (MediaToolMissingException exception)
        {
            throw new YtDlpException(videoId, YtDlpErrorKind.ToolMissing, exception.Message, exception);
        }

        if (result.TimedOut)
        {
            throw new YtDlpException(
                videoId,
                YtDlpErrorKind.TimedOut,
                $"yt-dlp was killed after {options.Ytdlp.TimeoutSeconds}s while probing formats.");
        }

        if (result.ExitCode == 101)
        {
            // Exit 101 is yt-dlp's own "stopped on a break rule", not the caller's cancellation: a
            // caller that cancelled is told by its token, and treating this as one would end a whole batch.
            throw new YtDlpException(
                videoId,
                YtDlpErrorKind.Unknown,
                $"yt-dlp stopped the formats probe of '{videoId}' (exit code 101).");
        }

        if (result.ExitCode != 0)
        {
            throw Classify(videoId, result);
        }

        var hasJsRuntime = !result.StandardError.Contains(JsRuntimeWarning, StringComparison.OrdinalIgnoreCase)
            && HasFormatRows(result.StandardOutput);

        if (!hasJsRuntime)
        {
            LogJsRuntimeMissing(_logger, videoId);
        }

        return new YtDlpFormats(videoId, result.StandardOutput, hasJsRuntime);
    }

    private static string WatchUrl(string videoId) => $"https://music.youtube.com/watch?v={videoId}";

    private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static List<string> BuildDownloadArguments(
        string videoId,
        string destinationDir,
        YouTubeOptions options)
    {
        var ytdlp = options.Ytdlp;
        var arguments = new List<string>
        {
            "-f",
            "bestaudio[acodec=opus]/bestaudio/best",
            "-x",
            "--audio-format",
            "opus",
            "--no-playlist",
            "--no-progress",
            "--retries",
            ytdlp.Retries.ToString(CultureInfo.InvariantCulture),
            "--sleep-requests",
            Number(ytdlp.SleepRequestsSeconds),
            "--sleep-interval",
            ytdlp.SleepIntervalSeconds.ToString(CultureInfo.InvariantCulture),
            "--max-sleep-interval",
            ytdlp.MaxSleepIntervalSeconds.ToString(CultureInfo.InvariantCulture),
            "--print",
            "after_move:filepath",
            "-o",
            OutputTemplate(destinationDir),
        };

        AddAccessArguments(arguments, options);

        arguments.Add("--");
        arguments.Add(WatchUrl(videoId));

        return arguments;
    }

    // The folder is part of the template, where a lone % starts a field: %% is a literal one.
    private static string OutputTemplate(string destinationDir) =>
        $"{destinationDir.Replace("%", "%%", StringComparison.Ordinal)}/%(id)s.%(ext)s";

    /// <summary>
    /// A music video download: the best video and audio up to the height cap, merged and remuxed into MKV (never
    /// WebM, which not every player takes), with the thumbnail converted to JPEG beside it. The file's path and then
    /// the video's length are printed once the file is in place. Retries, sleeps, cookies and the PO token are the
    /// audio download's.
    /// </summary>
    internal static List<string> BuildVideoDownloadArguments(
        string videoId,
        string destinationDir,
        int? maxHeight,
        YouTubeOptions options)
    {
        var ytdlp = options.Ytdlp;
        var format = VideoFormat(maxHeight);

        var arguments = new List<string>
        {
            "-f",
            format,
            "--merge-output-format",
            "mkv",
            "--remux-video",
            "mkv",
            "--write-thumbnail",
            "--convert-thumbnails",
            "jpg",
            "--no-playlist",
            "--no-progress",
            "--retries",
            ytdlp.Retries.ToString(CultureInfo.InvariantCulture),
            "--sleep-requests",
            Number(ytdlp.SleepRequestsSeconds),
            "--sleep-interval",
            ytdlp.SleepIntervalSeconds.ToString(CultureInfo.InvariantCulture),
            "--max-sleep-interval",
            ytdlp.MaxSleepIntervalSeconds.ToString(CultureInfo.InvariantCulture),
            "--print",
            "after_move:filepath",
            "--print",
            "after_move:%(duration)s",
            "-o",
            OutputTemplate(destinationDir),
        };

        AddAccessArguments(arguments, options);

        arguments.Add("--");
        arguments.Add(YouTubeVideoLinks.WatchUrl(videoId));

        return arguments;
    }

    /// <summary>The format rule of a music video download: the best video and audio up to the height cap.</summary>
    private static string VideoFormat(int? maxHeight) =>
        maxHeight is { } height
            ? string.Create(CultureInfo.InvariantCulture, $"bv*[height<={height}]+ba/b[height<={height}]")
            : "bv*+ba/b";

    /// <summary>The best-height check: the download's format rule, nothing downloaded, the picture's height printed.</summary>
    internal static List<string> BuildBestHeightArguments(string videoId, int? maxHeight, YouTubeOptions options)
    {
        var arguments = new List<string>
        {
            "-f",
            VideoFormat(maxHeight),
            "--skip-download",
            "--no-playlist",
            "--no-progress",
            "--print",
            "%(height)s",
        };

        AddAccessArguments(arguments, options);

        arguments.Add("--");
        arguments.Add(YouTubeVideoLinks.WatchUrl(videoId));

        return arguments;
    }

    /// <summary>The height yt-dlp printed (the last line that is a whole number above 0), or <see langword="null"/> ("NA", nothing).</summary>
    internal static int? ParseHeight(string standardOutput)
    {
        int? height = null;

        foreach (var line in standardOutput.Split('\n').Select(text => text.Trim()))
        {
            if (int.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            {
                height = parsed;
            }
        }

        return height;
    }

    /// <summary>
    /// A details read: one JSON object on stdout and nothing written. A video whose formats need a JS
    /// runtime still has its details, so a missing format is not an error here.
    /// </summary>
    private static List<string> BuildVideoReadArguments(string videoId, YouTubeOptions options)
    {
        var arguments = new List<string>
        {
            "-J",
            "--skip-download",
            "--no-playlist",
            "--no-progress",
            "--ignore-no-formats-error",
        };

        AddAccessArguments(arguments, options);

        arguments.Add("--");
        arguments.Add(YouTubeVideoLinks.WatchUrl(videoId));

        return arguments;
    }

    /// <summary>The cookies and PO-token provider every request to YouTube goes out with, when configured.</summary>
    private static void AddAccessArguments(List<string> arguments, YouTubeOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.CookiesPath))
        {
            arguments.Add("--cookies");
            arguments.Add(options.CookiesPath);
        }

        if (!string.IsNullOrWhiteSpace(options.PoTokenBaseUrl))
        {
            arguments.Add("--extractor-args");
            arguments.Add($"youtubepot-bgutilhttp:base_url={options.PoTokenBaseUrl}");
        }
    }

    private YtDlpDownload HandleDownloadResult(string videoId, ProcessResult result, int timeoutSeconds)
    {
        if (result.TimedOut)
        {
            throw new YtDlpException(
                videoId,
                YtDlpErrorKind.TimedOut,
                $"yt-dlp was killed after {timeoutSeconds}s.");
        }

        if (result.ExitCode == 101)
        {
            // See ProbeFormatsAsync: exit 101 is a failed run, never the caller's cancellation.
            throw new YtDlpException(
                videoId,
                YtDlpErrorKind.Unknown,
                $"yt-dlp stopped the download of '{videoId}' (exit code 101).");
        }

        if (result.ExitCode == 0)
        {
            var filePath = LastNonEmptyLine(result.StandardOutput);

            if (filePath is null)
            {
                throw new YtDlpException(
                    videoId,
                    YtDlpErrorKind.Unknown,
                    "yt-dlp exited 0 but printed no file path.");
            }

            var extension = Path.GetExtension(filePath).TrimStart('.').ToLowerInvariant();

            if (extension != "opus")
            {
                // A .webm result means the -x --audio-format opus remux did not run (ADR-0006).
                throw new YtDlpException(
                    videoId,
                    YtDlpErrorKind.Unknown,
                    $"yt-dlp produced a .{extension} file, not the expected .opus remux.");
            }

            LogDownloaded(_logger, videoId);

            return new YtDlpDownload(videoId, filePath, extension);
        }

        throw Classify(videoId, result);
    }

    private YtDlpVideoDownload HandleVideoDownloadResult(string videoId, ProcessResult result, int timeoutSeconds)
    {
        if (result.TimedOut)
        {
            throw new YtDlpException(videoId, YtDlpErrorKind.TimedOut, $"yt-dlp was killed after {timeoutSeconds}s.");
        }

        if (result.ExitCode == 101)
        {
            // See ProbeFormatsAsync: exit 101 is a failed run, never the caller's cancellation.
            throw new YtDlpException(
                videoId,
                YtDlpErrorKind.Unknown,
                $"yt-dlp stopped the download of '{videoId}' (exit code 101).");
        }

        if (result.ExitCode != 0)
        {
            throw Classify(videoId, result);
        }

        string? filePath = null;
        int? durationMs = null;

        // Two lines: the file's path, then the length in seconds. A path never reads as a number.
        foreach (var line in result.StandardOutput.Split('\n').Select(text => text.Trim()).Where(text => text.Length > 0))
        {
            if (double.TryParse(line, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
            {
                durationMs = seconds is > 0 and < int.MaxValue / 1000 ? (int)Math.Round(seconds * 1000) : null;
            }
            else
            {
                // The first line is the path; a later one that is not a number ("NA" for an unknown length) is not.
                filePath ??= line;
            }
        }

        if (filePath is null)
        {
            throw new YtDlpException(videoId, YtDlpErrorKind.Unknown, "yt-dlp exited 0 but printed no file path.");
        }

        var extension = Path.GetExtension(filePath).TrimStart('.').ToLowerInvariant();

        if (extension != "mkv")
        {
            // A .webm (or .mp4) result means the merge and remux into MKV did not run: nothing but MKV is kept.
            throw new YtDlpException(
                videoId,
                YtDlpErrorKind.Unknown,
                $"yt-dlp produced a .{extension} file, not the expected .mkv.");
        }

        LogVideoDownloaded(_logger, videoId);

        return new YtDlpVideoDownload(videoId, filePath, Path.ChangeExtension(filePath, ".jpg"), durationMs);
    }

    private static YtDlpException Classify(string videoId, ProcessResult result)
    {
        // Exit 2 is a usage error: a flag we pass is wrong, so the stderr is the message.
        var kind = result.ExitCode == 2
            ? YtDlpErrorKind.Unknown
            : YtDlpErrorTaxonomy.Classify(result.StandardError);

        var detail = FirstNonEmptyLine(result.StandardError)
            ?? $"yt-dlp exited {result.ExitCode} with no stderr.";

        return new YtDlpException(videoId, kind, detail);
    }

    private static string? LastNonEmptyLine(string standardOutput)
    {
        string? last = null;

        foreach (var line in standardOutput.Split('\n'))
        {
            if (line.Trim().Length > 0)
            {
                last = line.Trim();
            }
        }

        return last;
    }

    /// <summary>A string property, or <see langword="null"/> when it is missing, empty or not a string.</summary>
    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && value.GetString() is { Length: > 0 } text
            ? text.Trim()
            : null;

    private static string? FirstNonEmptyLine(string standardError)
    {
        foreach (var line in standardError.Split('\n'))
        {
            var trimmed = line.Trim();

            if (trimmed.Length > 0)
            {
                return trimmed;
            }
        }

        return null;
    }

    /// <summary>Whether the <c>-F</c> output lists any format row (a row starts with the itag).</summary>
    private static bool HasFormatRows(string standardOutput)
    {
        foreach (var line in standardOutput.Split('\n'))
        {
            var trimmed = line.Trim();

            if (trimmed.Length == 0)
            {
                continue;
            }

            var firstToken = trimmed.Split(' ')[0];

            if (firstToken.Length > 0 && firstToken.All(char.IsDigit))
            {
                return true;
            }
        }

        return false;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Downloaded '{VideoId}' as MKV.")]
    private static partial void LogVideoDownloaded(ILogger logger, string videoId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Downloaded '{VideoId}' as Opus.")]
    private static partial void LogDownloaded(ILogger logger, string videoId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The formats probe of '{VideoId}' ran without a JS runtime: YouTube extraction will fail. Install Deno.")]
    private static partial void LogJsRuntimeMissing(ILogger logger, string videoId);
}
