using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberRemovalHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MemberInvalidationObservations",
                columns: table => new
                {
                    ActivationId = table.Column<Guid>(type: "uuid", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    CheckedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    HistoryIncomplete = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    Reason = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberInvalidationObservations", x => x.ActivationId);
                    table.CheckConstraint("MemberObservationReason", "\"Reason\" IN ('history', 'confirmation', 'timeout', 'checking')");
                    table.CheckConstraint("MemberObservationTime", "isfinite(\"CheckedAt\")");
                    table.ForeignKey(
                        name: "FK_MemberInvalidationObservations_MemberActivations_Activation~",
                        column: x => x.ActivationId,
                        principalTable: "MemberActivations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_MemberInvalidationObservations_Organizations_OrganizationId",
                        column: x => x.OrganizationId,
                        principalTable: "Organizations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationSpaceInvitations_BindingId_ClosedAt_Id",
                table: "OrganizationSpaceInvitations",
                columns: new[] { "BindingId", "ClosedAt", "Id" },
                filter: "\"ClosedAt\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationSharingChanges_BindingId_InvitationId",
                table: "OrganizationSharingChanges",
                columns: new[] { "BindingId", "InvitationId" },
                filter: "\"Action\" = 'revoke'");

            migrationBuilder.CreateIndex(
                name: "IX_MemberServiceRequests_AssignmentId",
                table: "MemberServiceRequests",
                column: "AssignmentId");

            migrationBuilder.CreateIndex(
                name: "IX_MemberActivations_AssignmentId_IssuedAt_Id",
                table: "MemberActivations",
                columns: new[] { "AssignmentId", "IssuedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_MemberInvalidationObservations_OrganizationId",
                table: "MemberInvalidationObservations",
                column: "OrganizationId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "MemberInvalidationObservations" IN ACCESS EXCLUSIVE MODE;
                DO $guard$
                BEGIN
                    -- A prior snapshot might not see a worker's concurrent commit.
                    IF current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'Removal history rollback requires read committed isolation';
                    END IF;
                    IF EXISTS (SELECT FROM "MemberInvalidationObservations") THEN
                        RAISE EXCEPTION 'Preserve member removal observations. Restore a compatible backup instead.';
                    END IF;
                END $guard$;
                """);

            migrationBuilder.DropTable(
                name: "MemberInvalidationObservations");

            migrationBuilder.DropIndex(
                name: "IX_OrganizationSpaceInvitations_BindingId_ClosedAt_Id",
                table: "OrganizationSpaceInvitations");

            migrationBuilder.DropIndex(
                name: "IX_OrganizationSharingChanges_BindingId_InvitationId",
                table: "OrganizationSharingChanges");

            migrationBuilder.DropIndex(
                name: "IX_MemberServiceRequests_AssignmentId",
                table: "MemberServiceRequests");

            migrationBuilder.DropIndex(
                name: "IX_MemberActivations_AssignmentId_IssuedAt_Id",
                table: "MemberActivations");
        }
    }
}
