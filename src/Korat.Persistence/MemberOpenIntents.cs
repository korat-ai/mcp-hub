using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// A reservation is neither permission to replay an open nor proof of delivery.
// The activation and its original request retain the identity fields of the pin.
// Retirement rotates Version, so retain the opening version and stamp here.
public sealed class MemberHandleIntent
{
    public required string Handle { get; init; }
    public Guid ActivationId { get; init; }
    public required string GrantId { get; init; }
    public Guid ActivationVersion { get; init; }
    public required string Stamp { get; init; }
    public required string ConsumerId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<MemberHandleIntent>(b =>
        {
            b.ToTable("MemberHandleIntents", t => t.HasCheckConstraint("MemberHandleIntentIdentity", """
                "Handle" COLLATE "C" ~ '^[0-9A-F]{32}$'
                AND "Stamp" COLLATE "C" ~ '^[0-9A-F]{64}$'
                AND "ActivationVersion" <> '00000000-0000-0000-0000-000000000000'
                AND btrim("ConsumerId") <> ''
                """));
            b.HasKey(x => x.Handle);
            b.Property(x => x.Handle).HasMaxLength(32);
            b.Property(x => x.GrantId).HasMaxLength(64);
            b.Property(x => x.Stamp).HasMaxLength(64);
            b.Property(x => x.ConsumerId).HasMaxLength(64);
            b.HasIndex(x => new { x.ActivationId, x.Handle });
            b.HasOne<MemberActivation>().WithMany()
                .HasForeignKey(x => new { x.ActivationId, x.GrantId })
                .HasPrincipalKey(x => new { x.Id, x.GrantId })
                .OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<MemberBackendIntent>(b =>
        {
            b.ToTable("MemberBackendIntents", t => t.HasCheckConstraint("MemberBackendIntentTarget", """
                "SessionId" COLLATE "C" ~ '^[0-9a-f]{32}$'
                AND "DefinitionDigest" COLLATE "C" ~ '^[0-9a-f]{32}$'
                AND "ExecutionBinding" <> '00000000-0000-0000-0000-000000000000'
                AND (("Transport" = 'http_cloud' AND "PublisherNodeId" = '')
                    OR ("Transport" = 'Stdio' AND "PublisherNodeId" COLLATE "C" ~ '^[0-9a-fA-F]{32}$'))
                """));
            b.HasKey(x => x.SessionId);
            b.Property(x => x.SessionId).HasMaxLength(32);
            b.Property(x => x.Handle).HasMaxLength(32);
            b.Property(x => x.DefinitionDigest).HasMaxLength(32);
            b.Property(x => x.PublisherNodeId).HasMaxLength(32);
            b.HasIndex(x => new { x.Handle, x.SessionId });
            b.HasOne<MemberHandleIntent>().WithMany()
                .HasForeignKey(x => x.Handle).OnDelete(DeleteBehavior.Restrict);
        });
    }
}

// An attempt can outlive the process before any Sessions row exists.
public sealed class MemberBackendIntent
{
    public required string SessionId { get; init; }
    public required string Handle { get; init; }
    public Guid ExecutionBinding { get; init; }
    public required string DefinitionDigest { get; init; }
    public required string Transport { get; init; }
    public required string PublisherNodeId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}
