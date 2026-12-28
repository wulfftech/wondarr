using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Wondarr.Core.Domain;
using Wondarr.Core.Importing;
using Wondarr.Core.Sources;
using Xunit;

namespace Wondarr.Core.Tests.Importing;

/// <summary>An import from a torrent says so on the torrent's row, because its queue item may be cleared.</summary>
public sealed class AddedTorrentImportsTests
{
    private const string Hash = "0123456789abcdef0123456789abcdef01234567";
    private const string OtherHash = "89abcdef0123456789abcdef0123456789abcdef";

    [Theory]
    [InlineData(SourceTypes.Torznab, 0, true)]
    [InlineData(SourceTypes.Torznab, 1, true)] // another client row, which may point at the same qBittorrent
    [InlineData(SourceTypes.Newznab, 0, false)]
    public async Task An_import_marks_the_torrent_it_came_from_and_no_other(string sourceType, int clientOffset, bool marked)
    {
        await using var host = await ImportTestHost.CreateAsync();
        var seed = await host.SeedAsync(options => options.SourceType = sourceType);
        var client = await SeedTorrentsAsync(host);
        await host.Context.QueueItems
            .Where(item => item.Id == seed.QueueItemId)
            .ExecuteUpdateAsync(update => update.SetProperty(
                item => item.Handle,
                $$"""{"clientId":{{client + clientOffset}},"infoHash":"{{Hash.ToUpperInvariant()}}","addedByWondarr":true}"""));
        host.Context.ChangeTracker.Clear();

        (await host.Import.ImportAsync(seed.QueueItemId, CancellationToken.None)).Should().Be(ImportOutcome.Imported);

        (await ImportedAsync(host)).Should().Equal((Hash, marked), (OtherHash, false));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not json")]
    [InlineData("{\"clientId\":1}")]
    public async Task A_handle_that_names_no_torrent_does_not_stop_the_import(string? handle)
    {
        await using var host = await ImportTestHost.CreateAsync();
        var seed = await host.SeedAsync(options => options.SourceType = SourceTypes.Torznab);
        await SeedTorrentsAsync(host);
        await host.Context.QueueItems
            .Where(item => item.Id == seed.QueueItemId)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.Handle, handle));
        host.Context.ChangeTracker.Clear();

        (await host.Import.ImportAsync(seed.QueueItemId, CancellationToken.None)).Should().Be(ImportOutcome.Imported);

        (await ImportedAsync(host)).Should().Equal((Hash, false), (OtherHash, false));
    }

    private static async Task<long> SeedTorrentsAsync(ImportTestHost host)
    {
        var client = new DownloadClient { Name = "qBittorrent", Type = "qbittorrent" };
        host.Context.DownloadClients.Add(client);
        await host.Context.SaveChangesAsync();
        host.Context.AddedTorrents.AddRange(
            new AddedTorrent { DownloadClientId = client.Id, InfoHash = Hash, Imported = false },
            new AddedTorrent { DownloadClientId = client.Id, InfoHash = OtherHash, Imported = false });
        await host.Context.SaveChangesAsync();

        return client.Id;
    }

    private static async Task<List<(string Hash, bool? Imported)>> ImportedAsync(ImportTestHost host) =>
        [.. (await host.Context.AddedTorrents.AsNoTracking().OrderBy(row => row.InfoHash).ToListAsync()).Select(row => (row.InfoHash, row.Imported))];
}
