using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberConsentProofs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MemberConsentProofs",
                columns: table => new
                {
                    AttemptId = table.Column<Guid>(type: "uuid", nullable: false),
                    StateDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ChallengeDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberConsentProofs", x => x.AttemptId);
                    table.CheckConstraint("MemberConsentProofDigests", "\"StateDigest\" COLLATE \"C\" ~ '^[0-9A-F]{64}$'\nAND \"ChallengeDigest\" COLLATE \"C\" ~ '^[0-9A-F]{64}$'");
                    table.ForeignKey(
                        name: "FK_MemberConsentProofs_MemberConsentDecisions_AttemptId",
                        column: x => x.AttemptId,
                        principalTable: "MemberConsentDecisions",
                        principalColumn: "AttemptId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MemberConsentProofs_ChallengeDigest",
                table: "MemberConsentProofs",
                column: "ChallengeDigest");

            migrationBuilder.CreateIndex(
                name: "IX_MemberConsentProofs_StateDigest",
                table: "MemberConsentProofs",
                column: "StateDigest");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "MemberConsentProofs" IN ACCESS EXCLUSIVE MODE;
                DO $rollback$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "MemberConsentProofs") THEN
                        RAISE EXCEPTION 'Preserve member consent proofs before rollback';
                    END IF;
                END
                $rollback$;
                """);

            migrationBuilder.DropTable(
                name: "MemberConsentProofs");
        }
    }
}
