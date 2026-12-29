using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberActionStarts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MemberActionStarts",
                columns: table => new
                {
                    AttemptId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReservationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActivationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActivationVersion = table.Column<Guid>(type: "uuid", nullable: false),
                    GrantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    PolicyRevision = table.Column<Guid>(type: "uuid", nullable: false),
                    SessionId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ExecutionId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestId = table.Column<long>(type: "bigint", nullable: false),
                    ReservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberActionStarts", x => x.AttemptId);
                    table.CheckConstraint("MemberActionStartIdentity", "\"AttemptId\" <> '00000000-0000-0000-0000-000000000000'\nAND \"ReservationId\" <> '00000000-0000-0000-0000-000000000000'\nAND \"ActivationId\" <> '00000000-0000-0000-0000-000000000000'\nAND \"ActivationVersion\" <> '00000000-0000-0000-0000-000000000000'\nAND \"OrganizationId\" <> '00000000-0000-0000-0000-000000000000'\nAND \"PolicyRevision\" <> '00000000-0000-0000-0000-000000000000'\nAND \"ExecutionId\" <> '00000000-0000-0000-0000-000000000000'\nAND btrim(\"GrantId\") <> '' AND \"SessionId\" COLLATE \"C\" ~ '^[0-9a-f]{32}$'\nAND \"RequestId\" > 0");
                    table.CheckConstraint("MemberActionStartState", "isfinite(\"ReservedAt\") AND (\n    (\"State\" = 'pending' AND \"FinishedAt\" IS NULL) OR\n    (\"State\" IN ('started', 'skipped', 'uncertain') AND \"FinishedAt\" IS NOT NULL\n        AND isfinite(\"FinishedAt\") AND \"FinishedAt\" >= \"ReservedAt\"))");
                    table.ForeignKey(
                        name: "FK_MemberActionStarts_MemberActivations_ActivationId_GrantId",
                        columns: x => new { x.ActivationId, x.GrantId },
                        principalTable: "MemberActivations",
                        principalColumns: new[] { "Id", "GrantId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_MemberActionStarts_MemberHttpExecutions_SessionId_Execution~",
                        columns: x => new { x.SessionId, x.ExecutionId },
                        principalTable: "MemberHttpExecutions",
                        principalColumns: new[] { "SessionId", "ExecutionId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MemberActionStarts_ActivationId_GrantId",
                table: "MemberActionStarts",
                columns: new[] { "ActivationId", "GrantId" },
                unique: true,
                filter: "\"FinishedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_MemberActionStarts_ReservationId",
                table: "MemberActionStarts",
                column: "ReservationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MemberActionStarts_SessionId_ExecutionId",
                table: "MemberActionStarts",
                columns: new[] { "SessionId", "ExecutionId" });

            migrationBuilder.CreateIndex(
                name: "IX_MemberActionStarts_SessionId_RequestId",
                table: "MemberActionStarts",
                columns: new[] { "SessionId", "RequestId" },
                unique: true);

            migrationBuilder.Sql("""
                CREATE FUNCTION check_member_action_start() RETURNS trigger
                LANGUAGE plpgsql AS $start$
                BEGIN
                    IF TG_OP = 'INSERT' THEN
                        IF NEW."State" = 'pending' AND NEW."FinishedAt" IS NULL AND EXISTS (
                            SELECT FROM "MemberHttpExecutions" e
                            JOIN "MemberActionPolicies" p
                              ON p."ActivationId" = e."ActivationId" AND p."GrantId" = e."GrantId"
                             AND p."ActivationVersion" = e."ActivationVersion" AND p."OrganizationId" = e."OrganizationId"
                            WHERE e."SessionId" = NEW."SessionId" AND e."ExecutionId" = NEW."ExecutionId"
                              AND e."ActivationId" = NEW."ActivationId" AND e."GrantId" = NEW."GrantId"
                              AND e."ActivationVersion" = NEW."ActivationVersion" AND e."OrganizationId" = NEW."OrganizationId"
                              AND e."ConfirmedAt" IS NULL AND p."Mode" = 'restricted'
                              AND p."Revision" = NEW."PolicyRevision"
                        ) THEN RETURN NEW; END IF;
                    ELSIF TG_OP = 'UPDATE' THEN
                        IF OLD."State" = 'pending' AND NEW."State" <> 'pending'
                           AND (to_jsonb(OLD) - 'State' - 'FinishedAt') = (to_jsonb(NEW) - 'State' - 'FinishedAt')
                        THEN RETURN NEW; END IF;
                    END IF;
                    RAISE EXCEPTION 'Invalid action start transition'
                        USING ERRCODE = '23514', CONSTRAINT = 'MemberActionStartTransition';
                END
                $start$;

                CREATE TRIGGER preserve_member_action_start BEFORE INSERT OR UPDATE OR DELETE
                    ON "MemberActionStarts" FOR EACH ROW EXECUTE FUNCTION check_member_action_start();
                CREATE TRIGGER preserve_member_action_starts BEFORE TRUNCATE
                    ON "MemberActionStarts" FOR EACH STATEMENT EXECUTE FUNCTION check_member_action_start();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "MemberActionStarts" IN ACCESS EXCLUSIVE MODE;
                DO $rollback$
                BEGIN
                    IF EXISTS (SELECT FROM "MemberActionStarts") THEN
                        RAISE EXCEPTION 'Member action start history cannot be discarded'
                            USING ERRCODE = '23514', CONSTRAINT = 'MemberActionStartHistory';
                    END IF;
                END
                $rollback$;
                """);
            migrationBuilder.DropTable(
                name: "MemberActionStarts");
            migrationBuilder.Sql("DROP FUNCTION check_member_action_start();");
        }
    }
}
