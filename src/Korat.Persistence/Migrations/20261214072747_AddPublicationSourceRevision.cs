using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPublicationSourceRevision : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "PublicationRevision",
                table: "McpServers",
                type: "uuid",
                nullable: true);

            // A digest alone cannot distinguish A -> B -> A. Cover all writers,
            // including old application instances, during a rolling upgrade.
            // Compare actual persisted values, including null transitions. A
            // ciphertext change conservatively invalidates any previous review.
            migrationBuilder.Sql("""
                CREATE FUNCTION korat_set_publication_revision() RETURNS trigger
                LANGUAGE plpgsql AS $revision$
                BEGIN
                    IF TG_OP = 'INSERT' THEN
                        NEW."PublicationRevision" := gen_random_uuid();
                    ELSIF OLD."PublicationRevision" IS NULL OR
                        ROW(NEW."Id" COLLATE "C", NEW."SpaceId" COLLATE "C",
                            NEW."PublisherNodeId" COLLATE "C", NEW."DisplayName" COLLATE "C",
                            NEW."Transport" COLLATE "C", NEW."LaunchCommand" COLLATE "C",
                            NEW."LaunchArguments" COLLATE "C", NEW."RemoteUrl" COLLATE "C",
                            NEW."AuthMode" COLLATE "C", NEW."AuthHeaderName" COLLATE "C",
                            NEW."EncryptedSecret" COLLATE "C", NEW."EncryptedOAuthToken" COLLATE "C",
                            NEW."Status", NEW."IsAsserted")
                        IS DISTINCT FROM
                        ROW(OLD."Id" COLLATE "C", OLD."SpaceId" COLLATE "C",
                            OLD."PublisherNodeId" COLLATE "C", OLD."DisplayName" COLLATE "C",
                            OLD."Transport" COLLATE "C", OLD."LaunchCommand" COLLATE "C",
                            OLD."LaunchArguments" COLLATE "C", OLD."RemoteUrl" COLLATE "C",
                            OLD."AuthMode" COLLATE "C", OLD."AuthHeaderName" COLLATE "C",
                            OLD."EncryptedSecret" COLLATE "C", OLD."EncryptedOAuthToken" COLLATE "C",
                            OLD."Status", OLD."IsAsserted") THEN
                        NEW."PublicationRevision" := gen_random_uuid();
                    ELSE
                        NEW."PublicationRevision" := OLD."PublicationRevision";
                    END IF;
                    RETURN NEW;
                END
                $revision$;

                CREATE TRIGGER korat_publication_revision
                BEFORE INSERT OR UPDATE ON "McpServers"
                FOR EACH ROW EXECUTE FUNCTION korat_set_publication_revision();

                UPDATE "McpServers" SET "PublicationRevision" = NULL WHERE "PublicationRevision" IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER korat_publication_revision ON "McpServers";
                DROP FUNCTION korat_set_publication_revision();
                """);
            migrationBuilder.DropColumn(
                name: "PublicationRevision",
                table: "McpServers");
        }
    }
}
