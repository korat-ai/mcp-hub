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
