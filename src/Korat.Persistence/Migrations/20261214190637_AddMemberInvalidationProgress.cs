using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberInvalidationProgress : Migration
    {
        private const string VerifySessionIndex = """
            DO $verify$
            BEGIN
                IF NOT EXISTS (
                    SELECT 1 FROM pg_index i
                    JOIN pg_class t ON t.oid = i.indrelid
                    JOIN pg_namespace n ON t.relnamespace = n.oid
                    WHERE i.indexrelid = to_regclass('"IX_Sessions_GrantId_Id"')
                        AND i.indrelid = '"Sessions"'::regclass AND i.indisvalid AND i.indisready
                        AND pg_get_indexdef(i.indexrelid) = format(
                            'CREATE INDEX "IX_Sessions_GrantId_Id" ON %I."Sessions" USING btree ("GrantId", "Id")',
                            n.nspname)
                ) THEN
                    RAISE EXCEPTION 'Inspect invalid or unexpected IX_Sessions_GrantId_Id before retrying';
                END IF;
            END
            $verify$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Build on the busy Sessions table before starting transactional DDL.
            // A retry can encounter a completed index or one left INVALID after
            // interruption. Never accept the latter or replace a name collision.
            migrationBuilder.Sql("""
                CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_Sessions_GrantId_Id"
                ON "Sessions" ("GrantId", "Id");
                """, suppressTransaction: true);
            migrationBuilder.Sql(VerifySessionIndex);

            migrationBuilder.CreateTable(
                name: "MemberInvalidationSchedules",
                columns: table => new
                {
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    DueAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberInvalidationSchedules", x => x.OrganizationId);
                });

            migrationBuilder.CreateTable(
                name: "MemberInvalidationProgress",
                columns: table => new
                {
                    ActivationId = table.Column<Guid>(type: "uuid", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    DueAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ClaimId = table.Column<Guid>(type: "uuid", nullable: true),
                    BackendNext = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    RegistryDone = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    BackendDone = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    RegistryGeneration = table.Column<Guid>(type: "uuid", nullable: true),
                    RegistryAfter = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    RegistryThrough = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    BackendAfter = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    BackendThrough = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberInvalidationProgress", x => x.ActivationId);
                    table.ForeignKey(
                        name: "FK_MemberInvalidationProgress_MemberActivations_ActivationId",
                        column: x => x.ActivationId,
                        principalTable: "MemberActivations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_MemberInvalidationProgress_MemberInvalidationSchedules_Orga~",
                        column: x => x.OrganizationId,
                        principalTable: "MemberInvalidationSchedules",
                        principalColumn: "OrganizationId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MemberInvalidationProgress_Organization_Due_Activation",
                table: "MemberInvalidationProgress",
                columns: new[] { "OrganizationId", "DueAt", "ActivationId" });

            migrationBuilder.CreateIndex(
                name: "IX_MemberInvalidationSchedules_DueAt_OrganizationId",
                table: "MemberInvalidationSchedules",
                columns: new[] { "DueAt", "OrganizationId" });

            // Install before the backfill in the same transaction. CREATE TRIGGER
            // serializes with activation writers. A separate statement below sees
            // revocations committed while waiting for that lock.
            migrationBuilder.Sql("""
                CREATE FUNCTION enqueue_member_invalidation() RETURNS trigger
                LANGUAGE plpgsql AS $enqueue$
                DECLARE
                    org_id uuid;
                BEGIN
                    IF TG_OP = 'UPDATE' AND OLD."RevokedAt" IS NOT NULL
                        AND OLD."InvalidationCompletedAt" IS NULL THEN
                        RETURN NULL;
                    END IF;

                    SELECT "OrganizationId" INTO STRICT org_id
                    FROM "MemberServiceRequests" WHERE "Id" = NEW."RequestId";

                    INSERT INTO "MemberInvalidationSchedules" AS schedule ("OrganizationId", "DueAt")
                    VALUES (org_id, statement_timestamp())
                    ON CONFLICT ("OrganizationId") DO UPDATE
                    SET "DueAt" = LEAST(schedule."DueAt", EXCLUDED."DueAt");

                    INSERT INTO "MemberInvalidationProgress" ("ActivationId", "OrganizationId", "DueAt")
                    VALUES (NEW."Id", org_id, statement_timestamp())
                    ON CONFLICT ("ActivationId") DO NOTHING;
                    RETURN NULL;
                END
                $enqueue$;

                CREATE TRIGGER enqueue_member_invalidation
                AFTER INSERT OR UPDATE OF "RevokedAt", "InvalidationCompletedAt" ON "MemberActivations"
                FOR EACH ROW
                WHEN (NEW."RevokedAt" IS NOT NULL AND NEW."InvalidationCompletedAt" IS NULL)
                EXECUTE FUNCTION enqueue_member_invalidation();
                """);

            migrationBuilder.Sql("""
                INSERT INTO "MemberInvalidationSchedules" ("OrganizationId", "DueAt")
                SELECT DISTINCT r."OrganizationId", statement_timestamp()
                FROM "MemberActivations" a
                JOIN "MemberServiceRequests" r ON r."Id" = a."RequestId"
                WHERE a."RevokedAt" IS NOT NULL AND a."InvalidationCompletedAt" IS NULL;

                INSERT INTO "MemberInvalidationProgress" ("ActivationId", "OrganizationId", "DueAt")
                SELECT a."Id", r."OrganizationId", s."DueAt"
                FROM "MemberActivations" a
                JOIN "MemberServiceRequests" r ON r."Id" = a."RequestId"
                JOIN "MemberInvalidationSchedules" s ON s."OrganizationId" = r."OrganizationId"
                WHERE a."RevokedAt" IS NOT NULL AND a."InvalidationCompletedAt" IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(VerifySessionIndex);
            migrationBuilder.Sql("""
                DROP TRIGGER enqueue_member_invalidation ON "MemberActivations";
                DROP FUNCTION enqueue_member_invalidation();
                """);

            migrationBuilder.DropTable(
                name: "MemberInvalidationProgress");

            migrationBuilder.DropTable(
                name: "MemberInvalidationSchedules");

            migrationBuilder.DropIndex(
                name: "IX_Sessions_GrantId_Id",
                table: "Sessions");
        }
    }
}
