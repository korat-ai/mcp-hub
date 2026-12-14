using Korat.Domain.Auth;
using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// One connector and issuer per organization in the first version. The scoped graph is
// checked as an aggregate. Keep principals individually addressable for live admission.
internal sealed class OrganizationRecord
{
    public Guid Id { get; set; }
    public long PolicyRevision { get; set; }
    public string? DisplayName { get; set; }
    public required string StateJson { get; set; }
    public List<OrganizationMemberRecord> Members { get; } = [];

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<OrganizationRecord>(b =>
        {
            b.ToTable("Organizations");
            b.HasKey(o => o.Id);
            b.Property(o => o.Id).ValueGeneratedNever();
            b.Property(o => o.PolicyRevision).IsConcurrencyToken();
            b.Property(o => o.DisplayName).HasMaxLength(100);
            b.Property(o => o.StateJson).HasColumnType("jsonb");
        });
        model.Entity<OrganizationMemberRecord>(b =>
        {
            b.ToTable("OrganizationMembers");
            b.HasKey(m => new { m.OrganizationId, m.UserId });
            b.Property(m => m.UserId).HasConversion(id => id.Value, v => new UserId(v));
            b.HasOne<User>().WithMany().HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<OrganizationRecord>().WithMany(o => o.Members).HasForeignKey(m => m.OrganizationId);
            b.Property(m => m.Subject).HasMaxLength(256);
            b.Property(m => m.ObjectId).HasMaxLength(256);
            b.HasIndex(m => new { m.OrganizationId, m.Subject }).IsUnique();
            b.HasIndex(m => new { m.OrganizationId, m.ObjectId }).IsUnique();
            b.Property(m => m.MemberJson).HasColumnType("jsonb");
        });
        model.Entity<DirectoryReceipt>(b =>
        {
            b.ToTable("DirectoryReceipts");
            b.HasKey(x => new { x.OrganizationId, x.OperationId });
            b.HasOne<OrganizationRecord>().WithMany().HasForeignKey(x => x.OrganizationId);
            b.HasIndex(x => new { x.OrganizationId, x.InvalidationPending, x.PolicyRevision });
            b.Property(x => x.Action).HasMaxLength(64);
            b.Property(x => x.IntentDigest).HasMaxLength(64);
        });
    }
}

internal sealed class OrganizationMemberRecord
{
    public Guid OrganizationId { get; set; }
    public UserId UserId { get; set; }
    public required string Subject { get; set; }
    public string? ObjectId { get; set; }
    public required string MemberJson { get; set; }
}

// Durable operation receipt and audit intent. A dispatcher can re-read pending changes
// after a restart and acknowledge only after all affected consumers are fenced.
internal sealed class DirectoryReceipt
{
    public Guid OrganizationId { get; set; }
    public Guid OperationId { get; set; }
    public long PolicyRevision { get; set; }
    public required string Action { get; set; }
    public required string IntentDigest { get; set; }
    public Guid? ActorUserId { get; set; }
    public Guid? TargetUserId { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
    public bool InvalidationPending { get; set; }
}
