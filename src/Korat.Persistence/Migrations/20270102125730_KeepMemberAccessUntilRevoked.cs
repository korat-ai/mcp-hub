using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Korat.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class KeepMemberAccessUntilRevoked : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "MemberRequestLifecycle",
                table: "MemberServiceRequests");

            migrationBuilder.AddCheckConstraint(
                name: "MemberRequestLifecycle",
                table: "MemberServiceRequests",
                sql: "\"ExpiresAt\" = \"SubmittedAt\" + interval '24 hours'\nAND \"Status\" IN ('pending', 'approved', 'denied', 'withdrawn', 'expired')\nAND (\"Status\" = 'withdrawn') = (\"WithdrawnAt\" IS NOT NULL)\nAND (\"WithdrawnAt\" IS NULL OR (\"WithdrawnAt\" >= coalesce(\"DecidedAt\", \"SubmittedAt\")\n    AND (\"WithdrawnAt\" < \"ExpiresAt\" OR \"DecidedAt\" IS NOT NULL)))\nAND (\"DecidedAt\" IS NULL) = (\"DecidedBy\" IS NULL)\nAND (\"DecidedAt\" IS NULL) = (\"ReviewedVersion\" IS NULL)\nAND (\"DecidedAt\" IS NULL OR (\"DecidedBy\" = \"OwnerId\" AND \"DecidedAt\" >= \"SubmittedAt\" AND \"DecidedAt\" < \"ExpiresAt\"))\nAND (\"Status\" <> 'pending' OR \"DecidedAt\" IS NULL)\nAND (\"Status\" NOT IN ('approved', 'denied') OR \"DecidedAt\" IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // An earlier version neither serves nor revokes access without an
            // expiry date. Refuse before changing anything, in one statement.
            migrationBuilder.Sql("""
                DO $rollback$
                BEGIN
                    LOCK TABLE "MemberServiceRequests", "MemberActivations" IN ACCESS EXCLUSIVE MODE;
                    IF current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'Member access rollback requires read committed isolation';
                    END IF;
                    IF EXISTS (SELECT FROM "MemberActivations" a JOIN "MemberServiceRequests" r ON r."Id" = a."RequestId"
                            WHERE a."ExpiresAt" <> r."ExpiresAt")
                        OR EXISTS (SELECT FROM "MemberServiceRequests" WHERE "WithdrawnAt" >= "ExpiresAt") THEN
                        RAISE EXCEPTION 'Preserve member access that lasts until revoked before rollback'
                            USING ERRCODE = '23514', CONSTRAINT = 'MemberAccessUntilRevoked';
                    END IF;

                    ALTER TABLE "MemberServiceRequests" DROP CONSTRAINT "MemberRequestLifecycle";
                    ALTER TABLE "MemberServiceRequests" ADD CONSTRAINT "MemberRequestLifecycle" CHECK (
                        "ExpiresAt" = "SubmittedAt" + interval '24 hours'
                        AND "Status" IN ('pending', 'approved', 'denied', 'withdrawn', 'expired')
                        AND ("Status" = 'withdrawn') = ("WithdrawnAt" IS NOT NULL)
                        AND ("WithdrawnAt" IS NULL OR ("WithdrawnAt" >= coalesce("DecidedAt", "SubmittedAt") AND "WithdrawnAt" < "ExpiresAt"))
                        AND ("DecidedAt" IS NULL) = ("DecidedBy" IS NULL)
                        AND ("DecidedAt" IS NULL) = ("ReviewedVersion" IS NULL)
                        AND ("DecidedAt" IS NULL OR ("DecidedBy" = "OwnerId" AND "DecidedAt" >= "SubmittedAt" AND "DecidedAt" < "ExpiresAt"))
                        AND ("Status" <> 'pending' OR "DecidedAt" IS NULL)
                        AND ("Status" NOT IN ('approved', 'denied') OR "DecidedAt" IS NOT NULL));
                END
                $rollback$;
                """);
        }
    }
}
