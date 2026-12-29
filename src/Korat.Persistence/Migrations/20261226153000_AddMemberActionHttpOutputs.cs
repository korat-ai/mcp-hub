using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberActionHttpOutputs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "MemberActionOutputStage",
                table: "MemberActionOutputs");

            migrationBuilder.AddCheckConstraint(
                name: "MemberActionOutputStage",
                table: "MemberActionOutputs",
                sql: "\"Stage\" IN ('local', 'publication', 'receiver', 'http')");

            // Keep the started-parent, immutable identity, transition and unique reservation guards.
            // EF may insert the two reservations in either order. The previous digest covers the
            // source frame, while the HTTP digest covers the transformed response and client ID.
            migrationBuilder.Sql("""
                CREATE FUNCTION require_member_action_http_write() RETURNS trigger
                LANGUAGE plpgsql AS $http$
                BEGIN
                    PERFORM FROM "MemberActionStarts" s
                    JOIN "MemberHttpExecutions" e ON e."SessionId" = s."SessionId"
                        AND e."ExecutionId" = s."ExecutionId"
                    JOIN "MemberBackendIntents" b ON b."SessionId" = s."SessionId" AND b."Handle" = e."Handle"
                        AND b."ExecutionBinding" = e."ExecutionBinding" AND b."Transport" = e."Transport"
                        AND b."DefinitionDigest" = e."DefinitionDigest"
                    JOIN "MemberResponseWrites" w ON w."Handle" = b."Handle" AND w."AttemptId" = NEW."ReservationId"
                        AND w."ActivationId" = s."ActivationId" AND w."ActivationVersion" = s."ActivationVersion"
                        AND w."GrantId" = s."GrantId" AND w."ConsumerId" = e."ConsumerId"
                        AND w."ReservedAt" = NEW."ReservedAt" AND w."ConfirmedAt" IS NULL
                    JOIN "MemberActionOutputs" r ON r."AttemptId" = s."AttemptId"
                        AND r."Stage" IN ('local', 'receiver') AND r."State" IN ('invoked', 'returned')
                    WHERE s."AttemptId" = NEW."AttemptId" AND s."State" = 'started'
                        AND NEW."ReservationId" <> s."AttemptId" AND NEW."ReservationId" <> s."ReservationId"
                    FOR UPDATE OF w;
                    IF FOUND THEN RETURN NEW; END IF;
                    RAISE EXCEPTION 'HTTP output requires the original action and response reservation'
                        USING ERRCODE = '23514', CONSTRAINT = 'MemberActionHttpWrite';
                END
                $http$;
                CREATE CONSTRAINT TRIGGER require_member_action_http_write
                    AFTER INSERT ON "MemberActionOutputs" DEFERRABLE INITIALLY DEFERRED
                    FOR EACH ROW WHEN (NEW."Stage" = 'http')
                    EXECUTE FUNCTION require_member_action_http_write();

                -- A response attempt ID is unique only within its handle. Consult the indexed
                -- reservation and the immutable session handle before restricting a confirmation.
                CREATE FUNCTION check_member_action_http_return() RETURNS trigger
                LANGUAGE plpgsql AS $confirmation$
                BEGIN
                    IF EXISTS (
                        SELECT FROM "MemberActionOutputs" o
                        JOIN "MemberActionStarts" s ON s."AttemptId" = o."AttemptId"
                        JOIN "MemberBackendIntents" b ON b."SessionId" = s."SessionId"
                        WHERE o."ReservationId" = NEW."AttemptId" AND o."Stage" = 'http'
                            AND b."Handle" = NEW."Handle" AND o."State" <> 'returned'
                    ) THEN
                        RAISE EXCEPTION 'HTTP confirmation requires an observed return'
                            USING ERRCODE = '23514', CONSTRAINT = 'MemberActionHttpReturn';
                    END IF;
                    RETURN NEW;
                END
                $confirmation$;
                CREATE TRIGGER check_member_action_http_return
                    AFTER UPDATE OF "ConfirmedAt" ON "MemberResponseWrites"
                    FOR EACH ROW WHEN (NEW."ConfirmedAt" IS NOT NULL)
                    EXECUTE FUNCTION check_member_action_http_return();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "MemberActionOutputs", "MemberResponseWrites" IN ACCESS EXCLUSIVE MODE;
                DO $rollback$
                BEGIN
                    IF current_setting('transaction_isolation') <> 'read committed'
                        OR EXISTS (SELECT FROM "MemberActionOutputs" WHERE "Stage" = 'http') THEN
                        RAISE EXCEPTION 'Preserve HTTP action history before rollback'
                            USING ERRCODE = '23514', CONSTRAINT = 'MemberActionHttpHistory';
                    END IF;
                END
                $rollback$;
                DROP TRIGGER check_member_action_http_return ON "MemberResponseWrites";
                DROP FUNCTION check_member_action_http_return();
                DROP TRIGGER require_member_action_http_write ON "MemberActionOutputs";
                DROP FUNCTION require_member_action_http_write();
                """);

            migrationBuilder.DropCheckConstraint(
                name: "MemberActionOutputStage",
                table: "MemberActionOutputs");

            migrationBuilder.AddCheckConstraint(
                name: "MemberActionOutputStage",
                table: "MemberActionOutputs",
                sql: "\"Stage\" IN ('local', 'publication', 'receiver')");
        }
    }
}
