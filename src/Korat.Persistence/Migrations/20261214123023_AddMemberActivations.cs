using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberActivations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Promote the existing unique revision index in place. This keeps
            // the receipt replay fence intact without building a second index.
            migrationBuilder.Sql("""
                ALTER TABLE "MemberConsentDecisions"
                    ADD CONSTRAINT "AK_MemberConsentDecisions_Revision"
                    UNIQUE USING INDEX "IX_MemberConsentDecisions_Revision";
                """);

            migrationBuilder.CreateIndex(
                name: "IX_MemberConsentDecisions_AccountId_RequestDigest",
                table: "MemberConsentDecisions",
                columns: new[] { "AccountId", "RequestDigest" });

            migrationBuilder.AddColumn<Guid>(
                name: "MemberActivationId",
                table: "Grants",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "MemberActivations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    ApprovedVersion = table.Column<Guid>(type: "uuid", nullable: false),
                    ConsentRevision = table.Column<Guid>(type: "uuid", nullable: false),
                    AuthorizationId = table.Column<string>(type: "text", nullable: false),
                    GrantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    AssignmentId = table.Column<Guid>(type: "uuid", nullable: false),
                    AccountId = table.Column<Guid>(type: "uuid", nullable: false),
                    MemberGeneration = table.Column<long>(type: "bigint", nullable: false),
                    PathExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    IssuedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RevocationReason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    InvalidationCompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Version = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberActivations", x => x.Id);
                    table.UniqueConstraint("AK_MemberActivations_Id_GrantId", x => new { x.Id, x.GrantId });
                    table.CheckConstraint("MemberActivationIdentity", "btrim(\"GrantId\") <> '' AND btrim(\"AuthorizationId\") <> ''");
                    table.CheckConstraint("MemberActivationInvalidation", "\"InvalidationCompletedAt\" IS NULL OR (\"RevokedAt\" IS NOT NULL AND \"InvalidationCompletedAt\" >= \"RevokedAt\")");
                    table.CheckConstraint("MemberActivationLifetime", "\"MemberGeneration\" > 0 AND \"IssuedAt\" < \"ExpiresAt\" AND \"IssuedAt\" < \"PathExpiresAt\"\nAND (\"RevokedAt\" IS NULL) = (\"RevocationReason\" IS NULL)\nAND (\"RevokedAt\" IS NULL OR (\"RevokedAt\" >= \"IssuedAt\" AND btrim(\"RevocationReason\") <> ''))");
                    table.ForeignKey(
                        name: "FK_MemberActivations_MemberConsentDecisions_ConsentRevision",
                        column: x => x.ConsentRevision,
                        principalTable: "MemberConsentDecisions",
                        principalColumn: "Revision",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_MemberActivations_MemberServiceRequests_RequestId",
                        column: x => x.RequestId,
                        principalTable: "MemberServiceRequests",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Grants_MemberActivationId_Id",
                table: "Grants",
                columns: new[] { "MemberActivationId", "Id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_Grants_ActiveMember",
                table: "Grants",
                columns: new[] { "SpaceId", "AgentClientId", "McpServerId" },
                unique: true,
                filter: "\"MemberActivationId\" IS NOT NULL AND \"Status\" = 'Active'");

            migrationBuilder.AddCheckConstraint(
                name: "MemberGrantOrigin",
                table: "Grants",
                sql: "\"MemberActivationId\" IS NULL OR \"CreatedFromAccessRequestId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_MemberActivations_AuthorizationId",
                table: "MemberActivations",
                column: "AuthorizationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MemberActivations_ConsentRevision",
                table: "MemberActivations",
                column: "ConsentRevision",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MemberActivations_GrantId",
                table: "MemberActivations",
                column: "GrantId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MemberActivations_RequestId",
                table: "MemberActivations",
                column: "RequestId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MemberActivations_RevokedAt_Id",
                table: "MemberActivations",
                columns: new[] { "RevokedAt", "Id" },
                filter: "\"RevokedAt\" IS NOT NULL AND \"InvalidationCompletedAt\" IS NULL");

            migrationBuilder.AddForeignKey(
                name: "FK_Grants_MemberActivations_MemberActivationId_Id",
                table: "Grants",
                columns: new[] { "MemberActivationId", "Id" },
                principalTable: "MemberActivations",
                principalColumns: new[] { "Id", "GrantId" },
                onDelete: ReferentialAction.Restrict);

            // EF inserts the activation first. Require its exact member grant
            // by commit, including when a later update tries to clear its tag.
            migrationBuilder.Sql("""
                ALTER TABLE "MemberActivations" ADD CONSTRAINT "FK_MemberActivations_Grants"
                    FOREIGN KEY ("Id", "GrantId") REFERENCES "Grants" ("MemberActivationId", "Id")
                    DEFERRABLE INITIALLY DEFERRED;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "MemberActivations", "Grants" IN ACCESS EXCLUSIVE MODE;
                DO $rollback$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "MemberActivations")
                        OR EXISTS (SELECT 1 FROM "Grants" WHERE "MemberActivationId" IS NOT NULL) THEN
                        RAISE EXCEPTION 'Preserve member activation history before rollback';
                    END IF;
                END
                $rollback$;
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_Grants_MemberActivations_MemberActivationId_Id",
                table: "Grants");

            migrationBuilder.DropTable(
                name: "MemberActivations");

            migrationBuilder.DropIndex(
                name: "IX_MemberConsentDecisions_AccountId_RequestDigest",
                table: "MemberConsentDecisions");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_MemberConsentDecisions_Revision",
                table: "MemberConsentDecisions");

            migrationBuilder.DropIndex(
                name: "IX_Grants_MemberActivationId_Id",
                table: "Grants");

            migrationBuilder.DropIndex(
                name: "UX_Grants_ActiveMember",
                table: "Grants");

            migrationBuilder.DropCheckConstraint(
                name: "MemberGrantOrigin",
                table: "Grants");

            migrationBuilder.DropColumn(
                name: "MemberActivationId",
                table: "Grants");

            migrationBuilder.CreateIndex(
                name: "IX_MemberConsentDecisions_Revision",
                table: "MemberConsentDecisions",
                column: "Revision",
                unique: true);
        }
    }
}
