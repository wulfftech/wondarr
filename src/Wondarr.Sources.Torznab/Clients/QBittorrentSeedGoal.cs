// Ported from Sonarr (https://github.com/Sonarr/Sonarr), src/NzbDrone.Core/Download/Clients/QBittorrent/QBittorrent.cs at f8e9c8e6c363f4d8a225332f772afcff858f1109, GPL-3.0.
// Kept from the original: HasReachedSeedLimit and its two time checks (a limit of 0 or more is the
// torrent's own, -2 means the global preference, anything else no limit; a ratio within 0.001 of the
// limit counts). Changed: the global value is the effective one qBittorrent reports on the torrent when
// it does, which includes a category's limits; qBittorrent 5.3's "all limits" mode; no properties
// request, since the supported versions report the seeding time in torrents/info; and the inactive time
// is measured up to when the torrent stopped, not up to now, because the time since the last activity
// keeps growing after somebody stops a torrent by hand.

namespace Wondarr.Sources.Torznab.Clients;

/// <summary>qBittorrent's global share limits, as <c>app/preferences</c> reports them.</summary>
/// <param name="MaxRatioEnabled">Whether a global ratio limit is set.</param>
/// <param name="MaxRatio">The ratio.</param>
/// <param name="MaxSeedingTimeEnabled">Whether a global seeding time limit is set.</param>
/// <param name="MaxSeedingTime">The seeding time, in minutes.</param>
/// <param name="MaxInactiveSeedingTimeEnabled">Whether a global inactive seeding time limit is set.</param>
/// <param name="MaxInactiveSeedingTime">The inactive seeding time, in minutes.</param>
/// <param name="ShareLimitsMode"><c>MatchAny</c> or <c>MatchAll</c>; null before qBittorrent 5.3.</param>
public sealed record QBittorrentPreferences(
    bool MaxRatioEnabled = false,
    double? MaxRatio = null,
    bool MaxSeedingTimeEnabled = false,
    double? MaxSeedingTime = null,
    bool MaxInactiveSeedingTimeEnabled = false,
    double? MaxInactiveSeedingTime = null,
    string? ShareLimitsMode = null);

/// <summary>
/// Whether a torrent reached the point its share limits let it stop at. Anything the client does not
/// report counts as not reached.
/// </summary>
public static class QBittorrentSeedGoal
{
    /// <summary>The value of a limit that means "use the global one".</summary>
    private const double UseGlobal = -2;

    private const double RatioTolerance = 0.001;

    /// <summary>
    /// How far the inactive time may fall short, in seconds: a torrent starts a little after it was added,
    /// so the time it ran, counted from there, ends that much too early.
    /// </summary>
    private const double StartDelay = 60;

    /// <summary>Whether the global limits have to be read to answer <see cref="IsReached"/>.</summary>
    /// <param name="torrent">The torrent.</param>
    public static bool NeedsPreferences(QBittorrentTorrent torrent)
    {
        ArgumentNullException.ThrowIfNull(torrent);

        return (torrent.RatioLimit == UseGlobal && torrent.MaxRatio is null)
            || (torrent.SeedingTimeLimit == UseGlobal && torrent.MaxSeedingTime is null)
            || (torrent.InactiveSeedingTimeLimit == UseGlobal && torrent.MaxInactiveSeedingTime is null);
    }

    /// <summary>Whether the torrent reached its seeding goal; never true when no limit is set.</summary>
    /// <param name="torrent">The torrent.</param>
    /// <param name="global">The global limits; needed when <see cref="NeedsPreferences"/> says so.</param>
    /// <param name="all">Whether every limit that is set has to be reached, not just one.</param>
    public static bool IsReached(QBittorrentTorrent torrent, QBittorrentPreferences? global, bool all)
    {
        ArgumentNullException.ThrowIfNull(torrent);

        var goals = new[]
        {
            Limit(torrent.RatioLimit, torrent.MaxRatio, global?.MaxRatioEnabled, global?.MaxRatio) is { } ratio
                ? torrent.Ratio is { } reached && ratio - reached <= RatioTolerance
                : (bool?)null,
            Limit(torrent.SeedingTimeLimit, torrent.MaxSeedingTime, global?.MaxSeedingTimeEnabled, global?.MaxSeedingTime) is { } seeding
                ? torrent.SeedingTime is { } seeded && seeded >= seeding * 60
                : null,
            Limit(torrent.InactiveSeedingTimeLimit, torrent.MaxInactiveSeedingTime, global?.MaxInactiveSeedingTimeEnabled, global?.MaxInactiveSeedingTime) is { } inactive
                ? InactiveFor(torrent) is { } idle && idle >= (inactive * 60) - StartDelay
                : null,
        };

        return all
            ? goals.Any(goal => goal is not null) && goals.All(goal => goal is not false)
            : goals.Any(goal => goal is true);
    }

    /// <summary>The limit in force: the torrent's own, else the effective or the global one; null for none.</summary>
    private static double? Limit(double? own, double? effective, bool? globalEnabled, double? globalLimit)
    {
        if (own is >= 0)
        {
            return own;
        }

        if (own != UseGlobal)
        {
            return null;
        }

        var limit = effective ?? (globalEnabled == true ? globalLimit : null);

        return limit is >= 0 ? limit : null;
    }

    /// <summary>
    /// How long the torrent had been inactive when it stopped, in seconds. qBittorrent does not say when
    /// that was; it can have been no earlier than the added time plus the time the torrent ran.
    /// </summary>
    private static double? InactiveFor(QBittorrentTorrent torrent) =>
        torrent is { AddedOn: > 0 and var added, TimeActive: >= 0 and var ran, LastActivity: > 0 and var last }
            ? added + ran - last
            : null;
}
