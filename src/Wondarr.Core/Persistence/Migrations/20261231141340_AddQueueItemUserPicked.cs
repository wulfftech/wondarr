using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wondarr.Core.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddQueueItemUserPicked : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "user_picked",
                table: "queue_item",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            // A download the user picked before the update is still on its way: it stays their pick. Only the
            // first attempt of an interactive search's own song was one; later attempts and the other songs
            // of a container were taken by the search.
            migrationBuilder.Sql(
                """
                UPDATE queue_item SET user_picked = 1
                WHERE attempt = 1
                  AND EXISTS (SELECT 1 FROM search_run r
                              WHERE r.id = queue_item.search_run_id
                                AND r.song_id = queue_item.song_id
                                AND r.trigger = 'Manual');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "user_picked",
                table: "queue_item");
        }
    }
}
