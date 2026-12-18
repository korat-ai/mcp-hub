using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberReceiverStops : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MemberReceiverStops",
                columns: table => new
                {
                    Handle = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ReceiverId = table.Column<Guid>(type: "uuid", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    BlockedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DrainedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberReceiverStops", x => x.Handle);
                    table.CheckConstraint("MemberReceiverStopState", "\"ReceiverId\" <> '00000000-0000-0000-0000-000000000000'\nAND (\"StartedAt\" IS NULL OR isfinite(\"StartedAt\"))\nAND (\"BlockedAt\" IS NULL OR (isfinite(\"BlockedAt\") AND \"StartedAt\" IS NULL))\nAND (\"DrainedAt\" IS NULL OR (isfinite(\"DrainedAt\") AND \"StartedAt\" IS NOT NULL AND \"DrainedAt\" >= \"StartedAt\"))");
                    table.ForeignKey(
                        name: "FK_MemberReceiverStops_MemberHandleIntents_Handle",
                        column: x => x.Handle,
                        principalTable: "MemberHandleIntents",
                        principalColumn: "Handle",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MemberReceiverStops_ReceiverId",
                table: "MemberReceiverStops",
                column: "ReceiverId",
                unique: true);

            // Like response coverage, the plan precedes its opening in the
            // serializable reservation. Never infer a plan for an old handle.
            migrationBuilder.Sql("""
                ALTER TABLE "MemberReceiverStops"
                    ALTER CONSTRAINT "FK_MemberReceiverStops_MemberHandleIntents_Handle"
                    DEFERRABLE INITIALLY DEFERRED;

                CREATE FUNCTION preserve_member_receiver_stop() RETURNS trigger
                LANGUAGE plpgsql AS $receiver$
                BEGIN
                    IF TG_OP = 'INSERT' THEN
                        -- At READ COMMITTED the deferred FK could see another writer's
                        -- opening that was invisible when the plan was inserted.
                        IF current_setting('transaction_isolation') <> 'serializable' THEN
                            RAISE EXCEPTION 'Receiver reservation requires a serializable opening'
                                USING ERRCODE = '23514', CONSTRAINT = 'MemberReceiverStopIsolation';
                        END IF;
                        IF NEW."StartedAt" IS NULL AND NEW."BlockedAt" IS NULL AND NEW."DrainedAt" IS NULL
                            AND NOT EXISTS (SELECT 1 FROM "MemberHandleIntents" WHERE "Handle" = NEW."Handle")
                        THEN RETURN NEW; END IF;
                    ELSIF TG_OP = 'UPDATE' AND NEW."Handle" = OLD."Handle" AND NEW."ReceiverId" = OLD."ReceiverId"
                        AND OLD."BlockedAt" IS NULL AND OLD."DrainedAt" IS NULL THEN
                        IF OLD."StartedAt" IS NULL AND NEW."DrainedAt" IS NULL AND EXISTS (
                            SELECT 1 FROM "MemberHandleIntents" h WHERE h."Handle" = NEW."Handle"
                                AND h."CreatedAt" <= COALESCE(NEW."StartedAt", NEW."BlockedAt")
                        ) THEN RETURN NEW; END IF;
                        IF OLD."StartedAt" IS NOT NULL AND NEW."StartedAt" = OLD."StartedAt"
                            AND NEW."DrainedAt" IS NOT NULL THEN RETURN NEW; END IF;
                    END IF;
                    RAISE EXCEPTION 'Invalid receiver registration transition'
                        USING ERRCODE = '23514', CONSTRAINT = 'MemberReceiverStopMonotone';
                END
                $receiver$;
                CREATE TRIGGER preserve_member_receiver_stop
                    BEFORE INSERT OR UPDATE ON "MemberReceiverStops"
                    FOR EACH ROW EXECUTE FUNCTION preserve_member_receiver_stop();
                CREATE TRIGGER preserve_member_receiver_stop_history
                    BEFORE DELETE OR TRUNCATE ON "MemberReceiverStops"
                    FOR EACH STATEMENT EXECUTE FUNCTION preserve_member_receiver_stop();

                -- The response marker also precedes its parent through a deferred FK.
                -- Protect upgrades from 52 as well as fresh databases.
                CREATE FUNCTION require_member_coverage_isolation() RETURNS trigger
                LANGUAGE plpgsql AS $isolation$
                BEGIN
                    IF current_setting('transaction_isolation') <> 'serializable' THEN
                        RAISE EXCEPTION 'Response coverage requires a serializable opening'
                            USING ERRCODE = '23514', CONSTRAINT = 'MemberResponseCoverageIsolation';
                    END IF;
                    RETURN NEW;
                END
                $isolation$;
                CREATE TRIGGER require_member_coverage_isolation
                    BEFORE INSERT ON "MemberResponseCoverages"
                    FOR EACH ROW EXECUTE FUNCTION require_member_coverage_isolation();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "MemberReceiverStops" IN ACCESS EXCLUSIVE MODE;
                DO $rollback$
                BEGIN
                    -- A transaction snapshot taken before LOCK can omit a committed plan.
                    IF current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'Receiver rollback requires read committed isolation';
                    END IF;
                    IF EXISTS (SELECT 1 FROM "MemberReceiverStops") THEN
                        RAISE EXCEPTION 'Preserve receiver history before rollback';
                    END IF;
                END
                $rollback$;
                """);

            migrationBuilder.DropTable(
                name: "MemberReceiverStops");

            migrationBuilder.Sql("""
                DROP FUNCTION preserve_member_receiver_stop();
                DROP TRIGGER require_member_coverage_isolation ON "MemberResponseCoverages";
                DROP FUNCTION require_member_coverage_isolation();
                """);
        }
    }
}
