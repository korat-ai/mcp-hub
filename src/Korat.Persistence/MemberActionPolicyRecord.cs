using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// One decision per issued member grant. Only the explicit grant initializer may
// create a service-wide row without an observation stamp.
public sealed class MemberActionPolicyRecord
{
    public Guid ActivationId { get; init; }
    public required string GrantId { get; init; }
    public Guid ActivationVersion { get; init; }
    public Guid OrganizationId { get; init; }
    public Guid AccountId { get; init; }
    public Guid OwnerId { get; init; }
    public required string ClientId { get; init; }
    public required string ConsumerId { get; init; }
    public required string SpaceId { get; init; }
    public required string ServerId { get; init; }
    public Guid PublicationId { get; init; }
    public Guid SourceRevision { get; init; }
    public Guid ExecutionBinding { get; init; }

    public Guid Revision { get; set; }
    public int FormatVersion { get; set; }
    public required string Mode { get; set; }
    public string? Stamp { get; set; }
    public byte[]? Rules { get; set; }

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<MemberActionPolicyRecord>(b =>
        {
            // Count, up to 10,000 length/generation pairs, and 8 MiB of UTF-8 names.
            b.ToTable("MemberActionPolicies", t => t.HasCheckConstraint("MemberActionPolicyState", """
                "FormatVersion" = 1 AND "Revision" <> '00000000-0000-0000-0000-000000000000'
                AND ("Stamp" IS NULL OR "Stamp" COLLATE "C" ~ '^[0-9A-F]{64}$')
                AND (("Mode" = 'serviceWide' AND "Rules" IS NULL)
                    OR ("Mode" = 'restricted' AND "Stamp" IS NOT NULL
                        AND "Rules" IS NOT NULL AND octet_length("Rules") BETWEEN 4 AND 8588612))
                """));
            b.HasKey(x => x.ActivationId);
            b.Property(x => x.ActivationId).ValueGeneratedNever();
            b.Property(x => x.Revision).IsConcurrencyToken();
            b.HasIndex(x => x.Revision).IsUnique();
            b.Property(x => x.GrantId).HasMaxLength(64);
            b.Property(x => x.ClientId).HasMaxLength(100);
            b.Property(x => x.SpaceId).HasMaxLength(64);
            b.Property(x => x.ServerId).HasMaxLength(64);
            b.Property(x => x.Mode).HasMaxLength(16);
            b.Property(x => x.Stamp).HasMaxLength(64);
            b.HasOne<MemberActivation>().WithMany()
                .HasForeignKey(x => new { x.ActivationId, x.GrantId })
                .HasPrincipalKey(x => new { x.Id, x.GrantId })
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}

// Durable retry identity. No action names, rules, observation or audit payload.
public sealed class MemberActionDecisionReceipt
{
    public Guid OrganizationId { get; init; }
    public Guid OwnerId { get; init; }
    public Guid OperationId { get; init; }
    public Guid ActivationId { get; init; }
    public required string GrantId { get; init; }
    public required string Fingerprint { get; init; }
    public Guid PreviousRevision { get; init; }
    public Guid Revision { get; init; }
    public DateTimeOffset RecordedAt { get; init; }

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<MemberActionDecisionReceipt>(b =>
        {
            b.ToTable("MemberActionDecisionReceipts", t => t.HasCheckConstraint("MemberActionReceiptIdentity", """
                "OperationId" <> '00000000-0000-0000-0000-000000000000'
                AND "Fingerprint" COLLATE "C" ~ '^[0-9A-F]{64}$'
                AND "Revision" <> "PreviousRevision" AND isfinite("RecordedAt")
                """));
            b.HasKey(x => new { x.OrganizationId, x.OwnerId, x.OperationId });
            b.Property(x => x.GrantId).HasMaxLength(64);
            b.Property(x => x.Fingerprint).HasMaxLength(64);
            b.HasIndex(x => x.Revision).IsUnique();
            b.HasIndex(x => x.PreviousRevision).IsUnique();
            b.HasOne<MemberActivation>().WithMany()
                .HasForeignKey(x => new { x.ActivationId, x.GrantId })
                .HasPrincipalKey(x => new { x.Id, x.GrantId })
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
