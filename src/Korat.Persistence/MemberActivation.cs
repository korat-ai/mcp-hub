using Korat.Domain;
using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// Permanent consumption marker. The request retains the reviewed target and
// identity, while this record pins the fresh decision and one assignment path.
// OpenIddict identifiers are historical references, never cascading keys.
public sealed class MemberActivation
{
    // Confirmed access has no calendar deadline. Its request still has one.
    // Access confirmed by an earlier version ends together with its request.
    public static readonly DateTimeOffset UntilRevoked = DateTimeOffset.MaxValue;

    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid RequestId { get; init; }
    public Guid ApprovedVersion { get; init; }
    public Guid ConsentRevision { get; init; }
    public required string AuthorizationId { get; init; }
    public required string GrantId { get; init; }
    public Guid AssignmentId { get; init; }
    public Guid AccountId { get; init; }
    public long MemberGeneration { get; init; }
    public DateTimeOffset PathExpiresAt { get; init; }
    public DateTimeOffset IssuedAt { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevocationReason { get; set; }
    public DateTimeOffset? InvalidationCompletedAt { get; set; }
    public Guid Version { get; set; } = Guid.NewGuid();

    public bool LastsAsIssued(MemberServiceRequest request) =>
        ExpiresAt == UntilRevoked || ExpiresAt == request.ExpiresAt;

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<MemberActivation>(b =>
        {
            b.ToTable("MemberActivations", t =>
            {
                t.HasCheckConstraint("MemberActivationLifetime", """
                    "MemberGeneration" > 0 AND "IssuedAt" < "ExpiresAt" AND "IssuedAt" < "PathExpiresAt"
                    AND ("RevokedAt" IS NULL) = ("RevocationReason" IS NULL)
                    AND ("RevokedAt" IS NULL OR ("RevokedAt" >= "IssuedAt" AND btrim("RevocationReason") <> ''))
                    """);
                t.HasCheckConstraint("MemberActivationIdentity", """
                    btrim("GrantId") <> '' AND btrim("AuthorizationId") <> ''
                    """);
                t.HasCheckConstraint("MemberActivationInvalidation", """
                    "InvalidationCompletedAt" IS NULL OR ("RevokedAt" IS NOT NULL AND "InvalidationCompletedAt" >= "RevokedAt")
                    """);
            });
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.Version).IsConcurrencyToken();
            b.Property(x => x.GrantId).HasMaxLength(64);
            b.Property(x => x.RevocationReason).HasMaxLength(64);
            b.HasIndex(x => x.RequestId).IsUnique();
            b.HasIndex(x => new { x.AssignmentId, x.IssuedAt, x.Id });
            b.HasIndex(x => x.ConsentRevision).IsUnique();
            b.HasIndex(x => x.AuthorizationId).IsUnique();
            b.HasIndex(x => x.GrantId).IsUnique();
            b.HasIndex(x => new { x.RevokedAt, x.Id })
                .HasFilter("\"RevokedAt\" IS NOT NULL AND \"InvalidationCompletedAt\" IS NULL");
            b.HasOne<MemberServiceRequest>().WithMany()
                .HasForeignKey(x => x.RequestId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<MemberConsentDecision>().WithMany()
                .HasForeignKey(x => x.ConsentRevision).HasPrincipalKey(x => x.Revision)
                .OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<GrantRecord>(b =>
        {
            // Require the original discriminator in tracked UPDATE/DELETE
            // predicates, including status-only updates by detached callers.
            b.Property(x => x.MemberActivationId).IsConcurrencyToken();
            b.ToTable("Grants", t => t.HasCheckConstraint("MemberGrantOrigin",
                "\"MemberActivationId\" IS NULL OR \"CreatedFromAccessRequestId\" IS NULL"));
            b.HasOne<MemberActivation>().WithMany()
                .HasForeignKey(x => new { x.MemberActivationId, x.Id })
                .HasPrincipalKey(x => new { x.Id, x.GrantId })
                .OnDelete(DeleteBehavior.Restrict);
            // The migration uses this key for a deferred reverse FK at commit.
            // Id is already the primary key, so legacy rows are always valid.
            b.HasIndex(x => new { x.MemberActivationId, x.Id }).IsUnique();
            // Legacy grants may already have duplicates. Leave their existing
            // admission policy and data untouched, even for a shared consumer.
            b.HasIndex(x => new { x.SpaceId, x.ConsumerId, x.McpServerId })
                .IsUnique().HasDatabaseName("UX_Grants_ActiveMember")
                .HasFilter($"\"MemberActivationId\" IS NOT NULL AND \"Status\" = '{GrantStatus.Active}'");
        });
    }
}
