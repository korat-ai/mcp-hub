using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddEncryptedConnections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Encrypted",
                table: "Sessions",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "EncryptedOnly",
                table: "McpServers",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // A later Down can refuse after EF has committed this one. A
            // forward migration could then recreate only the default values.
            // Keep the check, locks and both drops in one database statement.
            migrationBuilder.Sql("""
                DO $rollback$
                BEGIN
                    LOCK TABLE "Sessions", "McpServers" IN ACCESS EXCLUSIVE MODE;
                    IF current_setting('transaction_isolation') <> 'read committed'
                        OR EXISTS (SELECT FROM "Sessions" WHERE "Encrypted")
                        OR EXISTS (SELECT FROM "McpServers" WHERE "EncryptedOnly") THEN
                        RAISE EXCEPTION 'Preserve connection settings and session history before rollback'
                            USING ERRCODE = '23514', CONSTRAINT = 'EncryptedConnectionHistory';
                    END IF;

                    ALTER TABLE "Sessions" DROP COLUMN "Encrypted";
                    ALTER TABLE "McpServers" DROP COLUMN "EncryptedOnly";
                END
                $rollback$;
                """);
        }
    }
}
