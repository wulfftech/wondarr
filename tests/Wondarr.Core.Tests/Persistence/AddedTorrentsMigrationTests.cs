using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Time.Testing;
using Wondarr.Core.Domain;
using Xunit;

namespace Wondarr.Core.Tests.Persistence;

/// <summary>
/// The table of the torrents Wondarr added arrives in a database that already has a queue, and is filled
/// once from the queue items whose handle says Wondarr added the torrent.
/// </summary>
public sealed class AddedTorrentsMigrationTests
{
    private const string PreviousMigration = "20261226132312_AddMusicRequests";
    private const string Migration = "20261228011715_AddAddedTorrents";
    private const string Shared = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Failed = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string Foreign = "cccccccccccccccccccccccccccccccccccccccc";

    [Fact]
    public async Task The_torrents_wondarr_added_are_written_down_once_from_the_queue_and_nothing_else_changes()
    {
        using var database = new SqliteTestDatabase();
        await MigrateAsync(database, PreviousMigration);
        await ExecuteAsync(
            database,
            $$$"""
            INSERT INTO download_client (id, name, type, protocol, settings, enabled, priority, created_at, updated_at)
            VALUES (1, 'qBittorrent', 'qbittorrent', 'Torrent', '{}', 1, 1, '2026-10-01 00:00:00', '2026-10-01 00:00:00');

            INSERT INTO queue_item (id, song_id, candidate_id, search_run_id, source_type, handle, destination, state, progress, bytes_transferred, attempt, state_changed_at, last_progress_at, created_at, updated_at)
            VALUES
              {{{Item(1, "torznab", Handle(1, Shared.ToUpperInvariant(), true), "Imported", "2026-11-01 10:00:00")}}},
              {{{Item(2, "torznab", Handle(1, Shared, true), "Failed", "2026-11-02 10:00:00.5")}}},
              {{{Item(3, "torznab", Handle(1, Shared, false), "Cancelled", "2026-11-03 10:00:00")}}},
              {{{Item(4, "torznab", Handle(1, Failed, true), "Failed", "2026-11-04 10:00:00")}}},
              {{{Item(5, "torznab", Handle(1, Foreign, false), "Imported", "2026-11-05 10:00:00")}}},
              {{{Item(6, "torznab", Handle(9, Failed, true), "Failed", "2026-11-06 10:00:00")}}},
              {{{Item(7, "torznab", "'not json {'", "Failed", "2026-11-07 10:00:00")}}},
              {{{Item(8, "torznab", "NULL", "Queued", "2026-11-08 10:00:00")}}},
              {{{Item(9, "torznab", "'7'", "Failed", "2026-11-09 10:00:00")}}},
              {{{Item(10, "torznab", """'{"clientId":1,"infoHash":"%","addedByWondarr":true}'""", "Failed", "2026-11-10 10:00:00")}}},
              {{{Item(11, "torznab", """'{"clientId":1,"addedByWondarr":true}'""", "Failed", "2026-11-11 10:00:00")}}},
              {{{Item(12, "newznab", """'{"clientId":1,"jobId":"dddd","addedByWondarr":true}'""", "Imported", "2026-11-12 10:00:00")}}},
              {{{Item(13, "soulseek", "'peer/transfer'", "Imported", "2026-11-13 10:00:00")}}};
            """);
        const string queue = "SELECT id || '|' || state || '|' || coalesce(handle, '') FROM queue_item ORDER BY id;";
        var before = await database.ReadStringsAsync(queue);

        await MigrateAsync(database, Migration);

        (await database.ReadStringsAsync(queue)).Should().HaveCount(13).And.Equal(before);

        await using (var context = database.CreateContext(new FakeTimeProvider()))
        {
            var rows = await context.AddedTorrents.OrderBy(row => row.InfoHash).ToListAsync();
            rows.Select(row => (row.DownloadClientId, row.InfoHash)).Should().Equal((1, Shared), (1, Failed));

            rows[0].AddedAt.Should().Be(new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc));
            rows[0].LastGrabbedAt.Should().Be(new DateTime(2026, 11, 3, 10, 0, 0, DateTimeKind.Utc));
            rows[0].ClientAddedAt.Should().BeNull();
            rows[0].Imported.Should().BeTrue();
            rows[1].Imported.Should().BeNull("an imported item may have been cleared from the queue");

            // A client that is deleted takes its rows with it.
            context.DownloadClients.Remove(await context.DownloadClients.SingleAsync());
            await context.SaveChangesAsync();
            (await context.AddedTorrents.CountAsync()).Should().Be(0);
        }

        // Starting again runs no migration, so a row that was dropped since does not come back.
        await MigrateAsync(database, Migration);
        (await database.ReadStringsAsync("SELECT info_hash FROM added_torrent;")).Should().BeEmpty();

        await MigrateAsync(database, PreviousMigration);
        (await database.ReadStringsAsync(queue)).Should().Equal(before);
        (await database.ReadStringsAsync("SELECT name FROM sqlite_master WHERE name = 'added_torrent';")).Should().BeEmpty();
    }

    [Fact]
    public async Task A_torrent_has_one_row_per_client()
    {
        using var database = new SqliteTestDatabase();
        await MigrateAsync(database);
        await using var context = database.CreateContext(new FakeTimeProvider());
        var client = new DownloadClient { Name = "one", Type = "qbittorrent" };
        context.DownloadClients.Add(client);
        await context.SaveChangesAsync();
        context.AddedTorrents.AddRange(
            new AddedTorrent { DownloadClientId = client.Id, InfoHash = Shared },
            new AddedTorrent { DownloadClientId = client.Id, InfoHash = Shared });

        var act = () => context.SaveChangesAsync();

        await act.Should().ThrowAsync<DbUpdateException>();
    }

    private static string Handle(long clientId, string hash, bool added) =>
        $$"""'{"clientId":{{clientId}},"indexerId":3,"releaseId":"guid","infoHash":"{{hash}}","stagingDir":"/data","addedByWondarr":{{(added ? "true" : "false")}}}'""";

    private static string Item(long id, string source, string handle, string state, string created) =>
        $"({id}, {id}, 1, 1, '{source}', {handle}, 'wondarr/x', '{state}', 0, 0, 1, '{created}', '{created}', '{created}', '{created}')";

    private static async Task MigrateAsync(SqliteTestDatabase database, string? target = null)
    {
        await using var context = database.CreateContext(new FakeTimeProvider());
        await context.GetService<IMigrator>().MigrateAsync(target);
    }

    private static async Task ExecuteAsync(SqliteTestDatabase database, string sql)
    {
        SqliteConnection.ClearPool(new SqliteConnection($"Data Source={database.FilePath}"));

        await using var connection = new SqliteConnection($"Data Source={database.FilePath};Pooling=False;Foreign Keys=False");
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
