using Wondarr.Core.Persistence;

namespace Wondarr.Core.Domain;

/// <summary>
/// A torrent Wondarr itself added to a download client, kept until the client no longer has it
/// (<c>import.remove_finished_torrents</c>). A torrent without a row here is somebody else's and is never
/// removed. Stored in the <c>added_torrent</c> table, one row per client and info-hash.
/// </summary>
public sealed class AddedTorrent : EntityBase
{
    /// <summary>Gets or sets the download client the torrent was added to; the row goes with the client.</summary>
    public long DownloadClientId { get; set; }

    /// <summary>Gets or sets the info-hash, lower-case hex.</summary>
    public string InfoHash { get; set; } = string.Empty;

    /// <summary>Gets or sets the UTC instant Wondarr added the torrent.</summary>
    public DateTime AddedAt { get; set; }

    /// <summary>Gets or sets the UTC instant of the last grab that added or reused the torrent.</summary>
    public DateTime LastGrabbedAt { get; set; }

    /// <summary>
    /// Gets or sets the client's own added time, or <see langword="null"/> until the client has reported it.
    /// A different time later means the torrent was removed and added again by somebody else.
    /// </summary>
    public DateTime? ClientAddedAt { get; set; }

    /// <summary>
    /// Gets or sets whether a song was imported from the torrent. The queue rows cannot answer that for
    /// ever: the user clears finished ones. <see langword="null"/> means not known, for a torrent added
    /// before Wondarr kept these rows.
    /// </summary>
    public bool? Imported { get; set; }
}
