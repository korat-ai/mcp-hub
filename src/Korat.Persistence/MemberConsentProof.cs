using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// Historical receipts may predate these independent replay checks. Persist
// only the account- and application-scoped digests, never the OAuth inputs.
public sealed class MemberConsentProof
{
    public Guid AttemptId { get; init; }
    public required string StateDigest { get; init; }
    public required string ChallengeDigest { get; init; }

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<MemberConsentProof>(b =>
        {
            b.ToTable("MemberConsentProofs", t => t.HasCheckConstraint("MemberConsentProofDigests", """
                "StateDigest" COLLATE "C" ~ '^[0-9A-F]{64}$'
                AND "ChallengeDigest" COLLATE "C" ~ '^[0-9A-F]{64}$'
                """));
            b.HasKey(x => x.AttemptId);
            b.Property(x => x.AttemptId).ValueGeneratedNever();
            b.HasOne<MemberConsentDecision>().WithOne()
                .HasForeignKey<MemberConsentProof>(x => x.AttemptId).OnDelete(DeleteBehavior.Restrict);
            b.Property(x => x.StateDigest).HasMaxLength(64);
            b.Property(x => x.ChallengeDigest).HasMaxLength(64);
            b.HasIndex(x => x.StateDigest);
            b.HasIndex(x => x.ChallengeDigest);
        });
    }
}
