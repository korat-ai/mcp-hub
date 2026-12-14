using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberSessionReceipts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MemberSessionReceipts",
                columns: table => new
                {
                    SessionId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Sealed = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberSessionReceipts", x => x.SessionId);
                    table.ForeignKey(
                        name: "FK_MemberSessionReceipts_MemberBackendIntents_SessionId",
                        column: x => x.SessionId,
                        principalTable: "MemberBackendIntents",
                        principalColumn: "SessionId",
                        onDelete: ReferentialAction.Restrict);
                });

            // Keep the accepted ID even if a close arrived first. A repeated
            // close must still be able to take the row lock and succeed.
            migrationBuilder.Sql("""
                CREATE FUNCTION preserve_member_session_receipt() RETURNS trigger
                LANGUAGE plpgsql AS $guard$
                BEGIN
                    RAISE EXCEPTION 'Member session receipts cannot be erased, rebound or reopened'
                        USING ERRCODE = '23514', CONSTRAINT = 'MemberSessionReceiptMonotone';
                END
                $guard$;
                CREATE TRIGGER preserve_member_receipt_update
                    BEFORE UPDATE ON "MemberSessionReceipts"
                    FOR EACH ROW WHEN (OLD."SessionId" IS DISTINCT FROM NEW."SessionId"
                        OR (OLD."Sealed" AND NOT NEW."Sealed"))
                    EXECUTE FUNCTION preserve_member_session_receipt();
                CREATE TRIGGER preserve_member_receipt_history
                    BEFORE DELETE OR TRUNCATE ON "MemberSessionReceipts"
                    FOR EACH STATEMENT EXECUTE FUNCTION preserve_member_session_receipt();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "MemberSessionReceipts" IN ACCESS EXCLUSIVE MODE;
                DO $rollback$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "MemberSessionReceipts") THEN
                        RAISE EXCEPTION 'Preserve member session receipts before rollback';
                    END IF;
                END
                $rollback$;
                """);

            migrationBuilder.DropTable(
                name: "MemberSessionReceipts");

            migrationBuilder.Sql("DROP FUNCTION preserve_member_session_receipt();");
        }
    }
}
