using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// One scheduling entry per organization. Neither this index nor a work
// item is evidence of authority or of a successful shutdown.
public sealed class MemberInvalidationSchedule
{
    public Guid OrganizationId { get; set; }
    public DateTimeOffset DueAt { get; set; }
}

public sealed class MemberInvalidationProgress
{
    public Guid ActivationId { get; set; }
    public Guid OrganizationId { get; set; }
    // While claimed, DueAt is the lease expiry. Reclaiming changes ClaimId,
    // fencing a late save by the previous worker.
    public DateTimeOffset DueAt { get; set; }
    public Guid? ClaimId { get; set; }
    public bool BackendNext { get; set; }
    public bool RegistryDone { get; set; }
    public bool BackendDone { get; set; }
    public Guid? RegistryGeneration { get; set; }
    public long RegistryAfter { get; set; }
    public long RegistryThrough { get; set; }
    public string? BackendAfter { get; set; }
    public string? BackendThrough { get; set; }

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<MemberInvalidationSchedule>(b =>
        {
            b.ToTable("MemberInvalidationSchedules");
            b.HasKey(x => x.OrganizationId);
            b.Property(x => x.OrganizationId).ValueGeneratedNever();
            b.HasIndex(x => new { x.DueAt, x.OrganizationId });
        });

        model.Entity<MemberInvalidationProgress>(b =>
        {
            b.ToTable("MemberInvalidationProgress");
            b.HasKey(x => x.ActivationId);
            b.Property(x => x.ActivationId).ValueGeneratedNever();
            b.Property(x => x.ClaimId).IsConcurrencyToken();
            b.Property(x => x.BackendNext).HasDefaultValue(false);
            b.Property(x => x.RegistryDone).HasDefaultValue(false);
            b.Property(x => x.BackendDone).HasDefaultValue(false);
            b.Property(x => x.RegistryAfter).HasDefaultValue(0L);
            b.Property(x => x.RegistryThrough).HasDefaultValue(0L);
            b.Property(x => x.BackendAfter).HasMaxLength(64);
            b.Property(x => x.BackendThrough).HasMaxLength(64);
            b.HasIndex(x => new { x.OrganizationId, x.DueAt, x.ActivationId })
                .HasDatabaseName("IX_MemberInvalidationProgress_Organization_Due_Activation");
            b.HasOne<MemberActivation>().WithOne()
                .HasForeignKey<MemberInvalidationProgress>(x => x.ActivationId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<MemberInvalidationSchedule>().WithMany()
                .HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
