using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// Created only with a new registration. Missing coverage is not a zero count.
public sealed class MemberTransferCoverage
{
    public required string Handle { get; init; }
    public Guid ReceiverId { get; init; }
    public long AttemptCount { get; init; }
}

// No frame body is retained. A finished attempt records what happened at the
// original receiver, never whether a device saw the reply.
public sealed class MemberTransferAttempt
{
    public Guid AttemptId { get; init; }
    public required string Handle { get; init; }
    public Guid ReceiverId { get; init; }
    public required string SessionId { get; init; }
    public DateTimeOffset ReservedAt { get; init; }
    public DateTimeOffset? ClaimedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    public bool Withheld { get; init; }

    // All null for an ordinary transfer. Restricted claims and settlements
    // have separate witnesses so a previous writer cannot advance either.
    public Guid? ActionId { get; init; }
    public Guid? SourceReservationId { get; init; }
    public Guid? PublicationId { get; init; }
    public string? ReplyDigest { get; init; }
    public Guid? ActionClaimId { get; init; }
    public Guid? ActionFinishId { get; init; }

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<MemberTransferCoverage>(b =>
        {
            b.ToTable("MemberTransferCoverages", t =>
                t.HasCheckConstraint("MemberTransferAttemptCount", "\"AttemptCount\" >= 0"));
            b.HasKey(x => x.Handle);
            b.Property(x => x.Handle).HasMaxLength(32);
        });

        model.Entity<MemberTransferAttempt>(b =>
        {
            b.ToTable("MemberTransferAttempts", t => t.HasCheckConstraint("MemberTransferAttemptState", """
                "AttemptId" <> '00000000-0000-0000-0000-000000000000'
                AND isfinite("ReservedAt")
                AND ("ClaimedAt" IS NULL OR (isfinite("ClaimedAt") AND "ClaimedAt" >= "ReservedAt"))
                AND ("FinishedAt" IS NULL OR (isfinite("FinishedAt")
                    AND "FinishedAt" >= COALESCE("ClaimedAt", "ReservedAt")
                    AND ("ClaimedAt" IS NOT NULL OR "Withheld")))
                AND (NOT "Withheld" OR "FinishedAt" IS NOT NULL)
                """));
            b.HasKey(x => x.AttemptId);
            b.Property(x => x.AttemptId).ValueGeneratedNever();
            b.Property(x => x.Handle).HasMaxLength(32);
            b.Property(x => x.SessionId).HasMaxLength(32);
            b.Property(x => x.ReplyDigest).HasMaxLength(64);
            b.HasIndex(x => x.ActionId).IsUnique().HasFilter("\"ActionId\" IS NOT NULL");
            b.HasIndex(x => x.ActionClaimId).IsUnique().HasFilter("\"ActionClaimId\" IS NOT NULL");
            b.HasIndex(x => x.ActionFinishId).IsUnique().HasFilter("\"ActionFinishId\" IS NOT NULL");
            b.Property(x => x.Withheld).HasDefaultValue(false);
            b.HasOne<MemberTransferCoverage>().WithMany()
                .HasForeignKey(x => x.Handle).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
