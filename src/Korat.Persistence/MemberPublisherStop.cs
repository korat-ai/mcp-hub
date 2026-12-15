using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// One local publisher installation per accepted backend. Keep the original
// binding through revocation, even after the live session disappears.
public sealed class MemberPublisherStop
{
    public required string SessionId { get; init; }
    public required string SpaceId { get; init; }
    public required string ServerId { get; init; }
    public required string PublisherNodeId { get; init; }
    public Guid Epoch { get; init; }
    public Guid LeaseId { get; init; }
    public required string Handle { get; init; }
    public required string ConsumerId { get; init; }
    public required string GrantId { get; init; }
    public Guid ActivationId { get; init; }
    public Guid ActivationVersion { get; init; }
    public Guid ExecutionBinding { get; init; }
    public required string DefinitionDigest { get; init; }
    public DateTimeOffset ReservedAt { get; init; }
    public DateTimeOffset? ConfirmedAt { get; init; }

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<MemberPublisherStop>(b =>
        {
            b.ToTable("MemberPublisherStops", t => t.HasCheckConstraint("MemberPublisherStopIdentity", """
                "Epoch" <> '00000000-0000-0000-0000-000000000000'
                AND "LeaseId" <> '00000000-0000-0000-0000-000000000000'
                AND "PublisherNodeId" COLLATE "C" ~ '^[0-9a-fA-F]{32}$'
                AND btrim("SpaceId") <> '' AND btrim("ServerId") <> ''
                AND ("ConfirmedAt" IS NULL OR "ConfirmedAt" >= "ReservedAt")
                """));
            b.HasKey(x => x.SessionId);
            b.Property(x => x.SessionId).HasMaxLength(32);
            b.Property(x => x.SpaceId).HasMaxLength(64);
            b.Property(x => x.ServerId).HasMaxLength(64);
            b.Property(x => x.PublisherNodeId).HasMaxLength(32);
            b.Property(x => x.Handle).HasMaxLength(32);
            b.Property(x => x.ConsumerId).HasMaxLength(64);
            b.Property(x => x.GrantId).HasMaxLength(64);
            b.Property(x => x.DefinitionDigest).HasMaxLength(32);
            b.HasOne<MemberSessionReceipt>().WithOne()
                .HasForeignKey<MemberPublisherStop>(x => x.SessionId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
