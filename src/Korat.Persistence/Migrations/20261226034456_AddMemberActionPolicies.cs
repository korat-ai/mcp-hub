using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberActionPolicies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MemberActionDecisionReceipts",
                columns: table => new
                {
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                    OperationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActivationId = table.Column<Guid>(type: "uuid", nullable: false),
                    GrantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PreviousRevision = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<Guid>(type: "uuid", nullable: false),
                    RecordedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberActionDecisionReceipts", x => new { x.OrganizationId, x.OwnerId, x.OperationId });
                    table.CheckConstraint("MemberActionReceiptIdentity", "\"OperationId\" <> '00000000-0000-0000-0000-000000000000'\nAND \"Fingerprint\" COLLATE \"C\" ~ '^[0-9A-F]{64}$'\nAND \"Revision\" <> \"PreviousRevision\" AND isfinite(\"RecordedAt\")");
                    table.ForeignKey(
                        name: "FK_MemberActionDecisionReceipts_MemberActivations_ActivationId~",
                        columns: x => new { x.ActivationId, x.GrantId },
                        principalTable: "MemberActivations",
                        principalColumns: new[] { "Id", "GrantId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "MemberActionPolicies",
                columns: table => new
                {
                    ActivationId = table.Column<Guid>(type: "uuid", nullable: false),
                    GrantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ActivationVersion = table.Column<Guid>(type: "uuid", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    AccountId = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    ConsumerId = table.Column<string>(type: "text", nullable: false),
                    SpaceId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ServerId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PublicationId = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceRevision = table.Column<Guid>(type: "uuid", nullable: false),
                    ExecutionBinding = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<Guid>(type: "uuid", nullable: false),
                    FormatVersion = table.Column<int>(type: "integer", nullable: false),
                    Mode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Stamp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Rules = table.Column<byte[]>(type: "bytea", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberActionPolicies", x => x.ActivationId);
                    table.CheckConstraint("MemberActionPolicyState", "\"FormatVersion\" = 1 AND \"Revision\" <> '00000000-0000-0000-0000-000000000000'\nAND (\"Stamp\" IS NULL OR \"Stamp\" COLLATE \"C\" ~ '^[0-9A-F]{64}$')\nAND ((\"Mode\" = 'serviceWide' AND \"Rules\" IS NULL)\n    OR (\"Mode\" = 'restricted' AND \"Stamp\" IS NOT NULL\n        AND \"Rules\" IS NOT NULL AND octet_length(\"Rules\") BETWEEN 4 AND 8588612))");
                    table.ForeignKey(
                        name: "FK_MemberActionPolicies_MemberActivations_ActivationId_GrantId",
                        columns: x => new { x.ActivationId, x.GrantId },
                        principalTable: "MemberActivations",
                        principalColumns: new[] { "Id", "GrantId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MemberActionDecisionReceipts_ActivationId_GrantId",
                table: "MemberActionDecisionReceipts",
                columns: new[] { "ActivationId", "GrantId" });

            migrationBuilder.CreateIndex(
                name: "IX_MemberActionDecisionReceipts_PreviousRevision",
                table: "MemberActionDecisionReceipts",
                column: "PreviousRevision",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MemberActionDecisionReceipts_Revision",
                table: "MemberActionDecisionReceipts",
                column: "Revision",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MemberActionPolicies_ActivationId_GrantId",
                table: "MemberActionPolicies",
                columns: new[] { "ActivationId", "GrantId" });

            migrationBuilder.CreateIndex(
                name: "IX_MemberActionPolicies_Revision",
                table: "MemberActionPolicies",
                column: "Revision",
                unique: true);

            // Both generations of writer insert Grants after MemberActivations. Serialize
            // issuance with the backfill, then take a fresh snapshot after any lock wait.
            const string initialize = """
                INSERT INTO "MemberActionPolicies" (
                    "ActivationId", "GrantId", "ActivationVersion", "OrganizationId", "AccountId",
                    "OwnerId", "ClientId", "ConsumerId", "SpaceId", "ServerId", "PublicationId",
                    "SourceRevision", "ExecutionBinding", "Revision", "FormatVersion", "Mode")
                SELECT a."Id", a."GrantId", a."Version", r."OrganizationId", a."AccountId",
                    r."OwnerId", r."ClientId", g."AgentClientId", r."SpaceId", r."ServerId", r."PublicationId",
                    r."SourceRevision", r."ExecutionBinding", gen_random_uuid(), 1, 'serviceWide'
                FROM "Grants" g
                JOIN "MemberActivations" a ON a."Id" = g."MemberActivationId" AND a."GrantId" = g."Id"
                JOIN "MemberServiceRequests" r ON r."Id" = a."RequestId"
                WHERE g."MemberActivationId" IS NOT NULL
                """;
            migrationBuilder.Sql($$"""
                LOCK TABLE "Grants" IN SHARE ROW EXCLUSIVE MODE;
                DO $backfill$
                BEGIN
                    IF current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'Member policy migration requires read committed isolation';
                    END IF;
                    {{initialize}};
                    IF (SELECT count(*) FROM "MemberActionPolicies") <> (SELECT count(*) FROM "MemberActivations")
                        OR (SELECT count(*) FROM "MemberActionPolicies") <>
                            (SELECT count(*) FROM "Grants" WHERE "MemberActivationId" IS NOT NULL) THEN
                        RAISE EXCEPTION 'Incomplete member grant coverage';
                    END IF;
                END
                $backfill$;

                CREATE FUNCTION initialize_member_action_policy() RETURNS trigger
                LANGUAGE plpgsql AS $issue$
                BEGIN
                    {{initialize}} AND g."Id" = NEW."Id";
                    IF NOT FOUND THEN
                        RAISE EXCEPTION 'Missing member grant scope'
                            USING ERRCODE = '23514', CONSTRAINT = 'MemberActionPolicyScope';
                    END IF;
                    RETURN NEW;
                END
                $issue$;
                CREATE TRIGGER initialize_member_action_policy
                    AFTER INSERT ON "Grants" FOR EACH ROW WHEN (NEW."MemberActivationId" IS NOT NULL)
                    EXECUTE FUNCTION initialize_member_action_policy();

                CREATE FUNCTION preserve_member_action_history() RETURNS trigger
                LANGUAGE plpgsql AS $history$
                BEGIN
                    RAISE EXCEPTION 'Member action scope and decision history are immutable'
                        USING ERRCODE = '23514', CONSTRAINT = 'MemberActionImmutable';
                END
                $history$;
                CREATE TRIGGER preserve_member_action_policy
                    BEFORE DELETE OR TRUNCATE OR UPDATE OF "ActivationId", "GrantId", "ActivationVersion",
                        "OrganizationId", "AccountId", "OwnerId", "ClientId", "ConsumerId", "SpaceId",
                        "ServerId", "PublicationId", "SourceRevision", "ExecutionBinding"
                    ON "MemberActionPolicies" FOR EACH STATEMENT EXECUTE FUNCTION preserve_member_action_history();
                CREATE TRIGGER preserve_member_action_receipt
                    BEFORE UPDATE OR DELETE OR TRUNCATE ON "MemberActionDecisionReceipts"
                    FOR EACH STATEMENT EXECUTE FUNCTION preserve_member_action_history();

                -- EF may write the receipt or the policy first. At commit require exactly
                -- one matching transition, including the first (otherwise unrecorded) UUID.
                CREATE FUNCTION check_member_action_decision() RETURNS trigger
                LANGUAGE plpgsql AS $decision$
                BEGIN
                    IF TG_OP = 'UPDATE' THEN
                        IF NEW."Stamp" IS NOT NULL AND EXISTS (
                            SELECT FROM "MemberActionDecisionReceipts" d
                            WHERE d."Revision" = NEW."Revision" AND d."PreviousRevision" = OLD."Revision"
                              AND d."ActivationId" = NEW."ActivationId" AND d."GrantId" = NEW."GrantId"
                              AND d."OrganizationId" = NEW."OrganizationId" AND d."OwnerId" = NEW."OwnerId"
                        ) AND NOT EXISTS (
                            SELECT FROM "MemberActionDecisionReceipts" WHERE "PreviousRevision" = NEW."Revision"
                        ) THEN RETURN NEW; END IF;
                    ELSIF EXISTS (
                        SELECT FROM "MemberActionPolicies" p
                        WHERE p."ActivationId" = NEW."ActivationId" AND p."GrantId" = NEW."GrantId"
                          AND p."OrganizationId" = NEW."OrganizationId" AND p."OwnerId" = NEW."OwnerId"
                          AND p."Revision" = NEW."Revision" AND p."Stamp" IS NOT NULL
                    ) THEN RETURN NEW; END IF;
                    RAISE EXCEPTION 'Member action decision and receipt must advance together'
                        USING ERRCODE = '23514', CONSTRAINT = 'MemberActionDecisionTransition';
                END
                $decision$;
                CREATE CONSTRAINT TRIGGER check_member_action_policy_change
                    AFTER UPDATE ON "MemberActionPolicies" DEFERRABLE INITIALLY DEFERRED
                    FOR EACH ROW EXECUTE FUNCTION check_member_action_decision();
                CREATE CONSTRAINT TRIGGER check_member_action_receipt
                    AFTER INSERT ON "MemberActionDecisionReceipts" DEFERRABLE INITIALLY DEFERRED
                    FOR EACH ROW EXECUTE FUNCTION check_member_action_decision();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "Grants", "MemberActionPolicies", "MemberActionDecisionReceipts" IN ACCESS EXCLUSIVE MODE;
                DO $rollback$
                BEGIN
                    IF current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'Member policy rollback requires read committed isolation';
                    END IF;
                    IF EXISTS (SELECT FROM "MemberActionDecisionReceipts")
                        OR EXISTS (SELECT FROM "MemberActionPolicies" WHERE "Mode" <> 'serviceWide' OR "Stamp" IS NOT NULL)
                        OR EXISTS (
                            SELECT FROM "Grants" g WHERE g."MemberActivationId" IS NOT NULL
                              AND NOT EXISTS (SELECT FROM "MemberActionPolicies" p
                                  WHERE p."ActivationId" = g."MemberActivationId" AND p."GrantId" = g."Id")
                        ) THEN
                        RAISE EXCEPTION 'Preserve member action decisions before rollback';
                    END IF;
                END
                $rollback$;
                DROP TRIGGER initialize_member_action_policy ON "Grants";
                DROP FUNCTION initialize_member_action_policy();
                """);

            migrationBuilder.DropTable(
                name: "MemberActionDecisionReceipts");

            migrationBuilder.DropTable(
                name: "MemberActionPolicies");

            migrationBuilder.Sql("""
                DROP FUNCTION check_member_action_decision();
                DROP FUNCTION preserve_member_action_history();
                """);
        }
    }
}
