using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberTransferAttempts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MemberTransferCoverages",
                columns: table => new
                {
                    Handle = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ReceiverId = table.Column<Guid>(type: "uuid", nullable: false),
                    AttemptCount = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberTransferCoverages", x => x.Handle);
                    table.CheckConstraint("MemberTransferAttemptCount", "\"AttemptCount\" >= 0");
                });

            migrationBuilder.CreateTable(
                name: "MemberTransferAttempts",
                columns: table => new
                {
                    AttemptId = table.Column<Guid>(type: "uuid", nullable: false),
                    Handle = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ReceiverId = table.Column<Guid>(type: "uuid", nullable: false),
                    SessionId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ReservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ClaimedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Withheld = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberTransferAttempts", x => x.AttemptId);
                    table.CheckConstraint("MemberTransferAttemptState", "\"AttemptId\" <> '00000000-0000-0000-0000-000000000000'\nAND isfinite(\"ReservedAt\")\nAND (\"ClaimedAt\" IS NULL OR (isfinite(\"ClaimedAt\") AND \"ClaimedAt\" >= \"ReservedAt\"))\nAND (\"FinishedAt\" IS NULL OR (isfinite(\"FinishedAt\")\n    AND \"FinishedAt\" >= COALESCE(\"ClaimedAt\", \"ReservedAt\")\n    AND (\"ClaimedAt\" IS NOT NULL OR \"Withheld\")))\nAND (NOT \"Withheld\" OR \"FinishedAt\" IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_MemberTransferAttempts_MemberTransferCoverages_Handle",
                        column: x => x.Handle,
                        principalTable: "MemberTransferCoverages",
                        principalColumn: "Handle",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MemberTransferAttempts_Handle",
                table: "MemberTransferAttempts",
                column: "Handle");

            // A registration already pins its immutable receiver and requires a
            // matching opening at commit. Check it here instead of adding FKs
            // that would preempt the older tables' TRUNCATE guards.
            migrationBuilder.Sql("""
                CREATE FUNCTION preserve_member_transfer_coverage() RETURNS trigger
                LANGUAGE plpgsql AS $coverage$
                BEGIN
                    IF TG_OP = 'INSERT' THEN
                        IF current_setting('transaction_isolation') <> 'serializable' THEN
                            RAISE EXCEPTION 'Transfer coverage requires a serializable opening'
                                USING ERRCODE = '23514', CONSTRAINT = 'MemberTransferCoverageIsolation';
                        END IF;
                        IF NEW."AttemptCount" = 0
                            AND NOT EXISTS (SELECT 1 FROM "MemberHandleIntents" WHERE "Handle" = NEW."Handle")
                            AND EXISTS (
                                SELECT 1 FROM "MemberConsumerRegistrations"
                                WHERE "Handle" = NEW."Handle" AND "ReceiverId" = NEW."ReceiverId" AND NOT "Closed"
                            )
                        THEN RETURN NEW; END IF;
                    ELSIF TG_OP = 'UPDATE' AND pg_trigger_depth() = 2
                        AND NEW."Handle" = OLD."Handle" AND NEW."ReceiverId" = OLD."ReceiverId"
                        AND NEW."AttemptCount" = OLD."AttemptCount" + 1
                    THEN RETURN NEW; END IF;
                    RAISE EXCEPTION 'Invalid transfer coverage transition'
                        USING ERRCODE = '23514', CONSTRAINT = 'MemberTransferCoverageMonotone';
                END
                $coverage$;
                CREATE TRIGGER preserve_member_transfer_coverage
                    BEFORE INSERT OR UPDATE ON "MemberTransferCoverages"
                    FOR EACH ROW EXECUTE FUNCTION preserve_member_transfer_coverage();
                CREATE TRIGGER preserve_member_transfer_coverage_history
                    BEFORE DELETE OR TRUNCATE ON "MemberTransferCoverages"
                    FOR EACH STATEMENT EXECUTE FUNCTION preserve_member_transfer_coverage();

                CREATE FUNCTION preserve_member_transfer_attempt() RETURNS trigger
                LANGUAGE plpgsql AS $attempt$
                BEGIN
                    IF TG_OP = 'INSERT' AND NEW."ClaimedAt" IS NULL AND NEW."FinishedAt" IS NULL THEN
                        -- Serialize admission with both registration closure and
                        -- receiver drain. Backend intents are immutable and can
                        -- precede a Sessions row. Only compare database timestamps.
                        PERFORM 1
                        FROM "MemberConsumerRegistrations" i
                        JOIN "MemberReceiverStops" s ON s."Handle" = i."Handle" AND s."ReceiverId" = i."ReceiverId"
                        JOIN "MemberBackendIntents" b ON b."Handle" = i."Handle"
                        WHERE i."Handle" = NEW."Handle" AND i."ReceiverId" = NEW."ReceiverId"
                            AND NOT i."Closed" AND s."StartedAt" IS NOT NULL AND s."DrainedAt" IS NULL
                            AND b."SessionId" = NEW."SessionId"
                        FOR SHARE OF i, s;
                        IF FOUND THEN
                            UPDATE "MemberTransferCoverages" SET "AttemptCount" = "AttemptCount" + 1
                            WHERE "Handle" = NEW."Handle" AND "ReceiverId" = NEW."ReceiverId";
                            IF FOUND THEN RETURN NEW; END IF;
                        END IF;
                    ELSIF TG_OP = 'UPDATE' AND OLD."FinishedAt" IS NULL
                        AND NEW."AttemptId" = OLD."AttemptId" AND NEW."Handle" = OLD."Handle"
                        AND NEW."ReceiverId" = OLD."ReceiverId" AND NEW."SessionId" = OLD."SessionId"
                        AND NEW."ReservedAt" = OLD."ReservedAt" THEN
                        -- A queued reply can be withheld after closure. Neither
                        -- claim nor finish grants authority to invoke the writer.
                        -- The sender can record its own refusal only before
                        -- publishing. It never claims to be the reader.
                        IF OLD."ClaimedAt" IS NULL AND NEW."ClaimedAt" IS NULL
                            AND NEW."Withheld" AND NEW."FinishedAt" IS NOT NULL THEN RETURN NEW; END IF;
                        IF OLD."ClaimedAt" IS NULL AND NEW."ClaimedAt" IS NOT NULL
                            AND NEW."FinishedAt" IS NULL THEN RETURN NEW; END IF;
                        IF OLD."ClaimedAt" IS NOT NULL AND NEW."ClaimedAt" = OLD."ClaimedAt"
                            AND NEW."FinishedAt" IS NOT NULL THEN RETURN NEW; END IF;
                    END IF;
                    RAISE EXCEPTION 'Invalid transfer attempt transition'
                        USING ERRCODE = '23514', CONSTRAINT = 'MemberTransferAttemptMonotone';
                END
                $attempt$;
                -- Count only inserted rows, including with ON CONFLICT DO NOTHING.
                CREATE TRIGGER preserve_member_transfer_attempt
                    AFTER INSERT OR UPDATE ON "MemberTransferAttempts"
                    FOR EACH ROW EXECUTE FUNCTION preserve_member_transfer_attempt();
                CREATE TRIGGER preserve_member_transfer_attempt_history
                    BEFORE DELETE OR TRUNCATE ON "MemberTransferAttempts"
                    FOR EACH STATEMENT EXECUTE FUNCTION preserve_member_transfer_attempt();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "MemberTransferAttempts", "MemberTransferCoverages" IN ACCESS EXCLUSIVE MODE;
                DO $rollback$
                BEGIN
                    -- See any concurrent opening that committed while LOCK waited.
                    IF current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'Transfer rollback requires read committed isolation';
                    END IF;
                    IF EXISTS (SELECT 1 FROM "MemberTransferCoverages")
                        OR EXISTS (SELECT 1 FROM "MemberTransferAttempts") THEN
                        RAISE EXCEPTION 'Preserve transfer history and coverage before rollback';
                    END IF;
                END
                $rollback$;
                """);

            migrationBuilder.DropTable(
                name: "MemberTransferAttempts");

            migrationBuilder.DropTable(
                name: "MemberTransferCoverages");

            migrationBuilder.Sql("""
                DROP FUNCTION preserve_member_transfer_attempt();
                DROP FUNCTION preserve_member_transfer_coverage();
                """);
        }
    }
}
