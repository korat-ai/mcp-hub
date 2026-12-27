using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// One initial route, an optional remote receiver and one final HTTP output per attempt.
// For HTTP, ReservationId identifies the response write and Digest covers the transformed reply.
// Invocation clears the edit hold. Only a witnessed return or proven skip settles this output.
public sealed class MemberActionOutput
{
    public Guid AttemptId { get; init; }
    public string Stage { get; init; } = "local";
    public Guid ReservationId { get; init; }
    public Guid ActivationId { get; init; }
    public required string GrantId { get; init; }
    public required string Digest { get; init; }
    public DateTimeOffset ReservedAt { get; init; }
    public DateTimeOffset? InvokedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string State { get; set; } = "pending";

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<MemberActionOutput>(b =>
        {
            b.ToTable("MemberActionOutputs", t =>
            {
                t.HasCheckConstraint("MemberActionOutputStage", """
                    "Stage" IN ('local', 'publication', 'receiver', 'http')
                    """);
                t.HasCheckConstraint("MemberActionOutputIdentity", """
                    "AttemptId" <> '00000000-0000-0000-0000-000000000000'
                    AND "ReservationId" <> '00000000-0000-0000-0000-000000000000'
                    AND "ActivationId" <> '00000000-0000-0000-0000-000000000000'
                    AND btrim("GrantId") <> ''
                    AND "Digest" COLLATE "C" ~ '^[0-9A-F]{64}$'
                    """);
                t.HasCheckConstraint("MemberActionOutputState", """
                    isfinite("ReservedAt") AND (
                        ("State" IN ('pending', 'uncertain') AND "InvokedAt" IS NULL AND "FinishedAt" IS NULL) OR
                        ("State" = 'skipped' AND "InvokedAt" IS NULL AND "FinishedAt" IS NOT NULL
                            AND isfinite("FinishedAt") AND "FinishedAt" >= "ReservedAt") OR
                        ("State" = 'invoked' AND "InvokedAt" IS NOT NULL AND "FinishedAt" IS NULL
                            AND isfinite("InvokedAt") AND "InvokedAt" >= "ReservedAt") OR
                        ("State" = 'returned' AND "InvokedAt" IS NOT NULL AND "FinishedAt" IS NOT NULL
                            AND isfinite("InvokedAt") AND isfinite("FinishedAt")
                            AND "InvokedAt" >= "ReservedAt" AND "FinishedAt" >= "InvokedAt"))
                    """);
            });
            b.HasKey(x => new { x.AttemptId, x.Stage });
            b.Property(x => x.Stage).HasMaxLength(16).HasDefaultValue("local");
            b.Property(x => x.AttemptId).ValueGeneratedNever();
            b.Property(x => x.GrantId).HasMaxLength(64);
            b.Property(x => x.Digest).HasMaxLength(64);
            b.Property(x => x.State).HasMaxLength(16);
            b.HasIndex(x => x.AttemptId).IsUnique()
                .HasDatabaseName("IX_MemberActionOutputs_Initial")
                .HasFilter("\"Stage\" IN ('local', 'publication')");
            b.HasIndex(x => x.ReservationId).IsUnique();
            b.HasIndex(x => new { x.ActivationId, x.GrantId }, "MemberActionOutputPending")
                .IsUnique()
                .HasDatabaseName("IX_MemberActionOutputs_PendingPair")
                .HasFilter("\"State\" = 'pending'");
            b.HasIndex(x => new { x.ActivationId, x.GrantId }, "MemberActionOutputUnresolved")
                .HasDatabaseName("IX_MemberActionOutputs_UnresolvedPair")
                .HasFilter("\"FinishedAt\" IS NULL");
            b.HasOne<MemberActionStart>().WithMany()
                .HasForeignKey(x => x.AttemptId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
