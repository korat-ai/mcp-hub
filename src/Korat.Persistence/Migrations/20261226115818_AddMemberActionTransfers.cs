using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberActionTransfers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropPrimaryKey(
                name: "PK_MemberActionOutputs",
                table: "MemberActionOutputs");

            migrationBuilder.AddColumn<Guid>(
                name: "ActionClaimId",
                table: "MemberTransferAttempts",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ActionFinishId",
                table: "MemberTransferAttempts",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ActionId",
                table: "MemberTransferAttempts",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PublicationId",
                table: "MemberTransferAttempts",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReplyDigest",
                table: "MemberTransferAttempts",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SourceReservationId",
                table: "MemberTransferAttempts",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Stage",
                table: "MemberActionOutputs",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "local");

            migrationBuilder.AddPrimaryKey(
                name: "PK_MemberActionOutputs",
                table: "MemberActionOutputs",
                columns: new[] { "AttemptId", "Stage" });

            migrationBuilder.CreateIndex(
                name: "IX_MemberTransferAttempts_ActionClaimId",
                table: "MemberTransferAttempts",
                column: "ActionClaimId",
                unique: true,
                filter: "\"ActionClaimId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_MemberTransferAttempts_ActionFinishId",
                table: "MemberTransferAttempts",
                column: "ActionFinishId",
                unique: true,
                filter: "\"ActionFinishId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_MemberTransferAttempts_ActionId",
                table: "MemberTransferAttempts",
                column: "ActionId",
                unique: true,
                filter: "\"ActionId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_MemberActionOutputs_Initial",
                table: "MemberActionOutputs",
                column: "AttemptId",
                unique: true,
                filter: "\"Stage\" IN ('local', 'publication')");

            migrationBuilder.AddCheckConstraint(
                name: "MemberActionOutputStage",
                table: "MemberActionOutputs",
                sql: "\"Stage\" IN ('local', 'publication', 'receiver')");

            // Keep the existing output and transfer guards. They still enforce
            // started parents, registration/drain locks, monotone progress and
            // the exact #85 count, including ON CONFLICT DO NOTHING.
            migrationBuilder.Sql("""
                CREATE FUNCTION check_member_action_transfer() RETURNS trigger
                LANGUAGE plpgsql AS $transfer$
                DECLARE
                    receiver_state text;
                BEGIN
                    IF NEW."ActionId" IS NULL THEN
                        IF (TG_OP = 'INSERT' OR OLD."ActionId" IS NULL)
                            AND NEW."SourceReservationId" IS NULL AND NEW."PublicationId" IS NULL
                            AND NEW."ReplyDigest" IS NULL AND NEW."ActionClaimId" IS NULL
                            AND NEW."ActionFinishId" IS NULL THEN RETURN NEW; END IF;
                    ELSIF TG_OP = 'INSERT' THEN
                        IF NEW."AttemptId" <> NEW."ActionId"
                            AND NEW."AttemptId" <> NEW."SourceReservationId"
                            AND NEW."AttemptId" <> NEW."PublicationId"
                            AND NEW."ActionClaimId" IS NULL AND NEW."ActionFinishId" IS NULL
                            AND NEW."SourceReservationId" <> NEW."PublicationId" AND EXISTS (
                            SELECT FROM "MemberActionStarts" s
                            JOIN "MemberHttpExecutions" e ON e."SessionId" = s."SessionId"
                                AND e."ExecutionId" = s."ExecutionId"
                            JOIN "MemberHandleIntents" h ON h."Handle" = e."Handle"
                                AND h."ActivationId" = s."ActivationId" AND h."GrantId" = s."GrantId"
                                AND h."ActivationVersion" = s."ActivationVersion"
                            JOIN "MemberBackendIntents" b ON b."SessionId" = s."SessionId" AND b."Handle" = h."Handle"
                                AND b."ExecutionBinding" = e."ExecutionBinding" AND b."Transport" = e."Transport"
                                AND b."DefinitionDigest" = e."DefinitionDigest"
                            JOIN "MemberConsumerRegistrations" i ON i."Handle" = e."Handle"
                                AND i."ConsumerId" = e."ConsumerId"
                            JOIN "MemberActionOutputs" p ON p."AttemptId" = s."AttemptId"
                            WHERE s."AttemptId" = NEW."ActionId" AND s."ReservationId" = NEW."SourceReservationId"
                                AND s."State" = 'started' AND s."SessionId" = NEW."SessionId"
                                AND i."Handle" = NEW."Handle" AND i."ReceiverId" = NEW."ReceiverId"
                                AND p."Stage" = 'publication' AND p."State" = 'pending'
                                AND p."ReservationId" = NEW."PublicationId" AND p."Digest" = NEW."ReplyDigest"
                        ) THEN RETURN NEW; END IF;
                    ELSIF OLD."ActionId" = NEW."ActionId" AND OLD."SourceReservationId" = NEW."SourceReservationId"
                        AND OLD."PublicationId" = NEW."PublicationId" AND OLD."ReplyDigest" = NEW."ReplyDigest" THEN
                        IF OLD."ClaimedAt" IS NULL AND NEW."ClaimedAt" IS NOT NULL
                            AND NEW."ActionClaimId" <> '00000000-0000-0000-0000-000000000000'
                            AND NEW."ActionFinishId" IS NULL AND EXISTS (
                            SELECT FROM "MemberActionOutputs" p WHERE p."AttemptId" = NEW."ActionId"
                                AND p."Stage" = 'publication' AND p."State" IN ('invoked', 'returned')
                        ) THEN RETURN NEW; END IF;

                        IF NEW."FinishedAt" IS NOT NULL
                            AND NEW."ActionClaimId" IS NOT DISTINCT FROM OLD."ActionClaimId"
                            AND NEW."ActionFinishId" <> '00000000-0000-0000-0000-000000000000' THEN
                            IF OLD."ClaimedAt" IS NULL THEN
                                IF NEW."Withheld" AND EXISTS (
                                    SELECT FROM "MemberActionOutputs" p WHERE p."AttemptId" = NEW."ActionId"
                                        AND p."Stage" = 'publication' AND p."State" = 'skipped'
                                ) THEN RETURN NEW; END IF;
                            ELSE
                                -- A receiver INSERT locks this transfer. A transaction
                                -- snapshot from before that wait could miss the row.
                                SELECT r."State" INTO receiver_state FROM "MemberActionOutputs" r
                                    WHERE r."AttemptId" = NEW."ActionId" AND r."Stage" = 'receiver';
                                IF receiver_state = 'returned' OR (NEW."Withheld" AND (
                                    receiver_state = 'skipped' OR (receiver_state IS NULL
                                        AND current_setting('transaction_isolation') = 'read committed')
                                )) THEN RETURN NEW; END IF;
                            END IF;
                        END IF;
                    END IF;
                    RAISE EXCEPTION 'Invalid action transfer transition'
                        USING ERRCODE = '23514', CONSTRAINT = 'MemberActionTransferTransition';
                END
                $transfer$;
                CREATE TRIGGER check_member_action_transfer
                    AFTER INSERT OR UPDATE ON "MemberTransferAttempts"
                    FOR EACH ROW EXECUTE FUNCTION check_member_action_transfer();

                -- Reserve the publication first. Its transfer must be present at
                -- commit, even when the INSERT of the transfer lost a conflict.
                CREATE FUNCTION require_member_action_transfer() RETURNS trigger
                LANGUAGE plpgsql AS $publication$
                BEGIN
                    IF NOT EXISTS (
                        SELECT FROM "MemberTransferAttempts" t
                        WHERE t."ActionId" = NEW."AttemptId" AND t."PublicationId" = NEW."ReservationId"
                    ) THEN
                        RAISE EXCEPTION 'Missing action transfer'
                            USING ERRCODE = '23514', CONSTRAINT = 'MemberActionPublicationTransfer';
                    END IF;
                    RETURN NEW;
                END
                $publication$;
                CREATE CONSTRAINT TRIGGER require_member_action_transfer
                    AFTER INSERT ON "MemberActionOutputs" DEFERRABLE INITIALLY DEFERRED
                    FOR EACH ROW WHEN (NEW."Stage" = 'publication')
                    EXECUTE FUNCTION require_member_action_transfer();

                CREATE FUNCTION check_member_action_receiver() RETURNS trigger
                LANGUAGE plpgsql AS $receiver$
                BEGIN
                    -- Serialize against pre-receiver withholding. A valid claim
                    -- already pins the immutable publication, start and digest.
                    PERFORM FROM "MemberTransferAttempts" t
                        WHERE t."ActionId" = NEW."AttemptId" AND t."ReplyDigest" = NEW."Digest"
                            AND t."SourceReservationId" <> NEW."ReservationId"
                            AND t."ActionClaimId" IS NOT NULL AND t."FinishedAt" IS NULL
                        FOR UPDATE;
                    IF FOUND THEN RETURN NEW; END IF;
                    RAISE EXCEPTION 'Receiver requires a claimed action transfer'
                        USING ERRCODE = '23514', CONSTRAINT = 'MemberActionReceiverTransfer';
                END
                $receiver$;
                CREATE TRIGGER check_member_action_receiver
                    AFTER INSERT ON "MemberActionOutputs" FOR EACH ROW WHEN (NEW."Stage" = 'receiver')
                    EXECUTE FUNCTION check_member_action_receiver();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "MemberActionOutputs", "MemberTransferAttempts" IN ACCESS EXCLUSIVE MODE;
                DO $rollback$
                BEGIN
                    IF current_setting('transaction_isolation') <> 'read committed'
                        OR EXISTS (SELECT FROM "MemberActionOutputs" WHERE "Stage" <> 'local')
                        OR EXISTS (SELECT FROM "MemberTransferAttempts" WHERE "ActionId" IS NOT NULL) THEN
                        RAISE EXCEPTION 'Preserve action transfer history before rollback'
                            USING ERRCODE = '23514', CONSTRAINT = 'MemberActionTransferHistory';
                    END IF;
                END
                $rollback$;
                DROP TRIGGER check_member_action_receiver ON "MemberActionOutputs";
                DROP FUNCTION check_member_action_receiver();
                DROP TRIGGER require_member_action_transfer ON "MemberActionOutputs";
                DROP FUNCTION require_member_action_transfer();
                DROP TRIGGER check_member_action_transfer ON "MemberTransferAttempts";
                DROP FUNCTION check_member_action_transfer();
                """);

            migrationBuilder.DropIndex(
                name: "IX_MemberTransferAttempts_ActionClaimId",
                table: "MemberTransferAttempts");

            migrationBuilder.DropIndex(
                name: "IX_MemberTransferAttempts_ActionFinishId",
                table: "MemberTransferAttempts");

            migrationBuilder.DropIndex(
                name: "IX_MemberTransferAttempts_ActionId",
                table: "MemberTransferAttempts");

            migrationBuilder.DropPrimaryKey(
                name: "PK_MemberActionOutputs",
                table: "MemberActionOutputs");

            migrationBuilder.DropIndex(
                name: "IX_MemberActionOutputs_Initial",
                table: "MemberActionOutputs");

            migrationBuilder.DropCheckConstraint(
                name: "MemberActionOutputStage",
                table: "MemberActionOutputs");

            migrationBuilder.DropColumn(
                name: "ActionClaimId",
                table: "MemberTransferAttempts");

            migrationBuilder.DropColumn(
                name: "ActionFinishId",
                table: "MemberTransferAttempts");

            migrationBuilder.DropColumn(
                name: "ActionId",
                table: "MemberTransferAttempts");

            migrationBuilder.DropColumn(
                name: "PublicationId",
                table: "MemberTransferAttempts");

            migrationBuilder.DropColumn(
                name: "ReplyDigest",
                table: "MemberTransferAttempts");

            migrationBuilder.DropColumn(
                name: "SourceReservationId",
                table: "MemberTransferAttempts");

            migrationBuilder.DropColumn(
                name: "Stage",
                table: "MemberActionOutputs");

            migrationBuilder.AddPrimaryKey(
                name: "PK_MemberActionOutputs",
                table: "MemberActionOutputs",
                column: "AttemptId");
        }
    }
}
