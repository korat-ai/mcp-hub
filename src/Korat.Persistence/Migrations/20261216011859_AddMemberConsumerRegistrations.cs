using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberConsumerRegistrations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MemberConsumerRegistrations",
                columns: table => new
                {
                    Handle = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ConsumerId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ReceiverId = table.Column<Guid>(type: "uuid", nullable: false),
                    Closed = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberConsumerRegistrations", x => x.Handle);
                    table.CheckConstraint("MemberConsumerRegistrationIdentity", "\"Handle\" COLLATE \"C\" ~ '^[0-9A-F]{32}$'\nAND btrim(\"ConsumerId\") <> ''\nAND \"ReceiverId\" <> '00000000-0000-0000-0000-000000000000'");
                    table.ForeignKey(
                        name: "FK_MemberConsumerRegistrations_MemberHandleIntents_Handle",
                        column: x => x.Handle,
                        principalTable: "MemberHandleIntents",
                        principalColumn: "Handle",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MemberConsumerRegistrations_ConsumerId_Handle",
                table: "MemberConsumerRegistrations",
                columns: new[] { "ConsumerId", "Handle" },
                filter: "NOT \"Closed\"");

            migrationBuilder.CreateIndex(
                name: "IX_MemberConsumerRegistrations_ReceiverId",
                table: "MemberConsumerRegistrations",
                column: "ReceiverId",
                unique: true);

            // The receiver plan is already present and its identity cannot change.
            // Keep its own TRUNCATE guard effective by checking the pair here instead
            // of adding a foreign key to MemberReceiverStops.
            migrationBuilder.Sql("""
                ALTER TABLE "MemberConsumerRegistrations"
                    ALTER CONSTRAINT "FK_MemberConsumerRegistrations_MemberHandleIntents_Handle"
                    DEFERRABLE INITIALLY DEFERRED;

                CREATE FUNCTION preserve_member_consumer_registration() RETURNS trigger
                LANGUAGE plpgsql AS $registration$
                BEGIN
                    IF TG_OP = 'INSERT' THEN
                        IF current_setting('transaction_isolation') <> 'serializable' THEN
                            RAISE EXCEPTION 'Consumer registration requires a serializable opening'
                                USING ERRCODE = '23514', CONSTRAINT = 'MemberConsumerRegistrationIsolation';
                        END IF;
                        IF NOT NEW."Closed"
                            AND NOT EXISTS (SELECT 1 FROM "MemberHandleIntents" WHERE "Handle" = NEW."Handle")
                            AND EXISTS (
                                SELECT 1 FROM "MemberReceiverStops"
                                WHERE "Handle" = NEW."Handle" AND "ReceiverId" = NEW."ReceiverId"
                            )
                        THEN RETURN NEW; END IF;
                    ELSIF TG_OP = 'UPDATE' AND NOT OLD."Closed" AND NEW."Closed"
                        AND NEW."Handle" = OLD."Handle" AND NEW."ConsumerId" = OLD."ConsumerId"
                        AND NEW."ReceiverId" = OLD."ReceiverId"
                    THEN RETURN NEW; END IF;
                    RAISE EXCEPTION 'Invalid consumer registration transition'
                        USING ERRCODE = '23514', CONSTRAINT = 'MemberConsumerRegistrationMonotone';
                END
                $registration$;
                CREATE TRIGGER preserve_member_consumer_registration
                    BEFORE INSERT OR UPDATE ON "MemberConsumerRegistrations"
                    FOR EACH ROW EXECUTE FUNCTION preserve_member_consumer_registration();
                CREATE TRIGGER preserve_member_consumer_registration_history
                    BEFORE DELETE OR TRUNCATE ON "MemberConsumerRegistrations"
                    FOR EACH STATEMENT EXECUTE FUNCTION preserve_member_consumer_registration();

                -- The parent is inserted last and immutable. Verify its consumer
                -- without building another unique index over all historic openings.
                CREATE FUNCTION check_member_consumer_opening() RETURNS trigger
                LANGUAGE plpgsql AS $opening$
                BEGIN
                    IF NOT EXISTS (
                        SELECT 1 FROM "MemberHandleIntents"
                        WHERE "Handle" = NEW."Handle" AND "ConsumerId" = NEW."ConsumerId"
                    ) THEN
                        RAISE EXCEPTION 'Consumer registration does not match its opening'
                            USING ERRCODE = '23514', CONSTRAINT = 'MemberConsumerRegistrationOpening';
                    END IF;
                    RETURN NEW;
                END
                $opening$;
                CREATE CONSTRAINT TRIGGER check_member_consumer_opening
                    AFTER INSERT ON "MemberConsumerRegistrations"
                    DEFERRABLE INITIALLY DEFERRED
                    FOR EACH ROW EXECUTE FUNCTION check_member_consumer_opening();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "MemberConsumerRegistrations" IN ACCESS EXCLUSIVE MODE;
                DO $rollback$
                BEGIN
                    -- The check needs a fresh snapshot after waiting for writers.
                    IF current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'Consumer registration rollback requires read committed isolation';
                    END IF;
                    IF EXISTS (SELECT 1 FROM "MemberConsumerRegistrations") THEN
                        RAISE EXCEPTION 'Preserve consumer registration history before rollback';
                    END IF;
                END
                $rollback$;
                """);

            migrationBuilder.DropTable(
                name: "MemberConsumerRegistrations");

            migrationBuilder.Sql("""
                DROP FUNCTION check_member_consumer_opening();
                DROP FUNCTION preserve_member_consumer_registration();
                """);
        }
    }
}
