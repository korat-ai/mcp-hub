using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// One immutable role and audience assignment per policy. To change any role,
// audience or source, withdraw this policy and create a new one. Only timestamps,
// the submitted candidate, the single verdict and the concurrency counter advance.
public sealed class OrganizationPublication
{
    public Guid Id { get; init; }
    public Guid BindingId { get; init; }
    public required string ServerId { get; init; }
    public Guid SourceRevision { get; init; }
    public required string DefinitionDigest { get; init; }
    public required string Mode { get; init; }
    public Guid ExecutionBinding { get; init; }
    public string? PublisherNode { get; init; }

    public Guid PublisherId { get; init; }
    public Guid? PublisherAssignmentId { get; init; }
    public Guid PublisherPermissionId { get; init; }
    public long PublisherGeneration { get; init; }
    public Guid ReviewerId { get; init; }
    public Guid ReviewerAssignmentId { get; init; }
    public Guid ReviewerPermissionId { get; init; }
    public long ReviewerGeneration { get; init; }
    public Guid RecipientId { get; init; }
    public Guid RecipientAssignmentId { get; init; }
    public long RecipientGeneration { get; init; }

    public DateTimeOffset AssignedAt { get; init; }
    public Guid? CandidateId { get; set; }
    public DateTimeOffset? SubmittedAt { get; set; }
    public bool? Approved { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public DateTimeOffset? WithdrawnAt { get; set; }
    // A lost account, link or owner must not silently restore earlier approval.
    // Written by PostgreSQL even when an older application edits identity data.
    public DateTimeOffset? InvalidatedAt { get; private set; }
    public long Version { get; set; } = 1;

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<OrganizationPublisherProfile>(b =>
        {
            b.ToTable("OrganizationPublisherProfiles");
            b.HasKey(x => new { x.BindingId, x.ServerId });
            b.Property(x => x.ServerId).HasMaxLength(64);
            b.Property(x => x.NodeId).HasMaxLength(64);
            b.Property(x => x.Revision).ValueGeneratedOnAddOrUpdate();
            b.HasIndex(x => x.Revision).IsUnique();
            b.HasIndex(x => x.NodeId);
            b.HasOne<SharingBinding>().WithMany().HasForeignKey(x => x.BindingId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<OrganizationPublication>(b =>
        {
            b.ToTable("OrganizationPublications", t =>
            {
                t.HasCheckConstraint("DistinctPublicationRoles", """
                    "PublisherId" <> "ReviewerId" AND "PublisherId" <> "RecipientId"
                    AND "ReviewerId" <> "RecipientId"
                    """);
                t.HasCheckConstraint("PublicationLifecycle", """
                    ("CandidateId" IS NULL) = ("SubmittedAt" IS NULL)
                    AND ("Approved" IS NULL) = ("DecidedAt" IS NULL)
                    AND ("DecidedAt" IS NULL OR "SubmittedAt" IS NOT NULL)
                    AND "Version" > 0
                    """);
            });
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.ServerId).HasMaxLength(64);
            b.Property(x => x.DefinitionDigest).HasMaxLength(64);
            b.Property(x => x.Mode).HasMaxLength(24);
            b.Property(x => x.PublisherNode).HasMaxLength(64);
            b.Property(x => x.Version).IsConcurrencyToken();
            b.Property(x => x.InvalidatedAt).IsConcurrencyToken();
            b.HasOne<SharingBinding>().WithMany().HasForeignKey(x => x.BindingId).OnDelete(DeleteBehavior.Restrict);
            // Keep history after the original server is deleted. A replacement
            // under the same server ID must still pass a new source review.
            b.HasIndex(x => new { x.BindingId, x.ServerId, x.RecipientId })
                .IsUnique().HasFilter("\"WithdrawnAt\" IS NULL");
            b.HasIndex(x => x.CandidateId).IsUnique();
            b.HasIndex(x => new { x.RecipientId, x.WithdrawnAt });
            b.HasIndex(x => new { x.PublisherId, x.WithdrawnAt });
            b.HasIndex(x => new { x.ReviewerId, x.WithdrawnAt });
        });
        model.Entity<OrganizationPublicationChange>(b =>
        {
            b.ToTable("OrganizationPublicationChanges");
            b.HasKey(x => new { x.ActorId, x.OperationId });
            b.Property(x => x.Action).HasMaxLength(16);
            b.Property(x => x.IntentDigest).HasMaxLength(64);
            b.HasOne<OrganizationPublication>().WithMany().HasForeignKey(x => x.PublicationId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.PublicationId, x.Version }).IsUnique();
        });
    }
}

// Operator-provisioned attestations. No user-facing write API. A database
// trigger issues a fresh revision for every registration and replacement.
public sealed class OrganizationPublisherProfile
{
    public Guid BindingId { get; init; }
    public required string ServerId { get; init; }
    public Guid SourceRevision { get; init; }
    public required string NodeId { get; init; }
    public Guid ProfileId { get; init; }
    public Guid Revision { get; private set; }
}

// Per-operation idempotency record, committed with the corresponding audit event.
public sealed class OrganizationPublicationChange
{
    public Guid ActorId { get; init; }
    public Guid OperationId { get; init; }
    public Guid PublicationId { get; init; }
    public long Version { get; init; }
    public required string Action { get; init; }
    public required string IntentDigest { get; init; }
    public DateTimeOffset RecordedAt { get; init; }
}
