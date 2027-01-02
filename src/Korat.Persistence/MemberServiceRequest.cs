using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// An asynchronous review record, never a grant. The originating receipt can
// expire, and a client or login can be deleted, without deleting this history.
public sealed class MemberServiceRequest
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid ConsentRevision { get; init; }
    public Guid Version { get; set; } = Guid.NewGuid();
    public string Status { get; set; } = "pending";
    public DateTimeOffset SubmittedAt { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
    public Guid? DecidedBy { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    // A withdrawal racing approval may use exactly the version the owner saw.
    public Guid? ReviewedVersion { get; set; }
    public DateTimeOffset? WithdrawnAt { get; set; }
    public DateTimeOffset? RegistrationInvalidatedAt { get; private set; }

    public Guid EmployeeId { get; init; }
    public Guid EmployeeLoginId { get; init; }
    public long MemberGeneration { get; init; }
    public Guid OrganizationId { get; init; }
    public required string SpaceId { get; init; }
    public Guid BindingId { get; init; }
    public Guid AssignmentId { get; init; }
    public Guid OwnerId { get; init; }
    public Guid OwnerLoginId { get; init; }
    public long OwnerGeneration { get; init; }
    public long AdministrationEpoch { get; init; }

    public required string ClientId { get; init; }
    public required string ApplicationId { get; init; }
    public required string ApplicationVersion { get; init; }
    public required string Resource { get; init; }
    public required string RedirectDigest { get; init; }
    // The authorization endpoint accepts only korat:mcp with optional offline_access.
    public bool OfflineAccess { get; init; }

    public Guid PublicationId { get; init; }
    public Guid CandidateId { get; init; }
    public required string ServerId { get; init; }
    public Guid SourceRevision { get; init; }
    public required string DefinitionDigest { get; init; }
    public Guid ExecutionBinding { get; init; }
    public required string Mode { get; init; }
    public Guid PublisherId { get; init; }
    public Guid PublisherLoginId { get; init; }
    public Guid? PublisherAssignmentId { get; init; }
    public Guid PublisherPermissionId { get; init; }
    public long PublisherGeneration { get; init; }
    public Guid ReviewerId { get; init; }
    public Guid ReviewerLoginId { get; init; }
    public Guid ReviewerAssignmentId { get; init; }
    public Guid ReviewerPermissionId { get; init; }
    public long ReviewerGeneration { get; init; }

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<MemberServiceRequest>(b =>
        {
            b.ToTable("MemberServiceRequests", t =>
            {
                t.HasCheckConstraint("MemberRequestTarget", """
                    "OwnerId" <> "EmployeeId" AND "MemberGeneration" > 0 AND "OwnerGeneration" > 0
                    AND "PublisherGeneration" > 0 AND "ReviewerGeneration" > 0
                    AND "RedirectDigest" ~ '^[0-9A-F]{64}$'
                    AND "Mode" IN ('anonymousHttp', 'localProfile')
                    """);
                t.HasCheckConstraint("MemberRequestLifecycle", """
                    "ExpiresAt" = "SubmittedAt" + interval '24 hours'
                    AND "Status" IN ('pending', 'approved', 'denied', 'withdrawn', 'expired')
                    AND ("Status" = 'withdrawn') = ("WithdrawnAt" IS NOT NULL)
                    AND ("WithdrawnAt" IS NULL OR ("WithdrawnAt" >= coalesce("DecidedAt", "SubmittedAt")
                        AND ("WithdrawnAt" < "ExpiresAt" OR "DecidedAt" IS NOT NULL)))
                    AND ("DecidedAt" IS NULL) = ("DecidedBy" IS NULL)
                    AND ("DecidedAt" IS NULL) = ("ReviewedVersion" IS NULL)
                    AND ("DecidedAt" IS NULL OR ("DecidedBy" = "OwnerId" AND "DecidedAt" >= "SubmittedAt" AND "DecidedAt" < "ExpiresAt"))
                    AND ("Status" <> 'pending' OR "DecidedAt" IS NULL)
                    AND ("Status" NOT IN ('approved', 'denied') OR "DecidedAt" IS NOT NULL)
                    """);
            });
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.Version).IsConcurrencyToken();
            b.Property(x => x.RegistrationInvalidatedAt).IsConcurrencyToken();
            b.Property(x => x.Status).HasMaxLength(16);
            b.Property(x => x.ClientId).HasMaxLength(100);
            b.Property(x => x.ApplicationVersion).HasMaxLength(50);
            b.Property(x => x.Resource).HasMaxLength(512);
            b.Property(x => x.RedirectDigest).HasMaxLength(64);
            b.Property(x => x.SpaceId).HasMaxLength(64);
            b.Property(x => x.ServerId).HasMaxLength(64);
            b.Property(x => x.DefinitionDigest).HasMaxLength(64);
            b.Property(x => x.Mode).HasMaxLength(24);
            b.HasIndex(x => x.ConsentRevision).IsUnique();
            b.HasIndex(x => new { x.EmployeeId, x.EmployeeLoginId });
            b.HasIndex(x => x.AssignmentId);
            b.HasIndex(x => new { x.OwnerId, x.OwnerLoginId });
            b.HasIndex(x => x.ApplicationId);
            // One immutable publication binds one recipient and reviewed candidate.
            // A changed application version retires its previous rows in PostgreSQL.
            b.HasIndex(x => new { x.PublicationId, x.ClientId, x.Resource, x.RedirectDigest, x.OfflineAccess })
                .IsUnique().HasDatabaseName("UX_MemberServiceRequests_Live")
                .HasFilter("\"Status\" IN ('pending', 'approved') AND \"RegistrationInvalidatedAt\" IS NULL");
        });
    }
}
