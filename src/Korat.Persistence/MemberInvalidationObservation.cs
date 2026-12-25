using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// Latest non-terminal verification. This is a display hint, never a decision:
// completion is owned by the activation, even when its queue row is gone.
public sealed class MemberInvalidationObservation
{
    public Guid ActivationId { get; init; }
    public Guid OrganizationId { get; init; }
    public DateTimeOffset CheckedAt { get; set; }
    public bool HistoryIncomplete { get; set; }
    public required string Reason { get; set; }

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<MemberInvalidationObservation>(b =>
        {
            b.ToTable("MemberInvalidationObservations", t =>
            {
                t.HasCheckConstraint("MemberObservationReason",
                    "\"Reason\" IN ('history', 'confirmation', 'timeout', 'checking')");
                t.HasCheckConstraint("MemberObservationTime", """isfinite("CheckedAt")""");
            });
            b.HasKey(x => x.ActivationId);
            b.Property(x => x.ActivationId).ValueGeneratedNever();
            b.Property(x => x.HistoryIncomplete).HasDefaultValue(false);
            b.HasOne<MemberActivation>().WithOne()
                .HasForeignKey<MemberInvalidationObservation>(x => x.ActivationId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<OrganizationRecord>().WithMany()
                .HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
