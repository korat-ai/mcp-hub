using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// Bounded review evidence retained for one activation, including after a session closes.
public sealed class MemberToolObservation
{
    public Guid ActivationId { get; init; }
    public required string GrantId { get; init; }
    public Guid ActivationVersion { get; init; }
    public Guid OrganizationId { get; init; }
    public required string SpaceId { get; init; }
    public required string ServerId { get; init; }
    public required string ConsumerId { get; init; }
    public Guid SourceRevision { get; init; }
    public Guid ExecutionBinding { get; init; }
    public required string Stamp { get; init; }
    public required string SessionId { get; set; }
    public Guid? StreamId { get; set; }
    public Guid ObserverId { get; set; }
    public Guid Revision { get; set; }
    public required string Status { get; set; }
    public bool CanCompare { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    // PostgreSQL acceptance time of the last complete list for this binding, if known.
    public DateTimeOffset? LastCompletedAt { get; private set; }
    // Acceptance of each retained instance. A repeat read does not renew either date.
    public DateTimeOffset? SnapshotCapturedAt { get; private set; }
    public DateTimeOffset? PreviousCapturedAt { get; private set; }
    public Guid? SnapshotId { get; set; }
    public byte[]? Snapshot { get; set; }
    public Guid? PreviousId { get; set; }
    public byte[]? Previous { get; set; }

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<MemberToolObservation>(b =>
        {
            b.ToTable("MemberToolObservations", t =>
            {
                t.HasCheckConstraint("MemberToolObservationIdentity", """
                    "ActivationId" <> '00000000-0000-0000-0000-000000000000'
                    AND "ActivationVersion" <> '00000000-0000-0000-0000-000000000000'
                    AND "OrganizationId" <> '00000000-0000-0000-0000-000000000000'
                    AND "SourceRevision" <> '00000000-0000-0000-0000-000000000000'
                    AND "ExecutionBinding" <> '00000000-0000-0000-0000-000000000000'
                    AND "ObserverId" <> '00000000-0000-0000-0000-000000000000'
                    AND "Revision" <> '00000000-0000-0000-0000-000000000000'
                    AND btrim("GrantId") <> '' AND btrim("SpaceId") <> ''
                    AND btrim("ServerId") <> '' AND btrim("ConsumerId") <> ''
                    AND "Stamp" COLLATE "C" ~ '^[0-9A-F]{64}$'
                    AND "SessionId" COLLATE "C" ~ '^[0-9a-f]{32}$'
                    AND ("StreamId" IS NULL OR "StreamId" <> '00000000-0000-0000-0000-000000000000')
                    """);
                t.HasCheckConstraint("MemberToolObservationState", """
                    "Status" IN ('pending', 'current', 'unavailable')
                    AND (NOT "CanCompare" OR ("Status" = 'pending' AND "Snapshot" IS NOT NULL))
                    AND ("Status" <> 'current' OR "Snapshot" IS NOT NULL)
                    AND isfinite("UpdatedAt")
                    """);
                t.HasCheckConstraint("MemberToolObservationEvidence", """
                    ("SnapshotId" IS NULL) = ("Snapshot" IS NULL)
                    AND ("PreviousId" IS NULL) = ("Previous" IS NULL)
                    AND ("SnapshotId" IS NULL OR "SnapshotId" <> '00000000-0000-0000-0000-000000000000')
                    AND ("PreviousId" IS NULL OR ("SnapshotId" IS NOT NULL
                        AND "PreviousId" <> '00000000-0000-0000-0000-000000000000'
                        AND "PreviousId" <> "SnapshotId"))
                    AND ("Snapshot" IS NULL OR octet_length("Snapshot") BETWEEN 1 AND 10485760)
                    AND ("Previous" IS NULL OR octet_length("Previous") BETWEEN 1 AND 10485760)
                    """);
            });
            b.HasKey(x => x.ActivationId);
            b.Property(x => x.ActivationId).ValueGeneratedNever();
            b.Property(x => x.Revision).IsConcurrencyToken();
            b.Property(x => x.LastCompletedAt).ValueGeneratedOnAddOrUpdate();
            b.Property(x => x.SnapshotCapturedAt).ValueGeneratedOnAddOrUpdate();
            b.Property(x => x.PreviousCapturedAt).ValueGeneratedOnAddOrUpdate();
            b.Property(x => x.GrantId).HasMaxLength(64);
            b.Property(x => x.SpaceId).HasMaxLength(64);
            b.Property(x => x.ServerId).HasMaxLength(64);
            b.Property(x => x.ConsumerId).HasMaxLength(64);
            b.Property(x => x.Stamp).HasMaxLength(64);
            b.Property(x => x.SessionId).HasMaxLength(32);
            b.Property(x => x.Status).HasMaxLength(16);
            b.HasOne<MemberActivation>().WithMany()
                .HasForeignKey(x => new { x.ActivationId, x.GrantId })
                .HasPrincipalKey(x => new { x.Id, x.GrantId })
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}

// Current read attempt for the entire activation, independent of retained evidence.
public sealed class MemberToolReadHead
{
    public Guid ActivationId { get; init; }
    public required string GrantId { get; init; }
    public Guid Revision { get; set; }

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<MemberToolReadHead>(b =>
        {
            b.ToTable("MemberToolReadHeads", t => t.HasCheckConstraint("MemberToolReadHeadIdentity", """
                "ActivationId" <> '00000000-0000-0000-0000-000000000000'
                AND "Revision" <> '00000000-0000-0000-0000-000000000000'
                AND btrim("GrantId") <> ''
                """));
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
