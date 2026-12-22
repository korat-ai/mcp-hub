using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// Latest durable GET stream marker for a reserved backend session.
public sealed class MemberToolStream
{
    public required string SessionId { get; init; }
    public Guid StreamId { get; set; }
    public bool Connected { get; set; }

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<MemberToolStream>(b =>
        {
            b.ToTable("MemberToolStreams", t => t.HasCheckConstraint("MemberToolStreamIdentity", """
                "SessionId" COLLATE "C" ~ '^[0-9a-f]{32}$'
                AND "StreamId" <> '00000000-0000-0000-0000-000000000000'
                """));
            b.HasKey(x => x.SessionId);
            b.Property(x => x.SessionId).HasMaxLength(32);
            b.HasOne<MemberSessionReceipt>().WithOne()
                .HasForeignKey<MemberToolStream>(x => x.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}

// A durable continuity gap for a session and the stream last known before the gap.
// Guid.Empty records a failure before any stream was successfully registered.
public sealed class MemberToolStreamGap
{
    public required string SessionId { get; init; }
    public Guid StreamId { get; init; }

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<MemberToolStreamGap>(b =>
        {
            b.ToTable("MemberToolStreamGaps", t => t.HasCheckConstraint("MemberToolStreamGapIdentity", """
                "SessionId" COLLATE "C" ~ '^[0-9a-f]{32}$'
                """));
            b.HasKey(x => new { x.SessionId, x.StreamId });
            b.Property(x => x.SessionId).HasMaxLength(32);
            b.Property(x => x.StreamId).ValueGeneratedNever();
            b.HasOne<MemberSessionReceipt>().WithMany()
                .HasForeignKey(x => x.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
