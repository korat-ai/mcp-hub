using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberActionOutputs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MemberActionOutputs",
                columns: table => new
                {
                    AttemptId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReservationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActivationId = table.Column<Guid>(type: "uuid", nullable: false),
                    GrantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ReservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    InvokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberActionOutputs", x => x.AttemptId);
                    table.CheckConstraint("MemberActionOutputIdentity", "\"AttemptId\" <> '00000000-0000-0000-0000-000000000000'\nAND \"ReservationId\" <> '00000000-0000-0000-0000-000000000000'\nAND \"ActivationId\" <> '00000000-0000-0000-0000-000000000000'\nAND btrim(\"GrantId\") <> ''\nAND \"Digest\" COLLATE \"C\" ~ '^[0-9A-F]{64}$'");
                    table.CheckConstraint("MemberActionOutputState", "isfinite(\"ReservedAt\") AND (\n    (\"State\" IN ('pending', 'uncertain') AND \"InvokedAt\" IS NULL AND \"FinishedAt\" IS NULL) OR\n    (\"State\" = 'skipped' AND \"InvokedAt\" IS NULL AND \"FinishedAt\" IS NOT NULL\n        AND isfinite(\"FinishedAt\") AND \"FinishedAt\" >= \"ReservedAt\") OR\n    (\"State\" = 'invoked' AND \"InvokedAt\" IS NOT NULL AND \"FinishedAt\" IS NULL\n        AND isfinite(\"InvokedAt\") AND \"InvokedAt\" >= \"ReservedAt\") OR\n    (\"State\" = 'returned' AND \"InvokedAt\" IS NOT NULL AND \"FinishedAt\" IS NOT NULL\n        AND isfinite(\"InvokedAt\") AND isfinite(\"FinishedAt\")\n        AND \"InvokedAt\" >= \"ReservedAt\" AND \"FinishedAt\" >= \"InvokedAt\"))");
                    table.ForeignKey(
                        name: "FK_MemberActionOutputs_MemberActionStarts_AttemptId",
                        column: x => x.AttemptId,
                        principalTable: "MemberActionStarts",
                        principalColumn: "AttemptId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MemberActionOutputs_PendingPair",
                table: "MemberActionOutputs",
                columns: new[] { "ActivationId", "GrantId" },
                unique: true,
                filter: "\"State\" = 'pending'");

            migrationBuilder.CreateIndex(
                name: "IX_MemberActionOutputs_ReservationId",
                table: "MemberActionOutputs",
                column: "ReservationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MemberActionOutputs_UnresolvedPair",
                table: "MemberActionOutputs",
                columns: new[] { "ActivationId", "GrantId" },
                filter: "\"FinishedAt\" IS NULL");

            migrationBuilder.Sql("""
                CREATE FUNCTION check_member_action_output() RETURNS trigger
                LANGUAGE plpgsql AS $output$
                BEGIN
                    IF TG_OP = 'INSERT' THEN
                        IF NEW."State" = 'pending' AND NEW."InvokedAt" IS NULL AND NEW."FinishedAt" IS NULL
                           AND EXISTS (
                            SELECT FROM "MemberActionStarts" s
                            WHERE s."AttemptId" = NEW."AttemptId" AND s."State" = 'started'
                              AND s."ActivationId" = NEW."ActivationId" AND s."GrantId" = NEW."GrantId"
                              AND s."FinishedAt" <= NEW."ReservedAt"
                        ) THEN RETURN NEW; END IF;
                    ELSIF TG_OP = 'UPDATE' THEN
                        IF (to_jsonb(OLD) - 'State' - 'InvokedAt' - 'FinishedAt') =
                           (to_jsonb(NEW) - 'State' - 'InvokedAt' - 'FinishedAt') AND (
                            (OLD."State" = 'pending' AND NEW."State" IN ('skipped', 'uncertain', 'invoked')) OR
                            (OLD."State" = 'invoked' AND NEW."State" = 'returned' AND NEW."InvokedAt" = OLD."InvokedAt")
                        ) THEN RETURN NEW; END IF;
                    END IF;
                    RAISE EXCEPTION 'Invalid action output transition'
                        USING ERRCODE = '23514', CONSTRAINT = 'MemberActionOutputTransition';
                END
                $output$;

                CREATE TRIGGER preserve_member_action_output BEFORE INSERT OR UPDATE OR DELETE
                    ON "MemberActionOutputs" FOR EACH ROW EXECUTE FUNCTION check_member_action_output();
                CREATE TRIGGER preserve_member_action_outputs BEFORE TRUNCATE
                    ON "MemberActionOutputs" FOR EACH STATEMENT EXECUTE FUNCTION check_member_action_output();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "MemberActionOutputs" IN ACCESS EXCLUSIVE MODE;
                DO $rollback$
                BEGIN
                    IF EXISTS (SELECT FROM "MemberActionOutputs") THEN
                        RAISE EXCEPTION 'Member action output history cannot be discarded'
                            USING ERRCODE = '23514', CONSTRAINT = 'MemberActionOutputHistory';
                    END IF;
                END
                $rollback$;
                """);
            migrationBuilder.DropTable(
                name: "MemberActionOutputs");
            migrationBuilder.Sql("DROP FUNCTION check_member_action_output();");
        }
    }
}
