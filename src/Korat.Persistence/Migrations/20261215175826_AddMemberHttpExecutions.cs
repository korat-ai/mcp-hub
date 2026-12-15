using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberHttpExecutions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "HttpExecutionCount",
                table: "MemberSessionReceipts",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "MemberHttpExecutions",
                columns: table => new
                {
                    SessionId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ExecutionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConnectionId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Handle = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    AccountId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConsumerId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ActivationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActivationVersion = table.Column<Guid>(type: "uuid", nullable: false),
                    GrantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SpaceId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ServerId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Transport = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ExecutionBinding = table.Column<Guid>(type: "uuid", nullable: false),
                    DefinitionDigest = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ReservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConfirmedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberHttpExecutions", x => new { x.SessionId, x.ExecutionId });
                    table.CheckConstraint("MemberHttpExecutionIdentity", "\"ExecutionId\" <> '00000000-0000-0000-0000-000000000000'\nAND \"OrganizationId\" <> '00000000-0000-0000-0000-000000000000'\nAND \"AccountId\" <> '00000000-0000-0000-0000-000000000000'\nAND \"ActivationId\" <> '00000000-0000-0000-0000-000000000000'\nAND \"ActivationVersion\" <> '00000000-0000-0000-0000-000000000000'\nAND \"ExecutionBinding\" <> '00000000-0000-0000-0000-000000000000'\nAND \"Handle\" COLLATE \"C\" ~ '^[0-9A-F]{32}$' AND \"ConnectionId\" = 'cagg-' || \"Handle\"\nAND \"DefinitionDigest\" COLLATE \"C\" ~ '^[0-9a-f]{32}$' AND \"Transport\" = 'http_cloud'\nAND btrim(\"ConsumerId\") <> '' AND btrim(\"GrantId\") <> ''\nAND btrim(\"SpaceId\") <> '' AND btrim(\"ServerId\") <> ''\nAND (\"ConfirmedAt\" IS NULL OR \"ConfirmedAt\" >= \"ReservedAt\")");
                    table.ForeignKey(
                        name: "FK_MemberHttpExecutions_MemberSessionReceipts_SessionId",
                        column: x => x.SessionId,
                        principalTable: "MemberSessionReceipts",
                        principalColumn: "SessionId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "MemberHttpExecutionCount",
                table: "MemberSessionReceipts",
                sql: "\"HttpExecutionCount\" IS NULL OR \"HttpExecutionCount\" >= 0");

            migrationBuilder.Sql("""
                CREATE FUNCTION preserve_member_http_coverage() RETURNS trigger
                LANGUAGE plpgsql AS $coverage$
                BEGIN
                    -- A coordinated rollback may invalidate coverage. An old
                    -- or invalidated admission can never acquire it by update.
                    IF NEW."HttpExecutionCount" IS NULL THEN
                        RETURN NEW;
                    ELSIF TG_OP = 'INSERT' THEN
                        IF NOT NEW."Sealed" AND NEW."HttpExecutionCount" = 0 THEN RETURN NEW; END IF;
                    ELSIF NEW."HttpExecutionCount" = OLD."HttpExecutionCount"
                        OR (NOT OLD."Sealed" AND NOT NEW."Sealed"
                            AND NEW."HttpExecutionCount" = OLD."HttpExecutionCount" + 1) THEN
                        RETURN NEW;
                    END IF;
                    RAISE EXCEPTION 'Invalid HTTP execution coverage transition'
                        USING ERRCODE = '23514', CONSTRAINT = 'MemberHttpCoverageMonotone';
                END
                $coverage$;
                CREATE TRIGGER preserve_member_http_coverage
                    BEFORE INSERT OR UPDATE OF "HttpExecutionCount" ON "MemberSessionReceipts"
                    FOR EACH ROW EXECUTE FUNCTION preserve_member_http_coverage();

                CREATE FUNCTION preserve_member_http_execution() RETURNS trigger
                LANGUAGE plpgsql AS $execution$
                BEGIN
                    IF TG_OP = 'INSERT' AND NEW."ConfirmedAt" IS NULL THEN
                        PERFORM 1 FROM "MemberSessionReceipts"
                          WHERE "SessionId" = NEW."SessionId" AND NOT "Sealed"
                            AND "HttpExecutionCount" IS NOT NULL FOR UPDATE;
                        IF FOUND THEN RETURN NEW; END IF;
                    ELSIF TG_OP = 'UPDATE' AND OLD."ConfirmedAt" IS NULL AND NEW."ConfirmedAt" IS NOT NULL
                        AND (to_jsonb(NEW) - 'ConfirmedAt') = (to_jsonb(OLD) - 'ConfirmedAt') THEN
                        RETURN NEW;
                    END IF;
                    RAISE EXCEPTION 'HTTP execution history can only advance to its first confirmation'
                        USING ERRCODE = '23514', CONSTRAINT = 'MemberHttpExecutionMonotone';
                END
                $execution$;
                CREATE TRIGGER preserve_member_http_execution_binding
                    BEFORE INSERT OR UPDATE ON "MemberHttpExecutions"
                    FOR EACH ROW EXECUTE FUNCTION preserve_member_http_execution();
                CREATE TRIGGER preserve_member_http_execution_history
                    BEFORE DELETE OR TRUNCATE ON "MemberHttpExecutions"
                    FOR EACH STATEMENT EXECUTE FUNCTION preserve_member_http_execution();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "MemberSessionReceipts", "MemberHttpExecutions" IN ACCESS EXCLUSIVE MODE;
                DO $rollback$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "MemberHttpExecutions")
                        OR EXISTS (SELECT 1 FROM "MemberSessionReceipts" WHERE "HttpExecutionCount" IS NOT NULL) THEN
                        RAISE EXCEPTION 'Preserve HTTP execution history and coverage before rollback';
                    END IF;
                END
                $rollback$;
                DROP TRIGGER preserve_member_http_coverage ON "MemberSessionReceipts";
                DROP FUNCTION preserve_member_http_coverage();
                """);
            migrationBuilder.DropTable(
                name: "MemberHttpExecutions");
            migrationBuilder.Sql("DROP FUNCTION preserve_member_http_execution();");

            migrationBuilder.DropCheckConstraint(
                name: "MemberHttpExecutionCount",
                table: "MemberSessionReceipts");

            migrationBuilder.DropColumn(
                name: "HttpExecutionCount",
                table: "MemberSessionReceipts");
        }
    }
}
