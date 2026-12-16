using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// One original delivery registration per opening. No row means unknown history.
// A block prevents installation; a drain confirms the started receiver returned.
public sealed class MemberReceiverStop
{
    public required string Handle { get; init; }
    public Guid ReceiverId { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? BlockedAt { get; init; }
    public DateTimeOffset? DrainedAt { get; init; }

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<MemberReceiverStop>(b =>
        {
            b.ToTable("MemberReceiverStops", t => t.HasCheckConstraint("MemberReceiverStopState", """
                "ReceiverId" <> '00000000-0000-0000-0000-000000000000'
                AND ("StartedAt" IS NULL OR isfinite("StartedAt"))
                AND ("BlockedAt" IS NULL OR (isfinite("BlockedAt") AND "StartedAt" IS NULL))
                AND ("DrainedAt" IS NULL OR (isfinite("DrainedAt") AND "StartedAt" IS NOT NULL AND "DrainedAt" >= "StartedAt"))
                """));
            b.HasKey(x => x.Handle);
            b.Property(x => x.Handle).HasMaxLength(32);
            b.HasIndex(x => x.ReceiverId).IsUnique();
            b.HasOne<MemberHandleIntent>().WithOne()
                .HasForeignKey<MemberReceiverStop>(x => x.Handle).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
