using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberActionEnrollment : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Keep this column out of the EF model so an ordinary writer can also
            // work against the previous schema. Existing owner choices are not an
            // enrollment signal, even when a compatible policy is restricted.
            migrationBuilder.Sql("""
                ALTER TABLE "MemberServiceRequests"
                    ADD COLUMN "ActionEnrollment" text NOT NULL DEFAULT 'compatible',
                    ADD CONSTRAINT "MemberActionEnrollmentState"
                        CHECK ("ActionEnrollment" IN ('compatible', 'restricted'));

                CREATE FUNCTION reject_member_action_enrollment_change() RETURNS trigger
                LANGUAGE plpgsql AS $immutable$
                BEGIN
                    RAISE EXCEPTION 'Member action enrollment and its approval are immutable'
                        USING ERRCODE = '23514', CONSTRAINT = 'MemberActionEnrollmentImmutable';
                END
                $immutable$;

                -- The approval version is pinned while approved. Withdrawal and
                -- expiry rotate the request version, never the consumed approval.
                CREATE TRIGGER preserve_member_action_enrollment
                    BEFORE UPDATE OF "ActionEnrollment", "Id", "Status", "Version" ON "MemberServiceRequests"
                    FOR EACH ROW WHEN (
                        (OLD."Status" <> 'pending' AND
                            (OLD."ActionEnrollment" <> NEW."ActionEnrollment" OR NEW."Status" = 'pending'))
                        OR (OLD."ActionEnrollment" = 'restricted' AND (
                            OLD."Id" <> NEW."Id"
                            OR (NEW."Status" = 'approved' AND OLD."Status" <> 'pending'
                                AND (OLD."Status" <> 'approved' OR OLD."Version" <> NEW."Version")))))
                    EXECUTE FUNCTION reject_member_action_enrollment_change();
                CREATE TRIGGER preserve_member_action_enrollment_history
                    BEFORE DELETE ON "MemberServiceRequests" FOR EACH ROW
                    WHEN (OLD."ActionEnrollment" = 'restricted')
                    EXECUTE FUNCTION reject_member_action_enrollment_change();
                -- Preserve the existing uniqueness error for a reused request.
                -- A move to an unused request must also roll back.
                CREATE TRIGGER preserve_member_action_approval
                    AFTER UPDATE OF "RequestId", "ApprovedVersion" ON "MemberActivations" FOR EACH ROW
                    WHEN (OLD."RequestId" <> NEW."RequestId" OR OLD."ApprovedVersion" <> NEW."ApprovedVersion")
                    EXECUTE FUNCTION reject_member_action_enrollment_change();

                -- Keep the original initializer and gate it on positive evidence.
                -- Lock just this request against a concurrent decision.
                CREATE FUNCTION compatible_member_action_approval(uuid, text) RETURNS boolean
                LANGUAGE sql AS $compatible$
                    SELECT r."ActionEnrollment" = 'compatible'
                    FROM "MemberActivations" a
                    JOIN "MemberServiceRequests" r ON r."Id" = a."RequestId"
                    WHERE a."Id" = $1 AND a."GrantId" = $2
                    FOR SHARE OF r
                $compatible$;
                DROP TRIGGER initialize_member_action_policy ON "Grants";
                CREATE TRIGGER initialize_member_action_policy
                    AFTER INSERT ON "Grants" FOR EACH ROW
                    WHEN (NEW."MemberActivationId" IS NOT NULL
                        AND compatible_member_action_approval(NEW."MemberActivationId", NEW."Id"))
                    EXECUTE FUNCTION initialize_member_action_policy();

                -- A receipt authorizes a policy transition, never a change to the
                -- approval's ceiling. Ordinary approvals retain reversible choices.
                CREATE FUNCTION prevent_member_action_widening() RETURNS trigger
                LANGUAGE plpgsql AS $widening$
                BEGIN
                    IF compatible_member_action_approval(NEW."ActivationId", NEW."GrantId") THEN
                        RETURN NEW;
                    END IF;
                    RAISE EXCEPTION 'Service-wide access requires a new compatible approval'
                        USING ERRCODE = '23514', CONSTRAINT = 'MemberActionEnrollmentWidening';
                END
                $widening$;
                CREATE TRIGGER prevent_member_action_widening
                    BEFORE UPDATE OF "Mode" ON "MemberActionPolicies" FOR EACH ROW
                    WHEN (NEW."Mode" = 'serviceWide')
                    EXECUTE FUNCTION prevent_member_action_widening();

                -- Run on the activation, including when a writer links an existing
                -- grant by UPDATE. The issuer supplies the verified stamp after
                -- saving both rows. The existing policy check enforces its format.
                CREATE FUNCTION check_member_action_enrollment() RETURNS trigger
                LANGUAGE plpgsql AS $issuance$
                DECLARE
                    approval "MemberServiceRequests"%ROWTYPE;
                BEGIN
                    SELECT * INTO approval FROM "MemberServiceRequests"
                    WHERE "Id" = NEW."RequestId" FOR SHARE;
                    IF approval."ActionEnrollment" = 'compatible' THEN RETURN NEW; END IF;
                    IF approval."ActionEnrollment" IS DISTINCT FROM 'restricted'
                        OR approval."Status" <> 'approved' OR approval."RegistrationInvalidatedAt" IS NOT NULL
                        OR approval."Version" <> NEW."ApprovedVersion"
                        OR approval."Version" = '00000000-0000-0000-0000-000000000000'
                        OR approval."Version" = approval."ReviewedVersion" THEN
                        RAISE EXCEPTION 'Missing exact member action approval'
                            USING ERRCODE = '23514', CONSTRAINT = 'MemberActionEnrollmentScope';
                    END IF;

                    IF NOT EXISTS (
                        SELECT FROM "MemberActivations" a
                        JOIN "Grants" g ON g."MemberActivationId" = a."Id" AND g."Id" = a."GrantId"
                        JOIN "MemberActionPolicies" p ON p."ActivationId" = a."Id" AND p."GrantId" = a."GrantId"
                        WHERE a."Id" = NEW."Id" AND a."GrantId" = NEW."GrantId" AND a."Version" = NEW."Version"
                          AND a."AccountId" = approval."EmployeeId" AND a."AssignmentId" = approval."AssignmentId"
                          AND a."MemberGeneration" = approval."MemberGeneration" AND a."RevokedAt" IS NULL
                          AND g."SpaceId" = approval."SpaceId" AND g."McpServerId" = approval."ServerId"
                          AND g."Status" = 'Active' AND g."RevokedAt" IS NULL
                          AND p."ActivationVersion" = a."Version" AND p."AccountId" = a."AccountId"
                          AND p."OrganizationId" = approval."OrganizationId" AND p."OwnerId" = approval."OwnerId"
                          AND p."ClientId" = approval."ClientId" AND p."ConsumerId" = g."AgentClientId"
                          AND p."SpaceId" = approval."SpaceId" AND p."ServerId" = approval."ServerId"
                          AND p."PublicationId" = approval."PublicationId"
                          AND p."SourceRevision" = approval."SourceRevision"
                          AND p."ExecutionBinding" = approval."ExecutionBinding"
                          AND p."FormatVersion" = 1 AND p."Mode" = 'restricted'
                          AND p."Stamp" IS NOT NULL AND p."Rules" = decode('00000000', 'hex')
                    ) OR EXISTS (
                        SELECT FROM "MemberActionDecisionReceipts" WHERE "ActivationId" = NEW."Id"
                    ) THEN
                        RAISE EXCEPTION 'Restricted member issuance requires an empty, scoped initial policy'
                            USING ERRCODE = '23514', CONSTRAINT = 'MemberActionEnrollmentInitial';
                    END IF;
                    RETURN NEW;
                END
                $issuance$;
                CREATE CONSTRAINT TRIGGER check_member_action_enrollment
                    AFTER INSERT ON "MemberActivations" DEFERRABLE INITIALLY DEFERRED
                    FOR EACH ROW EXECUTE FUNCTION check_member_action_enrollment();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Observe approvals committed during the lock wait, including those
            // already withdrawn or never activated. Leave all policy history intact.
            migrationBuilder.Sql("""
                LOCK TABLE "MemberServiceRequests", "MemberActivations", "Grants", "MemberActionPolicies"
                    IN ACCESS EXCLUSIVE MODE;
                DO $rollback$
                BEGIN
                    IF current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'Member action enrollment rollback requires read committed isolation';
                    END IF;
                    IF EXISTS (SELECT FROM "MemberServiceRequests" WHERE "ActionEnrollment" IS DISTINCT FROM 'compatible') THEN
                        RAISE EXCEPTION 'Preserve member action enrollment before rollback';
                    END IF;
                END
                $rollback$;

                DROP TRIGGER check_member_action_enrollment ON "MemberActivations";
                DROP FUNCTION check_member_action_enrollment();
                DROP TRIGGER prevent_member_action_widening ON "MemberActionPolicies";
                DROP FUNCTION prevent_member_action_widening();
                DROP TRIGGER initialize_member_action_policy ON "Grants";
                CREATE TRIGGER initialize_member_action_policy
                    AFTER INSERT ON "Grants" FOR EACH ROW WHEN (NEW."MemberActivationId" IS NOT NULL)
                    EXECUTE FUNCTION initialize_member_action_policy();
                DROP FUNCTION compatible_member_action_approval(uuid, text);
                DROP TRIGGER preserve_member_action_approval ON "MemberActivations";
                DROP TRIGGER preserve_member_action_enrollment_history ON "MemberServiceRequests";
                DROP TRIGGER preserve_member_action_enrollment ON "MemberServiceRequests";
                DROP FUNCTION reject_member_action_enrollment_change();
                ALTER TABLE "MemberServiceRequests" DROP COLUMN "ActionEnrollment";
                """);
        }
    }
}
