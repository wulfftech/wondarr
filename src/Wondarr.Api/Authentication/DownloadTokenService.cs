using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Wondarr.Api.Authentication;

/// <summary>
/// Mints and checks the short-lived tokens that let a plain link download a backup or a log file
/// without the API key in its URL. A token is good for one path and 60 seconds: an HMAC-SHA256 over
/// the path and the expiry, keyed with a random value made at start-up, so a restart voids every
/// outstanding token.
/// </summary>
public sealed partial class DownloadTokenService
{
    /// <summary>How long a token stays valid.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);

    /// <summary>The query parameter a download link carries the token in.</summary>
    public const string QueryName = "token";

    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly TimeProvider _time;

    /// <summary>Initialises a new instance of the <see cref="DownloadTokenService"/> class.</summary>
    public DownloadTokenService(TimeProvider time) => _time = time;

    /// <summary>
    /// Whether a token may be minted for <paramref name="path"/>: only the backup download and the
    /// log file download, without the URL base.
    /// </summary>
    public static bool IsDownloadPath(string? path) => path is not null && DownloadPathPattern().IsMatch(path);

    /// <summary>Whether <paramref name="path"/> downloads a backup, which holds the API key.</summary>
    public static bool IsBackupPath(string? path) =>
        IsDownloadPath(path) && path!.StartsWith("/api/v1/system/backup/", StringComparison.Ordinal);

    /// <summary>Mints a token for exactly <paramref name="path"/>.</summary>
    public string Mint(string path) => ExpiringToken.Create(_key, path, _time.GetUtcNow().Add(Lifetime));

    /// <summary>Whether <paramref name="token"/> was minted for exactly <paramref name="path"/> and has not expired.</summary>
    public bool IsValid(string? token, string path) =>
        IsDownloadPath(path) && ExpiringToken.Validate(_key, path, token, _time.GetUtcNow()) is not null;

    [GeneratedRegex(@"^(/api/v1/system/backup/[^/]+/download|/api/v1/log/file/[^/]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex DownloadPathPattern();
}
