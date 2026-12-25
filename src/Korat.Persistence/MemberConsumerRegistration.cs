using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// Durable lookup for a consumer's original openings. Closing the lookup is
// independent of receiver state. Older openings have no registration.
public sealed class MemberConsumerRegistration
{
    public required string Handle { get; init; }
    public required string ConsumerId { get; init; }
    public Guid ReceiverId { get; init; }
    public bool Closed { get; init; }

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<MemberConsumerRegistration>(b =>
        {
            b.ToTable("MemberConsumerRegistrations", t => t.HasCheckConstraint("MemberConsumerRegistrationIdentity", """
                "Handle" COLLATE "C" ~ '^[0-9A-F]{32}$'
                AND btrim("ConsumerId") <> ''
                AND "ReceiverId" <> '00000000-0000-0000-0000-000000000000'
                """));
            b.HasKey(x => x.Handle);
            b.Property(x => x.Handle).HasMaxLength(32);
            b.Property(x => x.ConsumerId).HasMaxLength(64);
            b.HasIndex(x => x.ReceiverId).IsUnique();
            b.HasIndex(x => new { x.ConsumerId, x.Handle }).HasFilter("NOT \"Closed\"");
            b.HasOne<MemberHandleIntent>().WithOne()
                .HasForeignKey<MemberConsumerRegistration>(x => x.Handle).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
