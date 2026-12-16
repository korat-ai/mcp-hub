using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberOpeningCoverage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MemberOpeningCoverages",
                columns: table => new
                {
                    ActivationId = table.Column<Guid>(type: "uuid", nullable: false),
                    GrantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ActivationVersion = table.Column<Guid>(type: "uuid", nullable: false),
                    HandleCount = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberOpeningCoverages", x => x.ActivationId);
                    table.CheckConstraint("MemberOpeningHandleCount", "\"HandleCount\" >= 0");
                    table.ForeignKey(
                        name: "FK_MemberOpeningCoverages_MemberActivations_ActivationId_Grant~",
                        columns: x => new { x.ActivationId, x.GrantId },
                        principalTable: "MemberActivations",
                        principalColumns: new[] { "Id", "GrantId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MemberOpeningCoverages_ActivationId_GrantId",
                table: "MemberOpeningCoverages",
                columns: new[] { "ActivationId", "GrantId" });

            migrationBuilder.Sql("""
                CREATE FUNCTION preserve_member_opening_coverage() RETURNS trigger
                LANGUAGE plpgsql AS $guard$
                BEGIN
                    IF pg_trigger_depth() = 2 THEN
                        IF TG_OP = 'INSERT' AND NEW."HandleCount" = 0 THEN RETURN NEW; END IF;
                        IF TG_OP = 'UPDATE'
                            AND NEW."ActivationId" = OLD."ActivationId" AND NEW."GrantId" = OLD."GrantId"
                            AND NEW."ActivationVersion" = OLD."ActivationVersion"
                            AND NEW."HandleCount" = OLD."HandleCount" + 1
                        THEN RETURN NEW; END IF;
                    END IF;
                    RAISE EXCEPTION 'Invalid member opening coverage transition'
                        USING ERRCODE = '23514', CONSTRAINT = 'MemberOpeningCoverageMonotone';
                END
                $guard$;
                CREATE TRIGGER preserve_member_opening_coverage
                    BEFORE INSERT OR UPDATE ON "MemberOpeningCoverages"
                    FOR EACH ROW EXECUTE FUNCTION preserve_member_opening_coverage();
                CREATE TRIGGER preserve_member_opening_coverage_history
                    BEFORE DELETE OR TRUNCATE ON "MemberOpeningCoverages"
                    FOR EACH STATEMENT EXECUTE FUNCTION preserve_member_opening_coverage();

                CREATE FUNCTION start_member_opening_coverage() RETURNS trigger
                LANGUAGE plpgsql AS $start$
                BEGIN
                    -- A writable CTE can run the handle trigger first. Require
                    -- issuance and opening to be ordered statements as in EF.
                    IF EXISTS (SELECT 1 FROM "MemberHandleIntents" WHERE "ActivationId" = NEW."Id") THEN
                        RAISE EXCEPTION 'Member activation must precede opening'
                            USING ERRCODE = '23514', CONSTRAINT = 'MemberOpeningCoverageOrder';
                    END IF;
                    INSERT INTO "MemberOpeningCoverages" ("ActivationId", "GrantId", "ActivationVersion", "HandleCount")
                        VALUES (NEW."Id", NEW."GrantId", NEW."Version", 0);
                    RETURN NEW;
                END
                $start$;
                CREATE TRIGGER start_member_opening_coverage
                    AFTER INSERT ON "MemberActivations"
                    FOR EACH ROW EXECUTE FUNCTION start_member_opening_coverage();

                CREATE FUNCTION count_member_opening() RETURNS trigger
                LANGUAGE plpgsql AS $count$
                BEGIN
                    -- Never create coverage for a pre-migration activation.
                    -- Count even mismatched versions so recovery sees the discrepancy.
                    UPDATE "MemberOpeningCoverages" SET "HandleCount" = "HandleCount" + 1
                    WHERE "ActivationId" = NEW."ActivationId" AND "GrantId" = NEW."GrantId";
                    RETURN NEW;
                END
                $count$;
                CREATE TRIGGER count_member_opening
                    AFTER INSERT ON "MemberHandleIntents"
                    FOR EACH ROW EXECUTE FUNCTION count_member_opening();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "MemberHandleIntents", "MemberActivations", "MemberOpeningCoverages" IN ACCESS EXCLUSIVE MODE;
                DO $rollback$
                BEGIN
                    -- Observe issuances committed while acquiring the locks.
                    IF current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'Opening coverage rollback requires read committed isolation';
                    END IF;
                    IF EXISTS (SELECT 1 FROM "MemberOpeningCoverages") THEN
                        RAISE EXCEPTION 'Preserve member opening coverage before rollback';
                    END IF;
                END
                $rollback$;
                DROP TRIGGER count_member_opening ON "MemberHandleIntents";
                DROP TRIGGER start_member_opening_coverage ON "MemberActivations";
                DROP FUNCTION count_member_opening();
                DROP FUNCTION start_member_opening_coverage();
                """);

            migrationBuilder.DropTable(
                name: "MemberOpeningCoverages");

            migrationBuilder.Sql("DROP FUNCTION preserve_member_opening_coverage();");
        }
    }
}
