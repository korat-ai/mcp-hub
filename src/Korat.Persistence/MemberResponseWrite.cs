using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// Only a covered opening starts at zero. An absent row leaves its history unknown.
public sealed class MemberResponseCoverage
{
    public required string Handle { get; init; }
    public long AttemptCount { get; init; }
}

// One reservation for one buffered server write. Its first return is the only
// outcome we can record, even if the original activation has since been retired.
public sealed class MemberResponseWrite
{
    public required string Handle { get; init; }
    public Guid AttemptId { get; init; }
    public Guid ActivationId { get; init; }
    public Guid ActivationVersion { get; init; }
    public required string GrantId { get; init; }
    public required string ConsumerId { get; init; }
    public required string Stamp { get; init; }
    public DateTimeOffset ReservedAt { get; init; }
    public DateTimeOffset? ConfirmedAt { get; init; }

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<MemberResponseCoverage>(b =>
        {
            b.ToTable("MemberResponseCoverages", t =>
                t.HasCheckConstraint("MemberResponseAttemptCount", "\"AttemptCount\" >= 0"));
            b.HasKey(x => x.Handle);
            b.Property(x => x.Handle).HasMaxLength(32);
            b.HasOne<MemberHandleIntent>().WithOne()
                .HasForeignKey<MemberResponseCoverage>(x => x.Handle).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<MemberResponseWrite>(b =>
        {
            b.ToTable("MemberResponseWrites", t => t.HasCheckConstraint("MemberResponseWriteIdentity", """
                "AttemptId" <> '00000000-0000-0000-0000-000000000000'
                AND "ActivationId" <> '00000000-0000-0000-0000-000000000000'
                AND "ActivationVersion" <> '00000000-0000-0000-0000-000000000000'
                AND btrim("ConsumerId") <> '' AND btrim("GrantId") <> ''
                AND isfinite("ReservedAt")
                AND ("ConfirmedAt" IS NULL OR (isfinite("ConfirmedAt") AND "ConfirmedAt" >= "ReservedAt"))
                """));
            b.HasKey(x => new { x.Handle, x.AttemptId });
            b.Property(x => x.Handle).HasMaxLength(32);
            b.Property(x => x.GrantId).HasMaxLength(64);
            b.Property(x => x.ConsumerId).HasMaxLength(64);
            b.Property(x => x.Stamp).HasMaxLength(64);
            b.HasOne<MemberResponseCoverage>().WithMany()
                .HasForeignKey(x => x.Handle).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
