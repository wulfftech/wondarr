using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Wondarr.Core.Domain;
using Wondarr.Core.Persistence;
using Wondarr.Core.Sources;

namespace Wondarr.Core.Importing;

/// <summary>
/// Writes down on the <see cref="AddedTorrent"/> row that a song was imported from the torrent. The import
/// does it in the same transaction as the item's own state, because the user may clear the finished item.
/// Every client's row of the torrent is marked, because two client rows can point at one qBittorrent.
/// </summary>
internal static class AddedTorrentImports
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Marks the torrent an imported item came from; does nothing for any other source.</summary>
    /// <param name="database">The import's database, inside its transaction.</param>
    /// <param name="item">The item that was imported.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    public static async Task RecordAsync(WondarrDbContext database, QueueItem item, CancellationToken cancellationToken)
    {
        if (item.SourceType != SourceTypes.Torznab || Read(item.Handle) is not { InfoHash: { Length: > 0 } infoHash })
        {
            return;
        }

        var hash = infoHash.ToLowerInvariant();

        await database.AddedTorrents
            .Where(row => row.InfoHash == hash)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Imported, true), cancellationToken)
            .ConfigureAwait(false);
    }

    private static TorrentHandle? Read(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<TorrentHandle>(handle, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The field of the torrent source's grab handle that names the torrent.</summary>
    private sealed record TorrentHandle(string? InfoHash);
}
