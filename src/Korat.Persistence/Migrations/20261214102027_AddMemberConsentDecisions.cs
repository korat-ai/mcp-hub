using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberConsentDecisions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MemberConsentDecisions",
                columns: table => new
                {
                    AttemptId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<Guid>(type: "uuid", nullable: false),
                    AccountId = table.Column<Guid>(type: "uuid", nullable: false),
                    LoginId = table.Column<Guid>(type: "uuid", nullable: false),
                    ApplicationId = table.Column<string>(type: "text", nullable: false),
                    ApplicationVersion = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    RequestDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    DecidedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Approved = table.Column<bool>(type: "boolean", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: true),
                    SpaceId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    BindingId = table.Column<Guid>(type: "uuid", nullable: true),
                    AssignmentId = table.Column<Guid>(type: "uuid", nullable: true),
                    MemberGeneration = table.Column<long>(type: "bigint", nullable: true),
                    PublicationId = table.Column<Guid>(type: "uuid", nullable: true),
                    CandidateId = table.Column<Guid>(type: "uuid", nullable: true),
                    Fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberConsentDecisions", x => x.AttemptId);
                    table.CheckConstraint("MemberConsentLifetime", "\"DecidedAt\" < \"ExpiresAt\"");
                    table.CheckConstraint("MemberConsentSelection", "num_nonnulls(\"OrganizationId\", \"SpaceId\", \"BindingId\", \"AssignmentId\",\n    \"MemberGeneration\", \"PublicationId\", \"CandidateId\", \"Fingerprint\")\n= CASE WHEN \"Approved\" THEN 8 ELSE 0 END AND (NOT \"Approved\" OR \"MemberGeneration\" > 0)");
                });

            migrationBuilder.CreateIndex(
                name: "IX_MemberConsentDecisions_Revision",
                table: "MemberConsentDecisions",
                column: "Revision",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // A downgrade followed by an immediate upgrade must not reopen
            // submitted forms. Drain all writers and wait out the replay window.
            migrationBuilder.Sql("""
                LOCK TABLE "MemberConsentDecisions" IN ACCESS EXCLUSIVE MODE;
                DO $rollback$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "MemberConsentDecisions" WHERE "ExpiresAt" > now()) THEN
                        RAISE EXCEPTION 'Wait for active member consent attempts to expire before rollback';
                    END IF;
                END
                $rollback$;
                """);
            migrationBuilder.DropTable(
                name: "MemberConsentDecisions");
        }
    }
}
