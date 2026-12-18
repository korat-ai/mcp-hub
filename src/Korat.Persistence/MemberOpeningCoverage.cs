using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// Only an activation observed from issuance can attest to zero openings.
// Revocation rotates the activation's version, never this original binding.
public sealed class MemberOpeningCoverage
{
    public Guid ActivationId { get; init; }
    public required string GrantId { get; init; }
    public Guid ActivationVersion { get; init; }
    public long HandleCount { get; init; }

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<MemberOpeningCoverage>(b =>
        {
            b.ToTable("MemberOpeningCoverages", t =>
                t.HasCheckConstraint("MemberOpeningHandleCount", "\"HandleCount\" >= 0"));
            b.HasKey(x => x.ActivationId);
            b.Property(x => x.ActivationId).ValueGeneratedNever();
            b.Property(x => x.GrantId).HasMaxLength(64);
            b.HasOne<MemberActivation>().WithMany()
                .HasForeignKey(x => new { x.ActivationId, x.GrantId })
                .HasPrincipalKey(x => new { x.Id, x.GrantId })
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
