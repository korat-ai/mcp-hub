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
    // still owns outstanding starts and releases after another approval.
    public static Task<bool> HasPendingAsync(KoratDbContext db, Guid activationId, string grantId,
        CancellationToken ct) =>
        HasPendingInCurrentSchemaAsync(db, activationId, grantId, includeUnreturned: false, ct);

    // Owner edits and retirement also run during schema upgrades. Admission
    // requires current history, but a known earlier prefix can lack history.
    public static Task<bool> HasPendingForChangeAsync(KoratDbContext db, Guid activationId, string grantId,
        CancellationToken ct) =>
        HasPendingAtKnownSchemaAsync(db, activationId, grantId, includeUnreturned: false, ct);

    public static Task<bool> HasOutstandingForRemovalAsync(KoratDbContext db, Guid activationId, string grantId,
        CancellationToken ct) =>
        HasPendingAtKnownSchemaAsync(db, activationId, grantId, includeUnreturned: true, ct);

    private static Task<bool> HasPendingStartsAsync(KoratDbContext db, Guid activationId, string grantId,
        CancellationToken ct) =>
        db.Set<MemberActionStart>().AnyAsync(s => s.ActivationId == activationId &&
            s.GrantId == grantId && s.FinishedAt == null, ct);

    private static async Task<bool> HasPendingInCurrentSchemaAsync(KoratDbContext db, Guid activationId,
        string grantId, bool includeUnreturned, CancellationToken ct)
    {
        var starts = await HasPendingStartsAsync(db, activationId, grantId, ct);
        var outputs = await db.Set<MemberActionOutput>().AnyAsync(o => o.ActivationId == activationId &&
            o.GrantId == grantId && (includeUnreturned ? o.FinishedAt == null : o.State == "pending"), ct);
        return starts || outputs;
    }

    private static async Task<bool> HasPendingAtKnownSchemaAsync(KoratDbContext db, Guid activationId,
        string grantId, bool includeUnreturned, CancellationToken ct)
    {
        var tables = await db.Database.SqlQueryRaw<int>("""
            SELECT (CASE WHEN to_regclass('"MemberActionStarts"') IS NOT NULL THEN 1 ELSE 0 END
                + CASE WHEN to_regclass('"MemberActionOutputs"') IS NOT NULL THEN 2 ELSE 0 END) AS "Value"
            """).SingleAsync(ct);
        if (tables == 3)
            return await HasPendingInCurrentSchemaAsync(db, activationId, grantId, includeUnreturned, ct);

        var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        var known = db.Database.GetMigrations().ToArray();
        var startIndex = Array.IndexOf(known, "20261226091700_AddMemberActionStarts");
        var outputIndex = Array.IndexOf(known, "20261226103000_AddMemberActionOutputs");
        // Validate schema presence against the prefix as well as the prefix
        // itself. A missing table at a version that installed it is an error.
        if (startIndex < 0 || outputIndex <= startIndex ||
            !applied.Contains("20261214123023_AddMemberActivations") ||
            !applied.SequenceEqual(known.Take(applied.Length), StringComparer.Ordinal) ||
            applied.Length > outputIndex ||
            tables != (applied.Length > startIndex ? 1 : 0))
            throw new InvalidDataException("Member action history is unavailable.");

        return tables == 1 && await HasPendingStartsAsync(db, activationId, grantId, ct);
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
