using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wondarr.Core.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAccounts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "account",
                columns: table => new
                {
                    id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    username = table.Column<string>(type: "TEXT", nullable: true, collation: "NOCASE"),
                    salt = table.Column<string>(type: "TEXT", nullable: true),
                    hash = table.Column<string>(type: "TEXT", nullable: true),
                    iterations = table.Column<int>(type: "INTEGER", nullable: false),
                    domain_sid = table.Column<string>(type: "TEXT", nullable: true),
                    domain_name = table.Column<string>(type: "TEXT", nullable: true),
                    proxy_name = table.Column<string>(type: "TEXT", nullable: true, collation: "NOCASE"),
                    access = table.Column<string>(type: "TEXT", nullable: true),
                    listed_access = table.Column<string>(type: "TEXT", nullable: true),
                    enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    session_stamp = table.Column<string>(type: "TEXT", nullable: false),
                    last_sign_in_at = table.Column<DateTime>(type: "TEXT", nullable: true),
                    created_at = table.Column<DateTime>(type: "TEXT", nullable: false),
                    updated_at = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_account", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_account_domain_sid",
                table: "account",
                column: "domain_sid",
                unique: true,
                filter: "domain_sid IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_account_proxy_name",
                table: "account",
                column: "proxy_name",
                unique: true,
                filter: "proxy_name IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_account_username",
                table: "account",
                column: "username",
                unique: true,
                filter: "username IS NOT NULL");

            // The one login there was is the first Admin, with the password it had. CASE, not AND: only it keeps
            // json_extract from being tried on a value json_valid refused. A value that holds no usable login is
            // dropped, and the login page then offers to make one.
            migrationBuilder.Sql(
                """
                INSERT INTO account (username, salt, hash, iterations, access, enabled, session_stamp, created_at, updated_at)
                SELECT login.username, login.salt, login.hash, login.iterations, 'Admin', 1, hex(randomblob(16)), login.created_at, login.updated_at
                FROM (SELECT created_at, updated_at,
                             CASE WHEN json_valid(value) THEN json_extract(value, '$.username') END AS username,
                             CASE WHEN json_valid(value) THEN json_extract(value, '$.salt') END AS salt,
                             CASE WHEN json_valid(value) THEN json_extract(value, '$.hash') END AS hash,
                             CASE WHEN json_valid(value) THEN json_extract(value, '$.iterations') END AS iterations
                      FROM setting
                      WHERE key = 'auth.user') AS login
                WHERE login.username <> '' AND login.salt <> '' AND login.hash <> '' AND login.iterations > 0;
                """);
            migrationBuilder.Sql("DELETE FROM setting WHERE key = 'auth.user';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The version before knows one login: the oldest Admin with a password.
            migrationBuilder.Sql(
                """
                INSERT INTO setting (key, value, created_at, updated_at)
                SELECT 'auth.user',
                       json_object('username', username, 'salt', salt, 'iterations', iterations, 'hash', hash,
                                   'identifier', '00000000-0000-0000-0000-' || printf('%012d', id)),
                       created_at, updated_at
                FROM account
                WHERE enabled = 1 AND access = 'Admin' AND username IS NOT NULL AND hash IS NOT NULL
                ORDER BY id
                LIMIT 1;
                """);

            migrationBuilder.DropTable(
                name: "account");
        }
    }
}
