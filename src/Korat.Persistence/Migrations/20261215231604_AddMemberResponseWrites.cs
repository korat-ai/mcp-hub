using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberResponseWrites : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MemberResponseCoverages",
                columns: table => new
                {
                    Handle = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    AttemptCount = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberResponseCoverages", x => x.Handle);
                    table.CheckConstraint("MemberResponseAttemptCount", "\"AttemptCount\" >= 0");
                    table.ForeignKey(
                        name: "FK_MemberResponseCoverages_MemberHandleIntents_Handle",
                        column: x => x.Handle,
                        principalTable: "MemberHandleIntents",
                        principalColumn: "Handle",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "MemberResponseWrites",
                columns: table => new
                {
                    Handle = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    AttemptId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActivationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActivationVersion = table.Column<Guid>(type: "uuid", nullable: false),
                    GrantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ConsumerId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Stamp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ReservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConfirmedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberResponseWrites", x => new { x.Handle, x.AttemptId });
                    table.CheckConstraint("MemberResponseWriteIdentity", "\"AttemptId\" <> '00000000-0000-0000-0000-000000000000'\nAND \"ActivationId\" <> '00000000-0000-0000-0000-000000000000'\nAND \"ActivationVersion\" <> '00000000-0000-0000-0000-000000000000'\nAND btrim(\"ConsumerId\") <> '' AND btrim(\"GrantId\") <> ''\nAND isfinite(\"ReservedAt\")\nAND (\"ConfirmedAt\" IS NULL OR (isfinite(\"ConfirmedAt\") AND \"ConfirmedAt\" >= \"ReservedAt\"))");
                    table.ForeignKey(
                        name: "FK_MemberResponseWrites_MemberResponseCoverages_Handle",
                        column: x => x.Handle,
                        principalTable: "MemberResponseCoverages",
                        principalColumn: "Handle",
                        onDelete: ReferentialAction.Restrict);
                });

            // Reserve zero BEFORE inserting the new opening, in the same transaction.
            // Defer only the FK check until commit so an existing opening cannot be
            // given coverage retroactively. Older writers still create uncovered
            // openings and could skip write registration: coordinate the cutover.
            migrationBuilder.Sql("""
                ALTER TABLE "MemberResponseCoverages"
                    ALTER CONSTRAINT "FK_MemberResponseCoverages_MemberHandleIntents_Handle"
                    DEFERRABLE INITIALLY DEFERRED;

                CREATE FUNCTION preserve_member_response_coverage() RETURNS trigger
                LANGUAGE plpgsql AS $coverage$
                BEGIN
                    IF TG_OP = 'INSERT' THEN
                        IF NEW."AttemptCount" = 0 AND NOT EXISTS (
                            SELECT 1 FROM "MemberHandleIntents" WHERE "Handle" = NEW."Handle"
                        ) THEN RETURN NEW; END IF;
                    ELSIF TG_OP = 'UPDATE' AND pg_trigger_depth() = 2
                        AND NEW."Handle" = OLD."Handle"
                        AND NEW."AttemptCount" = OLD."AttemptCount" + 1 THEN
                        RETURN NEW;
                    END IF;
                    RAISE EXCEPTION 'Invalid response write coverage transition'
                        USING ERRCODE = '23514', CONSTRAINT = 'MemberResponseCoverageMonotone';
                END
                $coverage$;
                CREATE TRIGGER preserve_member_response_coverage
                    BEFORE INSERT OR UPDATE ON "MemberResponseCoverages"
                    FOR EACH ROW EXECUTE FUNCTION preserve_member_response_coverage();
                CREATE TRIGGER preserve_member_response_coverage_history
                    BEFORE DELETE OR TRUNCATE ON "MemberResponseCoverages"
                    FOR EACH STATEMENT EXECUTE FUNCTION preserve_member_response_coverage();

                CREATE FUNCTION preserve_member_response_write() RETURNS trigger
                LANGUAGE plpgsql AS $write$
                BEGIN
                    IF TG_OP = 'INSERT' AND NEW."ConfirmedAt" IS NULL THEN
                        UPDATE "MemberResponseCoverages" c
                           SET "AttemptCount" = c."AttemptCount" + 1
                          FROM "MemberHandleIntents" h
                         WHERE c."Handle" = NEW."Handle" AND h."Handle" = c."Handle"
                           AND h."ActivationId" = NEW."ActivationId"
                           AND h."ActivationVersion" = NEW."ActivationVersion"
                           AND h."GrantId" = NEW."GrantId" AND h."ConsumerId" = NEW."ConsumerId"
                           AND h."Stamp" = NEW."Stamp" AND h."CreatedAt" <= NEW."ReservedAt";
                        IF FOUND THEN RETURN NEW; END IF;
                    ELSIF TG_OP = 'UPDATE' AND OLD."ConfirmedAt" IS NULL AND NEW."ConfirmedAt" IS NOT NULL
                        AND (to_jsonb(NEW) - 'ConfirmedAt') = (to_jsonb(OLD) - 'ConfirmedAt') THEN
                        RETURN NEW;
                    END IF;
                    RAISE EXCEPTION 'Response write history can only advance to its first confirmation'
                        USING ERRCODE = '23514', CONSTRAINT = 'MemberResponseWriteMonotone';
                END
                $write$;
                -- Count only rows actually inserted, including in a multi-row statement
                -- or when ON CONFLICT DO NOTHING skips a duplicate reservation.
                CREATE TRIGGER preserve_member_response_write
                    AFTER INSERT OR UPDATE ON "MemberResponseWrites"
                    FOR EACH ROW EXECUTE FUNCTION preserve_member_response_write();
                CREATE TRIGGER preserve_member_response_write_history
                    BEFORE DELETE OR TRUNCATE ON "MemberResponseWrites"
                    FOR EACH STATEMENT EXECUTE FUNCTION preserve_member_response_write();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "MemberResponseCoverages", "MemberResponseWrites" IN ACCESS EXCLUSIVE MODE;
                DO $rollback$
                BEGIN
                    -- A transaction snapshot taken before LOCK can omit a committed opening.
                    IF current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'Response rollback requires read committed isolation';
                    END IF;
                    IF EXISTS (SELECT 1 FROM "MemberResponseCoverages")
                        OR EXISTS (SELECT 1 FROM "MemberResponseWrites") THEN
                        RAISE EXCEPTION 'Preserve response write history and coverage before rollback';
                    END IF;
                END
                $rollback$;
                """);

            migrationBuilder.DropTable(
                name: "MemberResponseWrites");

            migrationBuilder.DropTable(
                name: "MemberResponseCoverages");

            migrationBuilder.Sql("""
                DROP FUNCTION preserve_member_response_write();
                DROP FUNCTION preserve_member_response_coverage();
                """);
        }
    }
}
