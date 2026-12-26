using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Time.Testing;
using Wondarr.Core.Domain;
using Wondarr.Core.Tests.Requests;
using Xunit;

namespace Wondarr.Core.Tests.Persistence;

/// <summary>The request tables arrive in, and leave, a database that already holds a library.</summary>
public sealed class MusicRequestMigrationTests
{
    private const string PreviousMigration = "20261225115735_AddReferenceFileDeletedSong";

    private static readonly string[] Tables = ["music_request", "music_request_item", "requester"];

    [Fact]
    public async Task A_library_from_the_previous_version_is_untouched_going_up_and_coming_back_down()
    {
        using var database = new SqliteTestDatabase();
        var time = new FakeTimeProvider();
        long songId;

        await using (var context = database.CreateContext(time))
        {
            await context.GetService<IMigrator>().MigrateAsync(PreviousMigration);
            songId = (await RequestTestData.AddSongAsync(context, "Glasshouse", withFile: true)).Id;
        }

        var before = await LibraryAsync(database);
        (await RequestTablesAsync(database)).Should().BeEmpty();

        await using (var context = database.CreateContext(time))
        {
            await context.GetService<IMigrator>().MigrateAsync();
        }

        (await LibraryAsync(database)).Should().Equal(before);
        (await RequestTablesAsync(database)).Should().Equal(Tables);

        await using (var context = database.CreateContext(time))
        {
            var requester = await RequestTestData.AddRequesterAsync(context);
            context.MusicRequests.Add(new MusicRequest
            {
                RequesterId = requester.Id,
                Source = "deezer",
                SourceId = "1",
                Title = "Glasshouse",
                Items = [new MusicRequestItem { Title = "Glasshouse", SongId = songId }],
            });
            await context.SaveChangesAsync();
        }

        await using (var context = database.CreateContext(time))
        {
            await context.GetService<IMigrator>().MigrateAsync(PreviousMigration);
        }

        (await LibraryAsync(database)).Should().Equal(before);
        (await RequestTablesAsync(database)).Should().BeEmpty();
        (await database.ReadStringsAsync("SELECT \"table\" FROM pragma_foreign_key_check;")).Should().BeEmpty();
    }

    private static Task<List<string>> RequestTablesAsync(SqliteTestDatabase database) => database.ReadStringsAsync(
        "SELECT name FROM sqlite_master WHERE type = 'table' AND (name LIKE 'music_request%' OR name = 'requester') ORDER BY name;");

    private static Task<List<string>> LibraryAsync(SqliteTestDatabase database) => database.ReadStringsAsync(
        "SELECT s.id || '|' || s.title || '|' || a.name || '|' || f.path FROM song s JOIN artist a ON a.id = s.primary_artist_id JOIN song_file f ON f.song_id = s.id;");
}
