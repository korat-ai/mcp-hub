using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberOpenIntents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MemberHandleIntents",
                columns: table => new
                {
                    Handle = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ActivationId = table.Column<Guid>(type: "uuid", nullable: false),
                    GrantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ActivationVersion = table.Column<Guid>(type: "uuid", nullable: false),
                    Stamp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ConsumerId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberHandleIntents", x => x.Handle);
                    table.CheckConstraint("MemberHandleIntentIdentity", "\"Handle\" COLLATE \"C\" ~ '^[0-9A-F]{32}$'\nAND \"Stamp\" COLLATE \"C\" ~ '^[0-9A-F]{64}$'\nAND \"ActivationVersion\" <> '00000000-0000-0000-0000-000000000000'\nAND btrim(\"ConsumerId\") <> ''");
                    table.ForeignKey(
                        name: "FK_MemberHandleIntents_MemberActivations_ActivationId_GrantId",
                        columns: x => new { x.ActivationId, x.GrantId },
                        principalTable: "MemberActivations",
                        principalColumns: new[] { "Id", "GrantId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "MemberBackendIntents",
                columns: table => new
                {
                    SessionId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Handle = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ExecutionBinding = table.Column<Guid>(type: "uuid", nullable: false),
                    DefinitionDigest = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Transport = table.Column<string>(type: "text", nullable: false),
                    PublisherNodeId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberBackendIntents", x => x.SessionId);
                    table.CheckConstraint("MemberBackendIntentTarget", "\"SessionId\" COLLATE \"C\" ~ '^[0-9a-f]{32}$'\nAND \"DefinitionDigest\" COLLATE \"C\" ~ '^[0-9a-f]{32}$'\nAND \"ExecutionBinding\" <> '00000000-0000-0000-0000-000000000000'\nAND ((\"Transport\" = 'http_cloud' AND \"PublisherNodeId\" = '')\n    OR (\"Transport\" = 'Stdio' AND \"PublisherNodeId\" COLLATE \"C\" ~ '^[0-9a-fA-F]{32}$'))");
                    table.ForeignKey(
                        name: "FK_MemberBackendIntents_MemberHandleIntents_Handle",
                        column: x => x.Handle,
                        principalTable: "MemberHandleIntents",
                        principalColumn: "Handle",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MemberBackendIntents_Handle_SessionId",
                table: "MemberBackendIntents",
                columns: new[] { "Handle", "SessionId" });

            migrationBuilder.CreateIndex(
                name: "IX_MemberHandleIntents_ActivationId_GrantId",
                table: "MemberHandleIntents",
                columns: new[] { "ActivationId", "GrantId" });

            migrationBuilder.CreateIndex(
                name: "IX_MemberHandleIntents_ActivationId_Handle",
                table: "MemberHandleIntents",
                columns: new[] { "ActivationId", "Handle" });

            // Losing an attempt could hide work even when no session was ever recorded.
            migrationBuilder.Sql("""
                CREATE FUNCTION preserve_member_open_intent() RETURNS trigger
                LANGUAGE plpgsql AS $guard$
                BEGIN
                    RAISE EXCEPTION 'Member opening attempts are append-only'
                        USING ERRCODE = '23514', CONSTRAINT = 'MemberOpenIntentAppendOnly';
                END
                $guard$;
                CREATE TRIGGER preserve_member_handle_intent
                    BEFORE UPDATE OR DELETE OR TRUNCATE ON "MemberHandleIntents"
                    FOR EACH STATEMENT EXECUTE FUNCTION preserve_member_open_intent();
                CREATE TRIGGER preserve_member_backend_intent
                    BEFORE UPDATE OR DELETE OR TRUNCATE ON "MemberBackendIntents"
                    FOR EACH STATEMENT EXECUTE FUNCTION preserve_member_open_intent();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "MemberHandleIntents", "MemberBackendIntents" IN ACCESS EXCLUSIVE MODE;
                DO $rollback$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "MemberHandleIntents")
                        OR EXISTS (SELECT 1 FROM "MemberBackendIntents") THEN
                        RAISE EXCEPTION 'Preserve member opening attempts before rollback';
                    END IF;
                END
                $rollback$;
                """);

            migrationBuilder.DropTable(
                name: "MemberBackendIntents");

            migrationBuilder.DropTable(
                name: "MemberHandleIntents");

            migrationBuilder.Sql("DROP FUNCTION preserve_member_open_intent();");
        }
    }
}
