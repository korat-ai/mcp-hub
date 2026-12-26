using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// One immutable request identity per backend session. Finishing this record
// settles the possibility of a later start, independently of the HTTP reply.
public sealed class MemberActionStart
{
    public Guid AttemptId { get; init; }
    public Guid ReservationId { get; init; }
    public Guid ActivationId { get; init; }
    public Guid ActivationVersion { get; init; }
    public required string GrantId { get; init; }
    public Guid OrganizationId { get; init; }
    public Guid PolicyRevision { get; init; }
    public required string SessionId { get; init; }
    public Guid ExecutionId { get; init; }
    public long RequestId { get; init; }
    public DateTimeOffset ReservedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string State { get; set; } = "pending";

    // Revocation rotates the activation version. The original grant pair
    // still owns the outstanding start even after another approval is issued.
    public static Task<bool> HasPendingAsync(KoratDbContext db, Guid activationId, string grantId,
        CancellationToken ct) =>
        db.Set<MemberActionStart>().AnyAsync(s => s.ActivationId == activationId &&
            s.GrantId == grantId && s.FinishedAt == null, ct);

    // Ordinary observation, owner edits and retirement also run during schema
    // upgrades. Only a known earlier migration prefix can lack start history.
    // Admission itself always requires the current table.
    public static async Task<bool> HasPendingForChangeAsync(KoratDbContext db, Guid activationId, string grantId,
        CancellationToken ct)
    {
        if (await db.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('"MemberActionStarts"') IS NOT NULL AS "Value"
            """).SingleAsync(ct))
            return await HasPendingAsync(db, activationId, grantId, ct);

        var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        var known = db.Database.GetMigrations().ToArray();
        if (!applied.Contains("20261214123023_AddMemberActivations") ||
            applied.Length > Array.IndexOf(known, "20261226070000_AddMemberActionEnrollment") + 1 ||
            !applied.SequenceEqual(known.Take(applied.Length), StringComparer.Ordinal))
            throw new InvalidDataException("Member action start history is unavailable.");
        return false;
    }

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<MemberActionStart>(b =>
        {
            b.ToTable("MemberActionStarts", t =>
            {
                t.HasCheckConstraint("MemberActionStartIdentity", """
                    "AttemptId" <> '00000000-0000-0000-0000-000000000000'
                    AND "ReservationId" <> '00000000-0000-0000-0000-000000000000'
                    AND "ActivationId" <> '00000000-0000-0000-0000-000000000000'
                    AND "ActivationVersion" <> '00000000-0000-0000-0000-000000000000'
                    AND "OrganizationId" <> '00000000-0000-0000-0000-000000000000'
                    AND "PolicyRevision" <> '00000000-0000-0000-0000-000000000000'
                    AND "ExecutionId" <> '00000000-0000-0000-0000-000000000000'
                    AND btrim("GrantId") <> '' AND "SessionId" COLLATE "C" ~ '^[0-9a-f]{32}$'
                    AND "RequestId" > 0
                    """);
                t.HasCheckConstraint("MemberActionStartState", """
                    isfinite("ReservedAt") AND (
                        ("State" = 'pending' AND "FinishedAt" IS NULL) OR
                        ("State" IN ('started', 'skipped', 'uncertain') AND "FinishedAt" IS NOT NULL
                            AND isfinite("FinishedAt") AND "FinishedAt" >= "ReservedAt"))
                    """);
            });
            b.HasKey(x => x.AttemptId);
            b.Property(x => x.AttemptId).ValueGeneratedNever();
            b.Property(x => x.SessionId).HasMaxLength(32);
            b.Property(x => x.GrantId).HasMaxLength(64);
            b.Property(x => x.State).HasMaxLength(16);
            b.HasIndex(x => x.ReservationId).IsUnique();
            b.HasIndex(x => new { x.SessionId, x.RequestId }).IsUnique();
            b.HasIndex(x => new { x.ActivationId, x.GrantId }).IsUnique().HasFilter("\"FinishedAt\" IS NULL");
            b.HasOne<MemberActivation>().WithMany()
                .HasForeignKey(x => new { x.ActivationId, x.GrantId })
                .HasPrincipalKey(x => new { x.Id, x.GrantId })
                .OnDelete(DeleteBehavior.Restrict);
            b.HasOne<MemberHttpExecution>().WithMany()
                .HasForeignKey(x => new { x.SessionId, x.ExecutionId })
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
