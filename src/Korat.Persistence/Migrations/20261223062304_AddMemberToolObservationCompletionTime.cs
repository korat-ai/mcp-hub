using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberToolObservationCompletionTime : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastCompletedAt",
                table: "MemberToolObservations",
                type: "timestamp with time zone",
                nullable: true);

            // Both writer versions complete an attempt by updating its pending row.
            // Existing snapshots have no trustworthy completion time to backfill.
            migrationBuilder.Sql("""
                CREATE FUNCTION record_member_tool_completion() RETURNS trigger
                LANGUAGE plpgsql AS $completion$
                BEGIN
                    IF TG_OP = 'INSERT' THEN
                        NEW."LastCompletedAt" := NULL;
                    ELSIF NEW."ActivationId" IS DISTINCT FROM OLD."ActivationId"
                        OR NEW."ActivationVersion" IS DISTINCT FROM OLD."ActivationVersion"
                        OR NEW."GrantId" IS DISTINCT FROM OLD."GrantId"
                        OR NEW."OrganizationId" IS DISTINCT FROM OLD."OrganizationId"
                        OR NEW."SpaceId" IS DISTINCT FROM OLD."SpaceId"
                        OR NEW."ServerId" IS DISTINCT FROM OLD."ServerId"
                        OR NEW."ConsumerId" IS DISTINCT FROM OLD."ConsumerId"
                        OR NEW."SourceRevision" IS DISTINCT FROM OLD."SourceRevision"
                        OR NEW."ExecutionBinding" IS DISTINCT FROM OLD."ExecutionBinding"
                        OR NEW."Stamp" IS DISTINCT FROM OLD."Stamp" THEN
                        NEW."LastCompletedAt" := NULL;
                    ELSIF NEW."Status" = 'current' AND (
                        OLD."Status" NOT IN ('pending', 'current')
                        OR NEW."Revision" IS DISTINCT FROM OLD."Revision"
                        OR NEW."SessionId" IS DISTINCT FROM OLD."SessionId"
                        OR NEW."ObserverId" IS DISTINCT FROM OLD."ObserverId"
                        OR NEW."StreamId" IS DISTINCT FROM OLD."StreamId") THEN
                        NEW."LastCompletedAt" := NULL;
                    ELSIF OLD."Status" = 'pending' AND NEW."Status" = 'current' THEN
                        -- Row acceptance, even for identical definitions. Rollback undoes this write.
                        NEW."LastCompletedAt" := clock_timestamp();
                    ELSIF NEW."SnapshotId" IS DISTINCT FROM OLD."SnapshotId" THEN
                        NEW."LastCompletedAt" := NULL;
                    ELSE
                        -- Retries and invalidations retain the previous snapshot and its time.
                        NEW."LastCompletedAt" := OLD."LastCompletedAt";
                    END IF;
                    RETURN NEW;
                END
                $completion$;
                CREATE TRIGGER record_member_tool_completion
                    BEFORE INSERT OR UPDATE ON "MemberToolObservations"
                    FOR EACH ROW EXECUTE FUNCTION record_member_tool_completion();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER record_member_tool_completion ON "MemberToolObservations";
                DROP FUNCTION record_member_tool_completion();
                """);

            migrationBuilder.DropColumn(
                name: "LastCompletedAt",
                table: "MemberToolObservations");
        }
    }
}
