using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberToolCaptureTimes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PreviousCapturedAt",
                table: "MemberToolObservations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "SnapshotCapturedAt",
                table: "MemberToolObservations",
                type: "timestamp with time zone",
                nullable: true);

            // PostgreSQL runs BEFORE ROW triggers in name order. record_member_tool_completion
            // has already checked the binding and attempt, and sampled the clock on acceptance.
            // An old completion timestamp cannot establish the age of either pre-upgrade slot.
            migrationBuilder.Sql("""
                CREATE FUNCTION record_member_tool_snapshot_times() RETURNS trigger
                LANGUAGE plpgsql AS $capture$
                BEGIN
                    NEW."SnapshotCapturedAt" := NULL;
                    NEW."PreviousCapturedAt" := NULL;
                    IF TG_OP = 'INSERT' OR NEW."LastCompletedAt" IS NULL THEN
                        RETURN NEW;
                    END IF;

                    -- Writers rotate the ID when replacing bytes. Do not detoast the lists.
                    IF NEW."PreviousId" = OLD."PreviousId" THEN
                        NEW."PreviousCapturedAt" := OLD."PreviousCapturedAt";
                    END IF;
                    IF NEW."SnapshotId" = OLD."SnapshotId" THEN
                        NEW."SnapshotCapturedAt" := OLD."SnapshotCapturedAt";
                    ELSIF OLD."Status" = 'pending' AND NEW."Status" = 'current'
                        AND NEW."SnapshotId" IS DISTINCT FROM OLD."PreviousId"
                        AND NEW."PreviousId" IS NOT DISTINCT FROM OLD."SnapshotId" THEN
                        -- Includes the first capture, with no preceding instance.
                        NEW."SnapshotCapturedAt" := NEW."LastCompletedAt";
                        NEW."PreviousCapturedAt" := OLD."SnapshotCapturedAt";
                    END IF;
                    RETURN NEW;
                END
                $capture$;
                CREATE TRIGGER record_member_tool_snapshot_times
                    BEFORE INSERT OR UPDATE ON "MemberToolObservations"
                    FOR EACH ROW EXECUTE FUNCTION record_member_tool_snapshot_times();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER record_member_tool_snapshot_times ON "MemberToolObservations";
                DROP FUNCTION record_member_tool_snapshot_times();
                """);

            migrationBuilder.DropColumn(
                name: "PreviousCapturedAt",
                table: "MemberToolObservations");

            migrationBuilder.DropColumn(
                name: "SnapshotCapturedAt",
                table: "MemberToolObservations");
        }
    }
}
