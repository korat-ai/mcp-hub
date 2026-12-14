using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddOrganizationSharing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DisplayName",
                table: "Organizations",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "OrganizationSpaceBindings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    SpaceId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerLoginId = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerGeneration = table.Column<long>(type: "bigint", nullable: false),
                    AdministrationEpoch = table.Column<long>(type: "bigint", nullable: false),
                    DetachedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrganizationSpaceBindings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OrganizationSpaceBindings_Organizations_OrganizationId",
                        column: x => x.OrganizationId,
                        principalTable: "Organizations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_OrganizationSpaceBindings_Spaces_SpaceId",
                        column: x => x.SpaceId,
                        principalTable: "Spaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "OrganizationSsoAuthority",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    Issuer = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrganizationSsoAuthority", x => x.Id);
                    table.CheckConstraint("SingleAuthority", "\"Id\" = 1");
                });

            migrationBuilder.CreateTable(
                name: "OrganizationSharingChanges",
                columns: table => new
                {
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    OperationId = table.Column<Guid>(type: "uuid", nullable: false),
                    IntentDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Action = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    BindingId = table.Column<Guid>(type: "uuid", nullable: false),
                    InvitationId = table.Column<Guid>(type: "uuid", nullable: true),
                    RecipientId = table.Column<Guid>(type: "uuid", nullable: true),
                    RecordedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrganizationSharingChanges", x => new { x.ActorId, x.OperationId });
                    table.ForeignKey(
                        name: "FK_OrganizationSharingChanges_OrganizationSpaceBindings_Bindin~",
                        column: x => x.BindingId,
                        principalTable: "OrganizationSpaceBindings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "OrganizationSpaceInvitations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BindingId = table.Column<Guid>(type: "uuid", nullable: false),
                    RecipientId = table.Column<Guid>(type: "uuid", nullable: false),
                    RecipientLoginId = table.Column<Guid>(type: "uuid", nullable: false),
                    MemberGeneration = table.Column<long>(type: "bigint", nullable: true),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    AcceptedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ClosedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrganizationSpaceInvitations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OrganizationSpaceInvitations_OrganizationSpaceBindings_Bind~",
                        column: x => x.BindingId,
                        principalTable: "OrganizationSpaceBindings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationSharingChanges_BindingId_RecordedAt",
                table: "OrganizationSharingChanges",
                columns: new[] { "BindingId", "RecordedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationSpaceBindings_OrganizationId",
                table: "OrganizationSpaceBindings",
                column: "OrganizationId");

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationSpaceBindings_SpaceId",
                table: "OrganizationSpaceBindings",
                column: "SpaceId",
                unique: true,
                filter: "\"DetachedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationSpaceInvitations_BindingId_RecipientId",
                table: "OrganizationSpaceInvitations",
                columns: new[] { "BindingId", "RecipientId" },
                unique: true,
                filter: "\"ClosedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationSpaceInvitations_RecipientId_ClosedAt",
                table: "OrganizationSpaceInvitations",
                columns: new[] { "RecipientId", "ClosedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Never silently discard a live binding. Decommission first, with
            // membership-aware readers still serving, and archive the change history.
            migrationBuilder.Sql("""
                LOCK TABLE "OrganizationSpaceBindings" IN ACCESS EXCLUSIVE MODE;
                DO $rollback$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "OrganizationSpaceBindings" WHERE "DetachedAt" IS NULL) THEN
                        RAISE EXCEPTION 'Detach shared Spaces before rolling back organization sharing';
                    END IF;
                END
                $rollback$;
                """);

            migrationBuilder.DropTable(
                name: "OrganizationSharingChanges");

            migrationBuilder.DropTable(
                name: "OrganizationSpaceInvitations");

            migrationBuilder.DropTable(
                name: "OrganizationSsoAuthority");

            migrationBuilder.DropTable(
                name: "OrganizationSpaceBindings");

            migrationBuilder.DropColumn(
                name: "DisplayName",
                table: "Organizations");
        }
    }
}
