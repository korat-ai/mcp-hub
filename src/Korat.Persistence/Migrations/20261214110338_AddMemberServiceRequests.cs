using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberServiceRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MemberServiceRequests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ConsentRevision = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    SubmittedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DecidedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    DecidedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ReviewedVersion = table.Column<Guid>(type: "uuid", nullable: true),
                    WithdrawnAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RegistrationInvalidatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    EmployeeId = table.Column<Guid>(type: "uuid", nullable: false),
                    EmployeeLoginId = table.Column<Guid>(type: "uuid", nullable: false),
                    MemberGeneration = table.Column<long>(type: "bigint", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    SpaceId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    BindingId = table.Column<Guid>(type: "uuid", nullable: false),
                    AssignmentId = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerLoginId = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerGeneration = table.Column<long>(type: "bigint", nullable: false),
                    AdministrationEpoch = table.Column<long>(type: "bigint", nullable: false),
                    ClientId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    ApplicationId = table.Column<string>(type: "text", nullable: false),
                    ApplicationVersion = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    Resource = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    RedirectDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    OfflineAccess = table.Column<bool>(type: "boolean", nullable: false),
                    PublicationId = table.Column<Guid>(type: "uuid", nullable: false),
                    CandidateId = table.Column<Guid>(type: "uuid", nullable: false),
                    ServerId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SourceRevision = table.Column<Guid>(type: "uuid", nullable: false),
                    DefinitionDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ExecutionBinding = table.Column<Guid>(type: "uuid", nullable: false),
                    Mode = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    PublisherId = table.Column<Guid>(type: "uuid", nullable: false),
                    PublisherLoginId = table.Column<Guid>(type: "uuid", nullable: false),
                    PublisherAssignmentId = table.Column<Guid>(type: "uuid", nullable: true),
                    PublisherPermissionId = table.Column<Guid>(type: "uuid", nullable: false),
                    PublisherGeneration = table.Column<long>(type: "bigint", nullable: false),
                    ReviewerId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReviewerLoginId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReviewerAssignmentId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReviewerPermissionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReviewerGeneration = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemberServiceRequests", x => x.Id);
                    table.CheckConstraint("MemberRequestLifecycle", "\"ExpiresAt\" = \"SubmittedAt\" + interval '24 hours'\nAND \"Status\" IN ('pending', 'approved', 'denied', 'withdrawn', 'expired')\nAND (\"Status\" = 'withdrawn') = (\"WithdrawnAt\" IS NOT NULL)\nAND (\"WithdrawnAt\" IS NULL OR (\"WithdrawnAt\" >= coalesce(\"DecidedAt\", \"SubmittedAt\") AND \"WithdrawnAt\" < \"ExpiresAt\"))\nAND (\"DecidedAt\" IS NULL) = (\"DecidedBy\" IS NULL)\nAND (\"DecidedAt\" IS NULL) = (\"ReviewedVersion\" IS NULL)\nAND (\"DecidedAt\" IS NULL OR (\"DecidedBy\" = \"OwnerId\" AND \"DecidedAt\" >= \"SubmittedAt\" AND \"DecidedAt\" < \"ExpiresAt\"))\nAND (\"Status\" <> 'pending' OR \"DecidedAt\" IS NULL)\nAND (\"Status\" NOT IN ('approved', 'denied') OR \"DecidedAt\" IS NOT NULL)");
                    table.CheckConstraint("MemberRequestTarget", "\"OwnerId\" <> \"EmployeeId\" AND \"MemberGeneration\" > 0 AND \"OwnerGeneration\" > 0\nAND \"PublisherGeneration\" > 0 AND \"ReviewerGeneration\" > 0\nAND \"RedirectDigest\" ~ '^[0-9A-F]{64}$'\nAND \"Mode\" IN ('anonymousHttp', 'localProfile')");
                });

            migrationBuilder.CreateIndex(
                name: "IX_MemberServiceRequests_ApplicationId",
                table: "MemberServiceRequests",
                column: "ApplicationId");

            migrationBuilder.CreateIndex(
                name: "IX_MemberServiceRequests_ConsentRevision",
                table: "MemberServiceRequests",
                column: "ConsentRevision",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MemberServiceRequests_EmployeeId_EmployeeLoginId",
                table: "MemberServiceRequests",
                columns: new[] { "EmployeeId", "EmployeeLoginId" });

            migrationBuilder.CreateIndex(
                name: "IX_MemberServiceRequests_OwnerId_OwnerLoginId",
                table: "MemberServiceRequests",
                columns: new[] { "OwnerId", "OwnerLoginId" });

            migrationBuilder.CreateIndex(
                name: "UX_MemberServiceRequests_Live",
                table: "MemberServiceRequests",
                columns: new[] { "PublicationId", "ClientId", "Resource", "RedirectDigest", "OfflineAccess" },
                unique: true,
                filter: "\"Status\" IN ('pending', 'approved') AND \"RegistrationInvalidatedAt\" IS NULL");

            // Keep registration discontinuities irreversible, including deletion
            // and re-insertion of the same identity. Do not take a foreign key
            // on OpenIddict or interfere with normal application cleanup.
            migrationBuilder.Sql("""
                CREATE FUNCTION korat_retire_member_request_registration() RETURNS trigger
                LANGUAGE plpgsql AS $registration$
                BEGIN
                    IF TG_OP = 'UPDATE' AND ROW(OLD."Id", OLD."ClientId", OLD."ConcurrencyToken", OLD."Properties", OLD."RedirectUris", OLD."ClientType")
                        IS NOT DISTINCT FROM ROW(NEW."Id", NEW."ClientId", NEW."ConcurrencyToken", NEW."Properties", NEW."RedirectUris", NEW."ClientType")
                        THEN RETURN NULL; END IF;
                    UPDATE "MemberServiceRequests"
                    SET "RegistrationInvalidatedAt" = statement_timestamp()
                    WHERE "ApplicationId" = OLD."Id" AND "RegistrationInvalidatedAt" IS NULL;
                    RETURN NULL;
                END
                $registration$;
                CREATE TRIGGER korat_member_request_registration
                AFTER DELETE OR UPDATE OF "Id", "ClientId", "ConcurrencyToken", "Properties", "RedirectUris", "ClientType" ON "OpenIddictApplications"
                FOR EACH ROW EXECUTE FUNCTION korat_retire_member_request_registration();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Roll back by disabling and draining writers. Never erase request
            // history (including explicit withdrawals) on a schema downgrade.
            migrationBuilder.Sql("""
                LOCK TABLE "MemberServiceRequests" IN ACCESS EXCLUSIVE MODE;
                DO $rollback$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "MemberServiceRequests") THEN
                        RAISE EXCEPTION 'Preserve member service request history before rollback';
                    END IF;
                END
                $rollback$;
                DROP TRIGGER korat_member_request_registration ON "OpenIddictApplications";
                DROP FUNCTION korat_retire_member_request_registration();
                """);
            migrationBuilder.DropTable(
                name: "MemberServiceRequests");
        }
    }
}
