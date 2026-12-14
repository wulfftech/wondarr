using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wondarr.Core.Identity;
using Wondarr.Core.Media;

namespace Wondarr.Core.Metadata.Deezer;

/// <summary>What the preview source is asked to find a clip for.</summary>
/// <param name="DeezerId">The song's Deezer track id, or <c>null</c>.</param>
/// <param name="Isrcs">The song's ISRCs; at most the first three are tried.</param>
/// <param name="Title">The song's title.</param>
/// <param name="MainArtists">The song's main artists.</param>
/// <param name="Flags">The song's version flags.</param>
/// <param name="FileDurationMs">The file's measured length, which a Deezer track has to be near.</param>
/// <param name="DurationToleranceMs">How far a Deezer track's length may be from the file's.</param>
public sealed record DeezerPreviewRequest(
    long? DeezerId,
    IReadOnlyList<string> Isrcs,
    string Title,
    IReadOnlyList<string> MainArtists,
    VersionFlags Flags,
    int FileDurationMs,
    int DurationToleranceMs);

/// <summary>A song's Deezer preview as raw Chromaprint items.</summary>
/// <param name="Items">The clip's items.</param>
/// <param name="Identified">Whether the track was found by Deezer id or ISRC, not only by name.</param>
public sealed record DeezerPreviewClip(IReadOnlyList<uint> Items, bool Identified);

/// <summary>Finds and fingerprints the 30 s Deezer preview of a song.</summary>
public interface IDeezerPreviewSource
{
    /// <summary>Gets the clip for a song.</summary>
    /// <param name="request">The song and the file it is held against.</param>
    /// <param name="cancellationToken">Cancels the lookup; the only failure that is thrown.</param>
    /// <returns>The clip, or <c>null</c> when there is none for any reason.</returns>
    Task<DeezerPreviewClip?> GetClipAsync(DeezerPreviewRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Tries the song's Deezer id, then each ISRC (at most three), then a search by artist and title. The
/// preview URL is signed and short-lived, so it is fetched fresh, used once and never stored or logged
/// beyond its host; the clip is downloaded to a temporary file that is deleted at once.
/// </summary>
public sealed partial class DeezerPreviewSource : IDeezerPreviewSource
{
    /// <summary>The name of the <see cref="HttpClient"/> the clip is downloaded with.</summary>
    public const string HttpClientName = "deezer-preview";

    /// <summary>The most a preview download may take.</summary>
    public static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(15);

    /// <summary>The most bytes read for one preview.</summary>
    public const int MaxClipBytes = 2 * 1024 * 1024;

    /// <summary>The most ISRCs tried for one song.</summary>
    private const int MaxIsrcs = 3;

    private const string AllowedHost = "dzcdn.net";

    private readonly IDeezerClient _deezer;
    private readonly IHttpClientFactory _httpFactory;
    private readonly IFingerprinter _fingerprinter;
    private readonly IOptionsMonitor<DeezerPreviewOptions> _options;
    private readonly ILogger<DeezerPreviewSource> _logger;

    /// <summary>Initialises a new instance of the <see cref="DeezerPreviewSource"/> class.</summary>
    /// <param name="deezer">The Deezer client.</param>
    /// <param name="httpFactory">Hands out the preview download client.</param>
    /// <param name="fingerprinter">Fingerprints the downloaded clip.</param>
    /// <param name="options">Whether previews are used at all.</param>
    /// <param name="logger">Logs why there is no clip, at Debug.</param>
    public DeezerPreviewSource(
        IDeezerClient deezer,
        IHttpClientFactory httpFactory,
        IFingerprinter fingerprinter,
        IOptionsMonitor<DeezerPreviewOptions> options,
        ILogger<DeezerPreviewSource> logger)
    {
        ArgumentNullException.ThrowIfNull(deezer);
        ArgumentNullException.ThrowIfNull(httpFactory);
        ArgumentNullException.ThrowIfNull(fingerprinter);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _deezer = deezer;
        _httpFactory = httpFactory;
        _fingerprinter = fingerprinter;
        _options = options;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<DeezerPreviewClip?> GetClipAsync(
        DeezerPreviewRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!_options.CurrentValue.Enabled || request.FileDurationMs <= 0)
        {
            return null;
        }

        // One guard round the whole chain: a failure (Deezer down, quota, a timeout) ends the lookup rather
        // than repeating the client's retries for every candidate on the import path. A clean "unknown",
        // "no preview" or "wrong length" still falls through to the next candidate.
        return await TryAsync(() => FindAsync(request, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private async Task<DeezerPreviewClip?> FindAsync(DeezerPreviewRequest request, CancellationToken cancellationToken)
    {
        var tried = new HashSet<long>();

        if (request.DeezerId is { } id)
        {
            var clip = await ByIdAsync(id, request, tried, cancellationToken).ConfigureAwait(false);

            if (clip is not null)
            {
                return clip;
            }
        }

        foreach (var isrc in request.Isrcs.Where(value => !string.IsNullOrWhiteSpace(value)).Take(MaxIsrcs))
        {
            var clip = await ByIsrcAsync(isrc, request, tried, cancellationToken).ConfigureAwait(false);

            if (clip is not null)
            {
                return clip;
            }
        }

        return await ByNameAsync(request, tried, cancellationToken).ConfigureAwait(false);
    }

    private async Task<DeezerPreviewClip?> ByIdAsync(
        long id,
        DeezerPreviewRequest request,
        HashSet<long> tried,
        CancellationToken cancellationToken)
    {
        if (id < 1 || !tried.Add(id))
        {
            return null;
        }

        var track = await _deezer.GetTrackAsync(id, cancellationToken).ConfigureAwait(false);

        return track is not null && WithinTolerance(track, request)
            ? await ClipAsync(track.Id, identified: true, cancellationToken).ConfigureAwait(false)
            : null;
    }

    private async Task<DeezerPreviewClip?> ByIsrcAsync(
        string isrc,
        DeezerPreviewRequest request,
        HashSet<long> tried,
        CancellationToken cancellationToken)
    {
        var track = await _deezer.GetTrackByIsrcAsync(isrc, cancellationToken).ConfigureAwait(false);

        return track is not null && tried.Add(track.Id) && WithinTolerance(track, request)
            ? await ClipAsync(track.Id, identified: true, cancellationToken).ConfigureAwait(false)
            : null;
    }

    private async Task<DeezerPreviewClip?> ByNameAsync(
        DeezerPreviewRequest request,
        HashSet<long> tried,
        CancellationToken cancellationToken)
    {
        var artists = request.MainArtists
            .Select(TextMatching.NormalizeArtist)
            .Where(artist => artist.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

        if (artists.Count == 0 || string.IsNullOrWhiteSpace(request.Title))
        {
            return null;
        }

        var wantedTitle = TextMatching.Normalize(VersionFlagParser.Parse(request.Title).BaseTitle);
        var wantedFlags = request.Flags & VersionFlagNames.HardFlags;

        var found = await _deezer
            .SearchTracksAsync($"{request.MainArtists[0].Trim()} {request.Title.Trim()}", 25, cancellationToken)
            .ConfigureAwait(false);

        var hit = found.Data.FirstOrDefault(track =>
        {
            var info = VersionFlagParser.Parse(track.Title);

            return artists.Contains(TextMatching.NormalizeArtist(track.Artist?.Name ?? string.Empty))
                && TextMatching.Normalize(info.BaseTitle) == wantedTitle
                && (info.Flags & VersionFlagNames.HardFlags) == wantedFlags
                && WithinTolerance(track, request);
        });

        return hit is not null && tried.Add(hit.Id)
            ? await ClipAsync(hit.Id, identified: false, cancellationToken).ConfigureAwait(false)
            : null;
    }

    private static bool WithinTolerance(DeezerTrack track, DeezerPreviewRequest request) =>
        track.Duration > 0
        && Math.Abs((track.Duration * 1000L) - request.FileDurationMs) <= request.DurationToleranceMs;

    /// <summary>Fetches a fresh URL, downloads the clip to a temporary file and fingerprints it.</summary>
    private async Task<DeezerPreviewClip?> ClipAsync(long trackId, bool identified, CancellationToken cancellationToken)
    {
        var url = await _deezer.GetFreshPreviewUrlAsync(trackId, cancellationToken).ConfigureAwait(false);

        if (!TryAllowed(url, out var uri))
        {
            LogNoPreview(_logger, trackId);

            return null;
        }

        var temporary = Path.Combine(Path.GetTempPath(), $"wondarr-preview-{Guid.NewGuid():N}.mp3");

        try
        {
            if (!await DownloadAsync(uri, temporary, trackId, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            var raw = await _fingerprinter.RawFingerprintAsync(temporary, 0, cancellationToken).ConfigureAwait(false);

            if (!raw.Success || raw.Items is null)
            {
                LogUnreadableClip(_logger, trackId);

                return null;
            }

            return new DeezerPreviewClip(raw.Items, identified);
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    /// <summary>https, on dzcdn.net or a subdomain, with no credentials in the URL.</summary>
    private static bool TryAllowed(string? url, out Uri uri)
    {
        uri = null!;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed)
            || parsed.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(parsed.UserInfo))
        {
            return false;
        }

        var host = parsed.IdnHost;

        if (!string.Equals(host, AllowedHost, StringComparison.OrdinalIgnoreCase)
            && !host.EndsWith("." + AllowedHost, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        uri = parsed;

        return true;
    }

    private async Task<bool> DownloadAsync(Uri uri, string path, long trackId, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(DownloadTimeout);

        using var http = _httpFactory.CreateClient(HttpClientName);
        using var response = await http
            .GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, limit.Token)
            .ConfigureAwait(false);

        // Redirects are off: a 3xx is a refusal, not a place to go next.
        if (response.StatusCode != System.Net.HttpStatusCode.OK
            || response.Content.Headers.ContentLength > MaxClipBytes)
        {
            LogNotDownloaded(_logger, trackId, (int)response.StatusCode);

            return false;
        }

        await using var source = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
        await using var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);

        var buffer = new byte[16 * 1024];
        var total = 0;
        int read;

        while ((read = await source.ReadAsync(buffer, limit.Token).ConfigureAwait(false)) > 0)
        {
            total += read;

            if (total > MaxClipBytes)
            {
                LogNotDownloaded(_logger, trackId, (int)response.StatusCode);

                return false;
            }

            await target.WriteAsync(buffer.AsMemory(0, read), limit.Token).ConfigureAwait(false);
        }

        return total > 0;
    }

    /// <summary>Runs one candidate; every failure but the caller's cancellation is "no clip".</summary>
    private async Task<DeezerPreviewClip?> TryAsync(
        Func<Task<DeezerPreviewClip?>> attempt,
        CancellationToken cancellationToken)
    {
        try
        {
            return await attempt().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The type only: a message can carry the signed URL.
            var errorType = exception.GetType().Name;
            LogFailed(_logger, errorType);

            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // A leftover temporary file is not worth failing a verdict over.
        }
        catch (UnauthorizedAccessException)
        {
            // Same.
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Deezer track {TrackId} has no usable preview URL.")]
    private static partial void LogNoPreview(ILogger logger, long trackId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The preview of Deezer track {TrackId} was not downloaded (HTTP {Status}, or over the size limit).")]
    private static partial void LogNotDownloaded(ILogger logger, long trackId, int status);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The preview of Deezer track {TrackId} could not be fingerprinted.")]
    private static partial void LogUnreadableClip(ILogger logger, long trackId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "No Deezer preview: the lookup failed ({ErrorType}).")]
    private static partial void LogFailed(ILogger logger, string errorType);
}
