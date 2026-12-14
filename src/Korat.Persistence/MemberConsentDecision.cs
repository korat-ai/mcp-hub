using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// A receipt for one protected form, never an authorization or a grant. Keep
// registration and login identifiers as historical facts: deletion of either
// must neither be blocked nor remove the replay fence for a submitted form.
public sealed class MemberConsentDecision
{
    public Guid AttemptId { get; init; }
    public Guid Revision { get; init; }
    public Guid AccountId { get; init; }
    public Guid LoginId { get; init; }
    public required string ApplicationId { get; init; }
    public required string ApplicationVersion { get; init; }
    public required string RequestDigest { get; init; }
    public DateTimeOffset DecidedAt { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
    public bool Approved { get; init; }

    // A denial consumes the form without identifying any target.
    public Guid? OrganizationId { get; init; }
    public string? SpaceId { get; init; }
    public Guid? BindingId { get; init; }
    public Guid? AssignmentId { get; init; }
    public long? MemberGeneration { get; init; }
    public Guid? PublicationId { get; init; }
    public Guid? CandidateId { get; init; }
    public string? Fingerprint { get; init; }

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<MemberConsentDecision>(b =>
        {
            b.ToTable("MemberConsentDecisions", t =>
            {
                t.HasCheckConstraint("MemberConsentLifetime", "\"DecidedAt\" < \"ExpiresAt\"");
                t.HasCheckConstraint("MemberConsentSelection", """
                    num_nonnulls("OrganizationId", "SpaceId", "BindingId", "AssignmentId",
                        "MemberGeneration", "PublicationId", "CandidateId", "Fingerprint")
                    = CASE WHEN "Approved" THEN 8 ELSE 0 END AND (NOT "Approved" OR "MemberGeneration" > 0)
                    """);
            });
            b.HasKey(x => x.AttemptId);
            b.Property(x => x.AttemptId).ValueGeneratedNever();
            b.HasAlternateKey(x => x.Revision);
            b.HasIndex(x => new { x.AccountId, x.RequestDigest });
            b.Property(x => x.ApplicationVersion).HasMaxLength(50);
            b.Property(x => x.RequestDigest).HasMaxLength(64);
            b.Property(x => x.SpaceId).HasMaxLength(64);
            b.Property(x => x.Fingerprint).HasMaxLength(64);
        });
    }
}
