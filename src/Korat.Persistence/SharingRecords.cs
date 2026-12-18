using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// Historical bindings survive a detach. A fresh attachment always gets a new ID.
// None of these rows makes the recipient an owner, a service consumer or a grantee.
internal sealed class SharingBinding
{
    public Guid Id { get; set; }
    public Guid OrganizationId { get; set; }
    public required string SpaceId { get; set; }
    public Guid OwnerId { get; set; }
    public Guid OwnerLoginId { get; set; }
    public long OwnerGeneration { get; set; }
    public long AdministrationEpoch { get; set; }
    public DateTimeOffset? DetachedAt { get; set; }

    public static void Configure(ModelBuilder model)
    {
        model.Entity<OrganizationSsoAuthority>(b =>
        {
            b.ToTable("OrganizationSsoAuthority", t => t.HasCheckConstraint("SingleAuthority", "\"Id\" = 1"));
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.Issuer).HasMaxLength(256);
        });
        model.Entity<SharingBinding>(b =>
        {
            b.ToTable("OrganizationSpaceBindings");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.SpaceId).HasMaxLength(64);
            b.Property(x => x.DetachedAt).IsConcurrencyToken();
            b.HasOne<SpaceRecord>().WithMany().HasForeignKey(x => x.SpaceId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<OrganizationRecord>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.SpaceId).IsUnique().HasFilter("\"DetachedAt\" IS NULL");
        });
        model.Entity<SharingInvitation>(b =>
        {
            b.ToTable("OrganizationSpaceInvitations");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.HasOne<SharingBinding>().WithMany().HasForeignKey(x => x.BindingId).OnDelete(DeleteBehavior.Restrict);
            b.Property(x => x.AcceptedAt).IsConcurrencyToken();
            b.Property(x => x.ClosedAt).IsConcurrencyToken();
            b.HasIndex(x => new { x.BindingId, x.RecipientId }).IsUnique().HasFilter("\"ClosedAt\" IS NULL");
            b.HasIndex(x => new { x.RecipientId, x.ClosedAt });
            b.HasIndex(x => new { x.BindingId, x.ClosedAt, x.Id })
                .HasFilter("\"ClosedAt\" IS NOT NULL");
        });
        model.Entity<SharingChange>(b =>
        {
            b.ToTable("OrganizationSharingChanges");
            b.HasKey(x => new { x.ActorId, x.OperationId });
            b.Property(x => x.Action).HasMaxLength(32);
            b.Property(x => x.IntentDigest).HasMaxLength(64);
            b.HasOne<SharingBinding>().WithMany().HasForeignKey(x => x.BindingId).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.BindingId, x.RecordedAt });
            b.HasIndex(x => new { x.BindingId, x.InvitationId })
                .HasFilter("\"Action\" = 'revoke'");
        });
    }
}

// One browser SSO scheme for all local accounts on this installation.
// Changing both configuration values must not reassign an existing subject.
internal sealed class OrganizationSsoAuthority
{
    public int Id { get; set; } = 1;
    public required string Issuer { get; set; }
}

internal sealed class SharingInvitation
{
    public Guid Id { get; set; }
    public Guid BindingId { get; set; }
    public Guid RecipientId { get; set; }
    public Guid RecipientLoginId { get; set; }
    public long? MemberGeneration { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? AcceptedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }

    public bool IsOpen(DateTimeOffset now) => ClosedAt is null && (AcceptedAt is not null || ExpiresAt > now);
}

// The binding fixes the organization, Space and owner for the entire lifetime
// of a change. Audit intent and replay key commit with the state, not afterwards.
internal sealed class SharingChange
{
    public Guid ActorId { get; set; }
    public Guid OperationId { get; set; }
    public required string IntentDigest { get; set; }
    public required string Action { get; set; }
    public Guid BindingId { get; set; }
    public Guid? InvitationId { get; set; }
    public Guid? RecipientId { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
}
