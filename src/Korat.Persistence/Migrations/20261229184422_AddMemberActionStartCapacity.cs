using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberActionStartCapacity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // A start is permanent. Count actual inserts, including older writers, not
            // reservation attempts, retries, outputs, or completion of a prior start.
            // One statement also protects the backfill when running a generated script.
            migrationBuilder.Sql("""
                DO $capacity$
                BEGIN
                    IF current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'A fresh view of action history is required'
                            USING ERRCODE = '23514', CONSTRAINT = 'MemberActionCapacitySnapshot';
                    END IF;
                    LOCK TABLE "MemberActionStarts" IN SHARE ROW EXCLUSIVE MODE;

                    CREATE TABLE "MemberActionStartCapacity" (
                        "OrganizationId" uuid PRIMARY KEY CHECK ("OrganizationId" <> '00000000-0000-0000-0000-000000000000'),
                        "RecordedStarts" bigint NOT NULL DEFAULT 0 CHECK ("RecordedStarts" >= 0),
                        "MaximumStarts" bigint CHECK ("MaximumStarts" >= 0)
                    );
                    -- Reconciliation reads the original ledger. This dependency also
                    -- prevents older rollback scripts from dropping an empty ledger
                    -- with its charging trigger while a zero limit exists.
                    CREATE VIEW "MemberActionStartTotals" AS
                        SELECT "OrganizationId", count(*) AS "RecordedStarts"
                        FROM "MemberActionStarts" GROUP BY "OrganizationId";
                    INSERT INTO "MemberActionStartCapacity" ("OrganizationId", "RecordedStarts")
                    SELECT "OrganizationId", "RecordedStarts" FROM "MemberActionStartTotals";

                    CREATE FUNCTION reserve_member_action_capacity() RETURNS trigger
                    LANGUAGE plpgsql AS $reserve$
                    BEGIN
                        INSERT INTO "MemberActionStartCapacity" AS c ("OrganizationId", "RecordedStarts")
                        VALUES (NEW."OrganizationId", 1)
                        ON CONFLICT ("OrganizationId") DO UPDATE
                        SET "RecordedStarts" = c."RecordedStarts" + 1
                        WHERE c."MaximumStarts" IS NULL OR c."RecordedStarts" < c."MaximumStarts";
                        IF NOT FOUND THEN
                            RAISE EXCEPTION 'Action start capacity exhausted'
                                USING ERRCODE = '23514', CONSTRAINT = 'MemberActionStartCapacityExceeded';
                        END IF;
                        RETURN NULL;
                    END
                    $reserve$;
                    EXECUTE format('ALTER FUNCTION reserve_member_action_capacity() SET search_path = pg_catalog, %I, pg_temp',
                        current_schema());
                    CREATE TRIGGER reserve_member_action_capacity AFTER INSERT ON "MemberActionStarts"
                        FOR EACH ROW EXECUTE FUNCTION reserve_member_action_capacity();

                    CREATE FUNCTION preserve_member_action_capacity() RETURNS trigger
                    LANGUAGE plpgsql AS $preserve$
                    BEGIN
                        IF TG_OP = 'UPDATE' AND NEW."OrganizationId" = OLD."OrganizationId"
                            AND NEW."RecordedStarts" >= OLD."RecordedStarts"
                            AND (OLD."MaximumStarts" IS NULL OR NEW."MaximumStarts" IS NOT NULL)
                        THEN RETURN NEW; END IF;
                        RAISE EXCEPTION 'Preserve action start accounting and configured limits'
                            USING ERRCODE = '23514', CONSTRAINT = 'MemberActionCapacityHistory';
                    END
                    $preserve$;
                    CREATE TRIGGER preserve_member_action_capacity BEFORE UPDATE OR DELETE ON "MemberActionStartCapacity"
                        FOR EACH ROW EXECUTE FUNCTION preserve_member_action_capacity();
                    CREATE TRIGGER preserve_all_member_action_capacity BEFORE TRUNCATE ON "MemberActionStartCapacity"
                        FOR EACH STATEMENT EXECUTE FUNCTION preserve_member_action_capacity();
                END
                $capacity$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Only derived totals can be rebuilt. Never silently remove a configured
            // ceiling, even a zero ceiling on an organization without any starts.
            migrationBuilder.Sql("""
                DO $rollback$
                BEGIN
                    LOCK TABLE "MemberActionStarts", "MemberActionStartCapacity" IN ACCESS EXCLUSIVE MODE;
                    IF current_setting('transaction_isolation') <> 'read committed'
                        OR EXISTS (SELECT FROM "MemberActionStartCapacity" WHERE "MaximumStarts" IS NOT NULL) THEN
                        RAISE EXCEPTION 'Preserve configured action start capacity before rollback'
                            USING ERRCODE = '23514', CONSTRAINT = 'MemberActionCapacityHistory';
                    END IF;
                    DROP TRIGGER reserve_member_action_capacity ON "MemberActionStarts";
                    DROP FUNCTION reserve_member_action_capacity();
                    DROP VIEW "MemberActionStartTotals";
                    DROP TABLE "MemberActionStartCapacity";
                    DROP FUNCTION preserve_member_action_capacity();
                END
                $rollback$;
                """);
        }
    }
}
