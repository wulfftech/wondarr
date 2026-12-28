using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wondarr.Core.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAddedTorrents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "added_torrent",
                columns: table => new
                {
                    id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    download_client_id = table.Column<long>(type: "INTEGER", nullable: false),
                    info_hash = table.Column<string>(type: "TEXT", nullable: false),
                    added_at = table.Column<DateTime>(type: "TEXT", nullable: false),
                    last_grabbed_at = table.Column<DateTime>(type: "TEXT", nullable: false),
                    client_added_at = table.Column<DateTime>(type: "TEXT", nullable: true),
                    imported = table.Column<bool>(type: "INTEGER", nullable: true),
                    created_at = table.Column<DateTime>(type: "TEXT", nullable: false),
                    updated_at = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_added_torrent", x => x.id);
                    table.ForeignKey(
                        name: "fk_added_torrent_download_client_download_client_id",
                        column: x => x.download_client_id,
                        principalTable: "download_client",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_added_torrent_download_client_id_info_hash",
                table: "added_torrent",
                columns: new[] { "download_client_id", "info_hash" },
                unique: true);

            // The torrents this version did not see being added: a queue item's stored handle says whether
            // Wondarr added its torrent. The earliest such item is taken as the add, so a torrent the client
            // says is newer than that is not taken for Wondarr's; "imported" stays unknown (null) without an
            // imported item, because the user may have cleared one. A handle that is not JSON, or names no
            // client that still exists, is skipped. CASE, not AND: only it keeps json_extract from being
            // tried on a handle json_valid refused.
            migrationBuilder.Sql(
                """
                INSERT OR IGNORE INTO added_torrent
                    (download_client_id, info_hash, added_at, last_grabbed_at, client_added_at, imported, created_at, updated_at)
                SELECT client.id, grab.info_hash,
                       MIN(CASE WHEN grab.added = 1 THEN grab.created_at END),
                       MAX(grab.created_at),
                       NULL,
                       MAX(CASE WHEN grab.state = 'Imported' THEN 1 END),
                       MAX(grab.created_at),
                       MAX(grab.created_at)
                FROM (SELECT state, created_at,
                             CASE WHEN json_valid(handle) THEN json_extract(handle, '$.clientId') END AS client_id,
                             CASE WHEN json_valid(handle) THEN lower(json_extract(handle, '$.infoHash')) END AS info_hash,
                             CASE WHEN json_valid(handle) THEN json_extract(handle, '$.addedByWondarr') END AS added
                      FROM queue_item
                      WHERE source_type = 'torznab') AS grab
                JOIN download_client AS client ON client.id = grab.client_id
                WHERE grab.info_hash <> '' AND grab.info_hash NOT GLOB '*[^0-9a-f]*'
                GROUP BY client.id, grab.info_hash
                HAVING MAX(CASE WHEN grab.added = 1 THEN 1 ELSE 0 END) = 1;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "added_torrent");
        }
    }
}
