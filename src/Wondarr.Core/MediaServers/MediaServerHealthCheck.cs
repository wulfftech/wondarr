using Wondarr.Core.HealthCheck;
using HealthReport = Wondarr.Core.HealthCheck.HealthCheck;

namespace Wondarr.Core.MediaServers;

/// <summary>
/// Reports a scan request one media server would not take. A request that fails is not an error —
/// the file is on disk and the server finds it on its next scan — but nothing else would tell the
/// user why the album is still missing from their server. One instance per server, so each shows as
/// its own warning.
/// </summary>
public sealed class MediaServerHealthCheck : IHealthCheck
{
    private readonly MediaServerKind _server;
    private readonly IMediaServerUpdater _updater;
    private readonly IMediaServerConnectionService _connection;

    /// <summary>Initialises a new instance of the <see cref="MediaServerHealthCheck"/> class.</summary>
    /// <param name="server">The server this instance reports on.</param>
    /// <param name="updater">Holds the last failure the scan loop saw.</param>
    /// <param name="connection">Says whether the server is connected at all.</param>
    public MediaServerHealthCheck(
        MediaServerKind server,
        IMediaServerUpdater updater,
        IMediaServerConnectionService connection)
    {
        ArgumentNullException.ThrowIfNull(updater);
        ArgumentNullException.ThrowIfNull(connection);

        _server = server;
        _updater = updater;
        _connection = connection;
    }

    /// <inheritdoc />
    public string Name => $"{_server}HealthCheck";

    /// <summary>The server's name as its own project writes it.</summary>
    private string Display => _server == MediaServerKind.Autopulse ? "autopulse" : _server.ToString();

    /// <inheritdoc />
    public async Task<HealthReport> CheckAsync(CancellationToken cancellationToken)
    {
        // Nothing is reported until a scan has actually failed: not connected, or never imported to,
        // is the normal state of a new install.
        if (_updater.GetLastError(_server) is not { } error)
        {
            return new HealthReport(Name, HealthCheckResult.Ok, $"{Display} scan requests are up to date", WikiUrl: null);
        }

        var connected = _server switch
        {
            MediaServerKind.Jellyfin => await _connection.GetJellyfinContextAsync(cancellationToken).ConfigureAwait(false) is not null,
            MediaServerKind.Autopulse => await _connection.GetAutopulseContextAsync(cancellationToken).ConfigureAwait(false) is not null,
            _ => await _connection.GetNavidromeContextAsync(cancellationToken).ConfigureAwait(false) is not null,
        };

        if (!connected)
        {
            return new HealthReport(Name, HealthCheckResult.Ok, $"No {Display} server is connected", WikiUrl: null);
        }

        // The message comes from a MediaServerException, which never carries a secret.
        return new HealthReport(
            Name,
            HealthCheckResult.Warning,
            $"{Display} scan request failed: {error}",
            WikiUrl: null);
    }
}
