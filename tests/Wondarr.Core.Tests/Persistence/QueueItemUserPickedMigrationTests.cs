using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Wondarr.Core.Tests.Persistence;

/// <summary>A download the user picked before the update is still their pick when it is imported after it.</summary>
public sealed class QueueItemUserPickedMigrationTests
{
    private const string PreviousMigration = "20261228011715_AddAddedTorrents";
    private const string Date = "'2026-12-01 00:00:00'";

    [Fact]
    public async Task Only_the_grab_the_user_made_in_an_interactive_search_becomes_picked()
    {
        using var database = new SqliteTestDatabase();
        await MigrateAsync(database, PreviousMigration);
        await ExecuteAsync(
            database,
            $"""
            INSERT INTO search_run (id, song_id, "trigger", started_at, sources, queries, candidate_count, created_at, updated_at)
            VALUES (1, 10, 'Manual', {Date}, '[]', '[]', 1, {Date}, {Date}),
                   (2, 20, 'Automatic', {Date}, '[]', '[]', 1, {Date}, {Date});

            INSERT INTO queue_item (id, song_id, candidate_id, search_run_id, source_type, destination, state, progress, bytes_transferred, attempt, state_changed_at, last_progress_at, created_at, updated_at)
            VALUES {Item(1, song: 10, run: 1, attempt: 1, "Failed")},
                   {Item(2, song: 10, run: 1, attempt: 2, "Downloading")},
                   {Item(3, song: 11, run: 1, attempt: 1, "Downloading")},
                   {Item(4, song: 20, run: 2, attempt: 1, "Downloading")};
            """);

        await MigrateAsync(database);

        (await database.ReadStringsAsync("SELECT CAST(id AS TEXT) FROM queue_item WHERE user_picked = 1;")).Should().Equal("1");
    }

    private static string Item(long id, long song, long run, int attempt, string state) =>
        $"({id}, {song}, 1, {run}, 'soulseek', 'wondarr/x', '{state}', 0, 0, {attempt}, {Date}, {Date}, {Date}, {Date})";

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
