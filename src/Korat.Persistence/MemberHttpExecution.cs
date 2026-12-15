using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// Only new admissions may claim complete history. Turning this option off
// does not release existing workers from their registration obligation.
public sealed record MemberHttpCoverage(bool Enabled);

public sealed class MemberHttpExecution
{
    public required string SessionId { get; init; }
    public Guid ExecutionId { get; init; }
    public required string ConnectionId { get; init; }
    public required string Handle { get; init; }
    public Guid OrganizationId { get; init; }
    public Guid AccountId { get; init; }
    public required string ConsumerId { get; init; }
    public Guid ActivationId { get; init; }
    public Guid ActivationVersion { get; init; }
    public required string GrantId { get; init; }
    public required string SpaceId { get; init; }
    public required string ServerId { get; init; }
    public required string Transport { get; init; }
    public Guid ExecutionBinding { get; init; }
    public required string DefinitionDigest { get; init; }
    public DateTimeOffset ReservedAt { get; init; }
    public DateTimeOffset? ConfirmedAt { get; init; }

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<MemberHttpExecution>(b =>
        {
            b.ToTable("MemberHttpExecutions", t => t.HasCheckConstraint("MemberHttpExecutionIdentity", """
                "ExecutionId" <> '00000000-0000-0000-0000-000000000000'
                AND "OrganizationId" <> '00000000-0000-0000-0000-000000000000'
                AND "AccountId" <> '00000000-0000-0000-0000-000000000000'
                AND "ActivationId" <> '00000000-0000-0000-0000-000000000000'
                AND "ActivationVersion" <> '00000000-0000-0000-0000-000000000000'
                AND "ExecutionBinding" <> '00000000-0000-0000-0000-000000000000'
                AND "Handle" COLLATE "C" ~ '^[0-9A-F]{32}$' AND "ConnectionId" = 'cagg-' || "Handle"
                AND "DefinitionDigest" COLLATE "C" ~ '^[0-9a-f]{32}$' AND "Transport" = 'http_cloud'
                AND btrim("ConsumerId") <> '' AND btrim("GrantId") <> ''
                AND btrim("SpaceId") <> '' AND btrim("ServerId") <> ''
                AND ("ConfirmedAt" IS NULL OR "ConfirmedAt" >= "ReservedAt")
                """));
            b.HasKey(x => new { x.SessionId, x.ExecutionId });
            b.Property(x => x.SessionId).HasMaxLength(32);
            b.Property(x => x.ConnectionId).HasMaxLength(64);
            b.Property(x => x.Handle).HasMaxLength(32);
            b.Property(x => x.ConsumerId).HasMaxLength(64);
            b.Property(x => x.GrantId).HasMaxLength(64);
            b.Property(x => x.SpaceId).HasMaxLength(64);
            b.Property(x => x.ServerId).HasMaxLength(64);
            b.Property(x => x.Transport).HasMaxLength(32);
            b.Property(x => x.DefinitionDigest).HasMaxLength(32);
            b.HasOne<MemberSessionReceipt>().WithMany()
                .HasForeignKey(x => x.SessionId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
