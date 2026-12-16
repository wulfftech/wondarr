using Wondarr.Core.Plex;
using Microsoft.Extensions.Logging;

namespace Wondarr.Core.MediaServers;

/// <summary>
/// Asks every connected media server to look at a folder Wondarr changed: after an import, an
/// upgrade, a conversion, a move, a re-file or a delete. Nothing behind it can fail the caller.
/// </summary>
public interface ILibraryScanNotifier
{
    /// <summary>Asks for a scan of one folder.</summary>
    /// <param name="libraryId">The library the folder belongs to.</param>
    /// <param name="localFolder">The folder as Wondarr sees it, mapped for each server when its scan runs.</param>
    void RequestFolder(long libraryId, string localFolder);
}

/// <summary>
/// The <see cref="ILibraryScanNotifier"/> the application hands out: it passes a request to Plex and to
/// the Jellyfin, Navidrome and autopulse updater, and one of them throwing never stops the other.
/// </summary>
public sealed partial class LibraryScanNotifier : ILibraryScanNotifier
{
    private readonly IPlexLibraryUpdater _plex;
    private readonly IMediaServerUpdater _mediaServers;
    private readonly ILogger<LibraryScanNotifier> _logger;

    /// <summary>Initialises a new instance of the <see cref="LibraryScanNotifier"/> class.</summary>
    /// <param name="plex">The Plex updater.</param>
    /// <param name="mediaServers">The Jellyfin, Navidrome and autopulse updater.</param>
    /// <param name="logger">The log sink.</param>
    public LibraryScanNotifier(
        IPlexLibraryUpdater plex,
        IMediaServerUpdater mediaServers,
        ILogger<LibraryScanNotifier> logger)
    {
        ArgumentNullException.ThrowIfNull(plex);
        ArgumentNullException.ThrowIfNull(mediaServers);
        ArgumentNullException.ThrowIfNull(logger);

        _plex = plex;
        _mediaServers = mediaServers;
        _logger = logger;
    }

    /// <inheritdoc />
    public void RequestFolder(long libraryId, string localFolder)
    {
        Forward("Plex", _plex, libraryId, localFolder);
        Forward("Jellyfin, Navidrome and autopulse", _mediaServers, libraryId, localFolder);
    }

    private void Forward(string target, ILibraryScanNotifier notifier, long libraryId, string localFolder)
    {
        try
        {
            notifier.RequestFolder(libraryId, localFolder);
        }
        catch (Exception exception)
        {
            // Never the caller's problem: adoption, the compact task and every delete go through here.
            LogFailed(_logger, target, libraryId, exception.Message);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not ask {Target} to scan a folder of library {LibraryId}: {Reason}")]
    private static partial void LogFailed(ILogger logger, string target, long libraryId, string reason);
}
