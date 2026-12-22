using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberToolObservations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MemberToolObservations",
                columns: table => new
                {
                    ActivationId = table.Column<Guid>(type: "uuid", nullable: false),
                    GrantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ActivationVersion = table.Column<Guid>(type: "uuid", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    SpaceId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ServerId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ConsumerId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SourceRevision = table.Column<Guid>(type: "uuid", nullable: false),
                    ExecutionBinding = table.Column<Guid>(type: "uuid", nullable: false),
                    Stamp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SessionId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    StreamId = table.Column<Guid>(type: "uuid", nullable: true),
                    ObserverId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    CanCompare = table.Column<bool>(type: "boolean", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    SnapshotId = table.Column<Guid>(type: "uuid", nullable: true),
                    Snapshot = table.Column<byte[]>(type: "bytea", nullable: true),
                    PreviousId = table.Column<Guid>(type: "uuid", nullable: true),
                    Previous = table.Column<byte[]>(type: "bytea", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberToolObservations", x => x.ActivationId);
                    table.CheckConstraint("MemberToolObservationEvidence", "(\"SnapshotId\" IS NULL) = (\"Snapshot\" IS NULL)\nAND (\"PreviousId\" IS NULL) = (\"Previous\" IS NULL)\nAND (\"SnapshotId\" IS NULL OR \"SnapshotId\" <> '00000000-0000-0000-0000-000000000000')\nAND (\"PreviousId\" IS NULL OR (\"SnapshotId\" IS NOT NULL\n    AND \"PreviousId\" <> '00000000-0000-0000-0000-000000000000'\n    AND \"PreviousId\" <> \"SnapshotId\"))\nAND (\"Snapshot\" IS NULL OR octet_length(\"Snapshot\") BETWEEN 1 AND 10485760)\nAND (\"Previous\" IS NULL OR octet_length(\"Previous\") BETWEEN 1 AND 10485760)");
                    table.CheckConstraint("MemberToolObservationIdentity", "\"ActivationId\" <> '00000000-0000-0000-0000-000000000000'\nAND \"ActivationVersion\" <> '00000000-0000-0000-0000-000000000000'\nAND \"OrganizationId\" <> '00000000-0000-0000-0000-000000000000'\nAND \"SourceRevision\" <> '00000000-0000-0000-0000-000000000000'\nAND \"ExecutionBinding\" <> '00000000-0000-0000-0000-000000000000'\nAND \"ObserverId\" <> '00000000-0000-0000-0000-000000000000'\nAND \"Revision\" <> '00000000-0000-0000-0000-000000000000'\nAND btrim(\"GrantId\") <> '' AND btrim(\"SpaceId\") <> ''\nAND btrim(\"ServerId\") <> '' AND btrim(\"ConsumerId\") <> ''\nAND \"Stamp\" COLLATE \"C\" ~ '^[0-9A-F]{64}$'\nAND \"SessionId\" COLLATE \"C\" ~ '^[0-9a-f]{32}$'\nAND (\"StreamId\" IS NULL OR \"StreamId\" <> '00000000-0000-0000-0000-000000000000')");
                    table.CheckConstraint("MemberToolObservationState", "\"Status\" IN ('pending', 'current', 'unavailable')\nAND (NOT \"CanCompare\" OR (\"Status\" = 'pending' AND \"Snapshot\" IS NOT NULL))\nAND (\"Status\" <> 'current' OR \"Snapshot\" IS NOT NULL)\nAND isfinite(\"UpdatedAt\")");
                    table.ForeignKey(
                        name: "FK_MemberToolObservations_MemberActivations_ActivationId_Grant~",
                        columns: x => new { x.ActivationId, x.GrantId },
                        principalTable: "MemberActivations",
                        principalColumns: new[] { "Id", "GrantId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "MemberToolReadHeads",
                columns: table => new
                {
                    ActivationId = table.Column<Guid>(type: "uuid", nullable: false),
                    GrantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Revision = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberToolReadHeads", x => x.ActivationId);
                    table.CheckConstraint("MemberToolReadHeadIdentity", "\"ActivationId\" <> '00000000-0000-0000-0000-000000000000'\nAND \"Revision\" <> '00000000-0000-0000-0000-000000000000'\nAND btrim(\"GrantId\") <> ''");
                    table.ForeignKey(
                        name: "FK_MemberToolReadHeads_MemberActivations_ActivationId_GrantId",
                        columns: x => new { x.ActivationId, x.GrantId },
                        principalTable: "MemberActivations",
                        principalColumns: new[] { "Id", "GrantId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "MemberToolStreamGaps",
                columns: table => new
                {
                    SessionId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    StreamId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberToolStreamGaps", x => new { x.SessionId, x.StreamId });
                    table.CheckConstraint("MemberToolStreamGapIdentity", "\"SessionId\" COLLATE \"C\" ~ '^[0-9a-f]{32}$'");
                    table.ForeignKey(
                        name: "FK_MemberToolStreamGaps_MemberSessionReceipts_SessionId",
                        column: x => x.SessionId,
                        principalTable: "MemberSessionReceipts",
                        principalColumn: "SessionId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "MemberToolStreams",
                columns: table => new
                {
                    SessionId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    StreamId = table.Column<Guid>(type: "uuid", nullable: false),
                    Connected = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberToolStreams", x => x.SessionId);
                    table.CheckConstraint("MemberToolStreamIdentity", "\"SessionId\" COLLATE \"C\" ~ '^[0-9a-f]{32}$'\nAND \"StreamId\" <> '00000000-0000-0000-0000-000000000000'");
                    table.ForeignKey(
                        name: "FK_MemberToolStreams_MemberSessionReceipts_SessionId",
                        column: x => x.SessionId,
                        principalTable: "MemberSessionReceipts",
                        principalColumn: "SessionId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MemberToolObservations_ActivationId_GrantId",
                table: "MemberToolObservations",
                columns: new[] { "ActivationId", "GrantId" });

            migrationBuilder.CreateIndex(
                name: "IX_MemberToolReadHeads_ActivationId_GrantId",
                table: "MemberToolReadHeads",
                columns: new[] { "ActivationId", "GrantId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MemberToolObservations");

            migrationBuilder.DropTable(
                name: "MemberToolReadHeads");

            migrationBuilder.DropTable(
                name: "MemberToolStreamGaps");

            migrationBuilder.DropTable(
                name: "MemberToolStreams");
        }
    }
}
