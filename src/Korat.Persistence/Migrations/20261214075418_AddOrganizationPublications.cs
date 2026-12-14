using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddOrganizationPublications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "OrganizationPublications",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BindingId = table.Column<Guid>(type: "uuid", nullable: false),
                    ServerId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SourceRevision = table.Column<Guid>(type: "uuid", nullable: false),
                    DefinitionDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Mode = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    ExecutionBinding = table.Column<Guid>(type: "uuid", nullable: false),
                    PublisherNode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    PublisherId = table.Column<Guid>(type: "uuid", nullable: false),
                    PublisherAssignmentId = table.Column<Guid>(type: "uuid", nullable: true),
                    PublisherPermissionId = table.Column<Guid>(type: "uuid", nullable: false),
                    PublisherGeneration = table.Column<long>(type: "bigint", nullable: false),
                    ReviewerId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReviewerAssignmentId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReviewerPermissionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReviewerGeneration = table.Column<long>(type: "bigint", nullable: false),
                    RecipientId = table.Column<Guid>(type: "uuid", nullable: false),
                    RecipientAssignmentId = table.Column<Guid>(type: "uuid", nullable: false),
                    RecipientGeneration = table.Column<long>(type: "bigint", nullable: false),
                    AssignedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CandidateId = table.Column<Guid>(type: "uuid", nullable: true),
                    SubmittedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Approved = table.Column<bool>(type: "boolean", nullable: true),
                    DecidedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    WithdrawnAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    InvalidatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrganizationPublications", x => x.Id);
                    table.CheckConstraint("DistinctPublicationRoles", "\"PublisherId\" <> \"ReviewerId\" AND \"PublisherId\" <> \"RecipientId\"\nAND \"ReviewerId\" <> \"RecipientId\"");
                    table.CheckConstraint("PublicationLifecycle", "(\"CandidateId\" IS NULL) = (\"SubmittedAt\" IS NULL)\nAND (\"Approved\" IS NULL) = (\"DecidedAt\" IS NULL)\nAND (\"DecidedAt\" IS NULL OR \"SubmittedAt\" IS NOT NULL)\nAND \"Version\" > 0");
                    table.ForeignKey(
                        name: "FK_OrganizationPublications_OrganizationSpaceBindings_BindingId",
                        column: x => x.BindingId,
                        principalTable: "OrganizationSpaceBindings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "OrganizationPublisherProfiles",
                columns: table => new
                {
                    BindingId = table.Column<Guid>(type: "uuid", nullable: false),
                    ServerId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SourceRevision = table.Column<Guid>(type: "uuid", nullable: false),
                    NodeId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrganizationPublisherProfiles", x => new { x.BindingId, x.ServerId });
                    table.ForeignKey(
                        name: "FK_OrganizationPublisherProfiles_OrganizationSpaceBindings_Bin~",
                        column: x => x.BindingId,
                        principalTable: "OrganizationSpaceBindings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "OrganizationPublicationChanges",
                columns: table => new
                {
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    OperationId = table.Column<Guid>(type: "uuid", nullable: false),
                    PublicationId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    Action = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    IntentDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    RecordedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrganizationPublicationChanges", x => new { x.ActorId, x.OperationId });
                    table.ForeignKey(
                        name: "FK_OrganizationPublicationChanges_OrganizationPublications_Pub~",
                        column: x => x.PublicationId,
                        principalTable: "OrganizationPublications",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationPublicationChanges_PublicationId_Version",
                table: "OrganizationPublicationChanges",
                columns: new[] { "PublicationId", "Version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationPublications_BindingId_ServerId_RecipientId",
                table: "OrganizationPublications",
                columns: new[] { "BindingId", "ServerId", "RecipientId" },
                unique: true,
                filter: "\"WithdrawnAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationPublications_CandidateId",
                table: "OrganizationPublications",
                column: "CandidateId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationPublications_PublisherId_WithdrawnAt",
                table: "OrganizationPublications",
                columns: new[] { "PublisherId", "WithdrawnAt" });

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationPublications_RecipientId_WithdrawnAt",
                table: "OrganizationPublications",
                columns: new[] { "RecipientId", "WithdrawnAt" });

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationPublications_ReviewerId_WithdrawnAt",
                table: "OrganizationPublications",
                columns: new[] { "ReviewerId", "WithdrawnAt" });

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationPublisherProfiles_NodeId",
                table: "OrganizationPublisherProfiles",
                column: "NodeId");

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationPublisherProfiles_Revision",
                table: "OrganizationPublisherProfiles",
                column: "Revision",
                unique: true);

            // Activation is a database-issued version, separate from the
            // operator's profile reference. Removing and recreating the same
            // profile, or restoring a prior value, cannot reapprove it.
            migrationBuilder.Sql("""
                CREATE FUNCTION korat_publication_profile_revision() RETURNS trigger
                LANGUAGE plpgsql AS $profile$
                BEGIN
                    NEW."Revision" := gen_random_uuid();
                    RETURN NEW;
                END
                $profile$;
                CREATE TRIGGER korat_profile_revision
                BEFORE INSERT OR UPDATE ON "OrganizationPublisherProfiles"
                FOR EACH ROW EXECUTE FUNCTION korat_publication_profile_revision();

                CREATE FUNCTION korat_retire_publisher_profile() RETURNS trigger
                LANGUAGE plpgsql AS $retire$
                BEGIN
                    IF TG_OP = 'DELETE' OR ROW(OLD."Id", OLD."Kind", OLD."SpaceId")
                        IS DISTINCT FROM ROW(NEW."Id", NEW."Kind", NEW."SpaceId") THEN
                        DELETE FROM "OrganizationPublisherProfiles" WHERE "NodeId" = OLD."Id";
                    END IF;
                    RETURN NULL;
                END
                $retire$;
                CREATE TRIGGER korat_profile_node
                AFTER DELETE OR UPDATE OF "Id", "Kind", "SpaceId" ON "Nodes"
                FOR EACH ROW EXECUTE FUNCTION korat_retire_publisher_profile();
                """);

            // A suspend/resume or ownership round trip may not alter any
            // directory row. Mark only affected policies stale, preserving
            // the decision and letting the manager withdraw the old policy.
            migrationBuilder.Sql("""
                CREATE FUNCTION korat_invalidate_publication_actor() RETURNS trigger
                LANGUAGE plpgsql AS $actor$
                DECLARE
                    account uuid;
                    login uuid;
                BEGIN
                    IF TG_TABLE_NAME = 'User' THEN
                        IF TG_OP = 'UPDATE' AND ROW(OLD."Id", OLD."Status")
                            IS NOT DISTINCT FROM ROW(NEW."Id", NEW."Status") THEN RETURN NULL; END IF;
                        account := OLD."Id";
                    ELSE
                        IF OLD."Provider" <> 'KoratSso' THEN RETURN NULL; END IF;
                        IF TG_OP = 'UPDATE' AND ROW(OLD."Id", OLD."UserId", OLD."Provider", OLD."ProviderUserId")
                            IS NOT DISTINCT FROM ROW(NEW."Id", NEW."UserId", NEW."Provider", NEW."ProviderUserId")
                            THEN RETURN NULL; END IF;
                        account := OLD."UserId";
                        login := OLD."Id";
                    END IF;
                    UPDATE "OrganizationPublications" p SET "InvalidatedAt" = statement_timestamp()
                    FROM "OrganizationSpaceBindings" b
                    WHERE p."BindingId" = b."Id" AND b."DetachedAt" IS NULL
                      AND p."WithdrawnAt" IS NULL AND p."InvalidatedAt" IS NULL
                      AND account IN (b."OwnerId", p."PublisherId", p."ReviewerId", p."RecipientId")
                      AND (login IS NULL OR b."OwnerLoginId" = login OR EXISTS (
                            SELECT 1 FROM "OrganizationSpaceInvitations" i
                            WHERE i."RecipientLoginId" = login AND i."BindingId" = b."Id"
                            AND i."Id" IN (p."PublisherAssignmentId", p."ReviewerAssignmentId", p."RecipientAssignmentId")));
                    RETURN NULL;
                END
                $actor$;
                CREATE TRIGGER korat_publication_account
                AFTER DELETE OR UPDATE OF "Id", "Status" ON "User"
                FOR EACH ROW EXECUTE FUNCTION korat_invalidate_publication_actor();
                CREATE TRIGGER korat_publication_link
                AFTER DELETE OR UPDATE OF "Id", "UserId", "Provider", "ProviderUserId" ON "ExternalLogin"
                FOR EACH ROW EXECUTE FUNCTION korat_invalidate_publication_actor();

                CREATE FUNCTION korat_invalidate_publication_owner() RETURNS trigger
                LANGUAGE plpgsql AS $owner$
                DECLARE
                    affected text;
                    added text;
                BEGIN
                    IF TG_TABLE_NAME = 'Spaces' THEN
                        IF NEW."OwnerUserId" IS NOT DISTINCT FROM OLD."OwnerUserId" THEN RETURN NULL; END IF;
                        affected := OLD."Id";
                    ELSE
                        IF TG_OP = 'UPDATE' AND ROW(OLD."Role", OLD."UserId", OLD."SpaceId")
                            IS NOT DISTINCT FROM ROW(NEW."Role", NEW."UserId", NEW."SpaceId")
                            THEN RETURN NULL; END IF;
                        IF TG_OP <> 'INSERT' AND OLD."Role" = 'Owner' THEN affected := OLD."SpaceId"; END IF;
                        IF TG_OP <> 'DELETE' AND NEW."Role" = 'Owner' THEN added := NEW."SpaceId"; END IF;
                        IF affected IS NULL AND added IS NULL THEN RETURN NULL; END IF;
                    END IF;
                    UPDATE "OrganizationPublications" p SET "InvalidatedAt" = statement_timestamp()
                    FROM "OrganizationSpaceBindings" b WHERE p."BindingId" = b."Id"
                        AND b."SpaceId" IN (affected, added) AND b."DetachedAt" IS NULL
                        AND p."WithdrawnAt" IS NULL AND p."InvalidatedAt" IS NULL;
                    RETURN NULL;
                END
                $owner$;
                CREATE TRIGGER korat_publication_owner
                AFTER UPDATE OF "OwnerUserId" ON "Spaces"
                FOR EACH ROW EXECUTE FUNCTION korat_invalidate_publication_owner();
                CREATE TRIGGER korat_publication_owner_role
                AFTER INSERT OR DELETE OR UPDATE OF "SpaceId", "Role", "UserId" ON "SpaceMembers"
                FOR EACH ROW EXECUTE FUNCTION korat_invalidate_publication_owner();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "OrganizationPublications", "OrganizationPublisherProfiles" IN ACCESS EXCLUSIVE MODE;
                DO $rollback$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "OrganizationPublications" p
                        JOIN "OrganizationSpaceBindings" b ON b."Id" = p."BindingId"
                        WHERE p."WithdrawnAt" IS NULL AND b."DetachedAt" IS NULL) THEN
                        RAISE EXCEPTION 'Withdraw publications or detach the shared Spaces before rollback';
                    END IF;
                    IF EXISTS (SELECT 1 FROM "OrganizationPublisherProfiles") THEN
                        RAISE EXCEPTION 'Remove publisher profile registrations before rollback';
                    END IF;
                END
                $rollback$;
                DROP TRIGGER korat_publication_owner_role ON "SpaceMembers";
                DROP TRIGGER korat_publication_owner ON "Spaces";
                DROP FUNCTION korat_invalidate_publication_owner();
                DROP TRIGGER korat_publication_link ON "ExternalLogin";
                DROP TRIGGER korat_publication_account ON "User";
                DROP FUNCTION korat_invalidate_publication_actor();
                DROP TRIGGER korat_profile_node ON "Nodes";
                DROP FUNCTION korat_retire_publisher_profile();
                DROP TRIGGER korat_profile_revision ON "OrganizationPublisherProfiles";
                DROP FUNCTION korat_publication_profile_revision();
                """);
            migrationBuilder.DropTable(
                name: "OrganizationPublicationChanges");

            migrationBuilder.DropTable(
                name: "OrganizationPublisherProfiles");

            migrationBuilder.DropTable(
                name: "OrganizationPublications");
        }
    }
}
