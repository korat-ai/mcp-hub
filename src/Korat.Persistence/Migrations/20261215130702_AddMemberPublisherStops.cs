using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberPublisherStops : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MemberPublisherStops",
                columns: table => new
                {
                    SessionId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    SpaceId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ServerId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PublisherNodeId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Epoch = table.Column<Guid>(type: "uuid", nullable: false),
                    LeaseId = table.Column<Guid>(type: "uuid", nullable: false),
                    Handle = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ConsumerId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    GrantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ActivationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActivationVersion = table.Column<Guid>(type: "uuid", nullable: false),
                    ExecutionBinding = table.Column<Guid>(type: "uuid", nullable: false),
                    DefinitionDigest = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ReservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConfirmedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberPublisherStops", x => x.SessionId);
                    table.CheckConstraint("MemberPublisherStopIdentity", "\"Epoch\" <> '00000000-0000-0000-0000-000000000000'\nAND \"LeaseId\" <> '00000000-0000-0000-0000-000000000000'\nAND \"PublisherNodeId\" COLLATE \"C\" ~ '^[0-9a-fA-F]{32}$'\nAND btrim(\"SpaceId\") <> '' AND btrim(\"ServerId\") <> ''\nAND (\"ConfirmedAt\" IS NULL OR \"ConfirmedAt\" >= \"ReservedAt\")");
                    table.ForeignKey(
                        name: "FK_MemberPublisherStops_MemberSessionReceipts_SessionId",
                        column: x => x.SessionId,
                        principalTable: "MemberSessionReceipts",
                        principalColumn: "SessionId",
                        onDelete: ReferentialAction.Restrict);
                });

            // No deletion, rebinding or replacement of a terminal outcome.
            // Compare the entire row so future fields are immutable by default.
            migrationBuilder.Sql("""
                CREATE FUNCTION preserve_member_publisher_stop() RETURNS trigger
                LANGUAGE plpgsql AS $guard$
                BEGIN
                    IF TG_OP = 'INSERT' AND NEW."ConfirmedAt" IS NULL THEN
                        RETURN NEW;
                    ELSIF TG_OP = 'UPDATE' AND OLD."ConfirmedAt" IS NULL AND NEW."ConfirmedAt" IS NOT NULL
                        AND (to_jsonb(NEW) - 'ConfirmedAt') = (to_jsonb(OLD) - 'ConfirmedAt') THEN
                        RETURN NEW;
                    END IF;
                    RAISE EXCEPTION 'Member publisher stops can only be confirmed once'
                        USING ERRCODE = '23514', CONSTRAINT = 'MemberPublisherStopMonotone';
                END
                $guard$;
                CREATE TRIGGER preserve_member_publisher_stop_binding
                    BEFORE INSERT OR UPDATE ON "MemberPublisherStops"
                    FOR EACH ROW EXECUTE FUNCTION preserve_member_publisher_stop();
                CREATE TRIGGER preserve_member_publisher_stop_history
                    BEFORE DELETE OR TRUNCATE ON "MemberPublisherStops"
                    FOR EACH STATEMENT EXECUTE FUNCTION preserve_member_publisher_stop();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "MemberPublisherStops" IN ACCESS EXCLUSIVE MODE;
                DO $rollback$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "MemberPublisherStops") THEN
                        RAISE EXCEPTION 'Preserve member publisher stops before rollback';
                    END IF;
                END
                $rollback$;
                """);
            migrationBuilder.DropTable(
                name: "MemberPublisherStops");
            migrationBuilder.Sql("DROP FUNCTION preserve_member_publisher_stop();");
        }
    }
}
