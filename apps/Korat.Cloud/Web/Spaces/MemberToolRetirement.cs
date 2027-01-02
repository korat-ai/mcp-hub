using System.Data;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Cloud.Web.Spaces;

internal sealed record MemberToolRetirementReport(
    int DueCount, long DueBytes, int UnknownCount, long UnknownBytes, int MismatchCount,
    int RetiredCount, long RetiredBytes, int BusyCount);

// Only the creator of a disposable database provides the installation marker,
// shared recorder gate and DI registration. No hosted job or network route.
internal sealed class MemberToolRetirement(IDbContextFactory<KoratDbContext> databases,
    MemberToolReviewLimits limits, TimeProvider clock, MemberToolMaintenanceGate gate)
{
    private const int MaxKeys = 32;
    private const int MaxBatch = 8;

    internal Task<MemberToolRetirementReport> PreviewAsync(Guid organizationId,
        IReadOnlyList<Guid> activationIds, CancellationToken ct) =>
        RunAsync(organizationId, activationIds, 0, ct);

    internal Task<MemberToolRetirementReport> RetireBatchAsync(Guid organizationId,
        IReadOnlyList<Guid> activationIds, int batchLimit, CancellationToken ct)
    {
        if (batchLimit is < 1 or > MaxBatch) throw new ArgumentOutOfRangeException(nameof(batchLimit));
        return RunAsync(organizationId, activationIds, batchLimit, ct);
    }

    private async Task<MemberToolRetirementReport> RunAsync(Guid organizationId,
        IReadOnlyList<Guid> activationIds, int batchLimit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(activationIds);
        var count = activationIds.Count;
        if (organizationId == Guid.Empty || count is < 1 or > MaxKeys)
            throw new ArgumentException("A single organization and a bounded inventory window are required.");
        var keys = new Guid[count];
        for (var i = 0; i < keys.Length; i++) keys[i] = activationIds[i];
        if (keys.Contains(Guid.Empty) || keys.Distinct().Count() != keys.Length)
            throw new ArgumentException("Expected distinct, non-empty activation keys.");
        var limit = limits.For(organizationId) ?? throw NotReady();
        ct.ThrowIfCancellationRequested();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(4));
        var token = budget.Token;
        var leases = new List<IDisposable>(batchLimit);
        try
        {
            await using var db = await databases.CreateDbContextAsync(token);
            if (!db.Database.IsNpgsql()) throw NotReady();
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
            await ConfigureTransactionAsync(db, batchLimit == 0, token);
            var account = batchLimit > 0 && gate.Budget
                ? await MemberToolBudget.ForOrganizationAsync(db, gate.InstallationId, organizationId, token)
                : null;
            var budgetBusy = account is not null &&
                !await MemberToolMaintenanceSession.TryMaintainBudgetAsync(db, account.Slot, token);
            await CheckInstallationAsync(db, organizationId, limit, batchLimit > 0 && !budgetBusy, token);

            // A preview conveys no write authority. Each invocation reads a new,
            // bounded set and never asks PostgreSQL for the descriptions.
            var slots = await ReadAsync(db, organizationId, keys, false, token);
            var time = await ClocksAsync(db, token);
            int due = 0, unknown = 0, mismatch = 0, retired = 0, busy = 0;
            long dueBytes = 0, unknownBytes = 0, retiredBytes = 0;
            foreach (var slot in slots)
            {
                token.ThrowIfCancellationRequested();
                if (!slot.Trusted)
                {
                    mismatch++;
                    continue;
                }
                if (slot.CoordinationSlot is not int key || key <= 0) throw NotReady();
                if (slot.Captured is not { } at || at <= DateTimeOffset.MinValue ||
                    at > time.Earlier || limit >= DateTimeOffset.MaxValue - at)
                {
                    unknown++;
                    unknownBytes += slot.Bytes;
                    continue;
                }
                if (at + limit > time.Earlier) continue;
                due++;
                dueBytes += slot.Bytes;
                if (leases.Count == batchLimit) continue;
                if (budgetBusy)
                {
                    busy++;
                    continue;
                }
                var lease = gate.TryMaintain(slot.ActivationId);
                if (lease is null)
                {
                    busy++;
                    continue;
                }
                try
                {
                    if (!await MemberToolMaintenanceSession.TryMaintainAsync(db, key, token))
                    {
                        busy++;
                        continue;
                    }
                    leases.Add(lease);
                    lease = null; // The batch now owns the local lease through the transaction outcome.
                }
                finally
                {
                    lease?.Dispose();
                }
                var locked = await ReadAsync(db, organizationId, [slot.ActivationId], true, token);
                if (locked is [{ Trusted: false }])
                {
                    // The approval can change during a lock wait. As for a
                    // discrepancy found at selection, report no length.
                    mismatch++;
                    due--;
                    dueBytes -= slot.Bytes;
                    continue;
                }
                if (locked.SingleOrDefault() != slot) continue;
                var now = await ClocksAsync(db, token);
                if (now.Application < time.Application || now.Database < time.Database ||
                    at + limit > now.Earlier) throw NotReady();
                if (account is not null)
                    await account.VerifyBindingAsync(db, gate.InstallationId, slot.ActivationId, token);
                await ClearAsync(db, slot, at, token);
                if (account is not null)
                    await account.ReleaseBytesAsync(db, gate.InstallationId, slot.Bytes, token);
                retired++;
                retiredBytes += slot.Bytes;
            }

            if (retired != 0)
            {
                var final = await ClocksAsync(db, token);
                if (final.Application < time.Application || final.Database < time.Database) throw NotReady();
            }
            await tx.CommitAsync(token);
            return new(due, dueBytes, unknown, unknownBytes, mismatch, retired, retiredBytes, busy);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (Exception e) when (e is NpgsqlException or OperationCanceledException or TimeoutException ||
            e.InnerException is NpgsqlException || e.GetBaseException() is NpgsqlException or TimeoutException)
        {
            // No connection details, SQL errors or row identifiers in the operator result.
            throw NotReady();
        }
        finally
        {
            foreach (var lease in leases) lease.Dispose();
        }
    }

    private static InvalidOperationException NotReady() =>
        new("Employee history maintenance is unavailable. Verify the isolated installation and review policy.");

    private static async Task ConfigureTransactionAsync(KoratDbContext db, bool readOnly, CancellationToken ct)
    {
        if (readOnly) await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
        await db.Database.ExecuteSqlRawAsync("""
            SET LOCAL search_path = pg_catalog, public, pg_temp;
            SET LOCAL lock_timeout = '1500ms';
            SET LOCAL statement_timeout = '2s';
            SET LOCAL idle_in_transaction_session_timeout = '4s';
            """, ct);
    }

    private async Task CheckInstallationAsync(KoratDbContext db, Guid organizationId, TimeSpan limit,
        bool writing, CancellationToken ct)
    {
        if (writing)
        {
            // Keep the marker, migration list and trigger configuration stable.
            // ROW EXCLUSIVE is compatible with other row writers.
            await db.Database.ExecuteSqlRawAsync("""
                LOCK TABLE public."SyntheticEmployeeMaintenance", public."SyntheticEmployeeMaintenanceKeys",
                    public."__EFMigrationsHistory" IN SHARE MODE;
                LOCK TABLE public."MemberToolObservations" IN ROW EXCLUSIVE MODE;
                """, ct);
            // The marker and copied IDs alone cannot outlive the organization.
            // A key-share lock prevents removal without serializing ordinary updates.
            var current = await db.Database.SqlQuery<Guid>($"""
                SELECT "Id" AS "Value" FROM public."Organizations" WHERE "Id" = {organizationId} FOR KEY SHARE
                """).SingleOrDefaultAsync(ct);
            if (current != organizationId) throw NotReady();
        }
        var applied = await db.Database.GetAppliedMigrationsAsync(ct);
        if (!db.Database.GetMigrations().SequenceEqual(applied, StringComparer.Ordinal)) throw NotReady();
        var bound = await db.Database.SqlQuery<bool>($"""
            SELECT current_setting('session_replication_role') = 'origin'
                AND (SELECT count(*) FROM (SELECT 1 FROM public."SyntheticEmployeeMaintenance" LIMIT 2) m) = 1
                AND EXISTS (
                    SELECT 1 FROM public."SyntheticEmployeeMaintenance" m
                    JOIN public."Organizations" org ON org."Id" = m."OrganizationId"
                    WHERE m."InstallationId" = {gate.InstallationId} AND m."OrganizationId" = {organizationId}
                        AND m."ReviewSeconds" = {(int)limit.TotalSeconds})
                AND (SELECT count(*) FROM pg_trigger t
                    WHERE t.tgrelid = 'public."MemberToolObservations"'::regclass
                        AND t.tgenabled IN ('O','A') AND t.tgtype = 23
                        AND ((t.tgname = 'record_member_tool_completion'
                              AND t.tgfoid = 'public.record_member_tool_completion()'::regprocedure)
                          OR (t.tgname = 'record_member_tool_snapshot_times'
                              AND t.tgfoid = 'public.record_member_tool_snapshot_times()'::regprocedure))) = 2
                AS "Value"
            """).SingleAsync(ct);
        if (!bound) throw NotReady();
    }

    private readonly record struct Clocks(DateTimeOffset Application, DateTimeOffset Database)
    {
        internal DateTimeOffset Earlier => Application < Database ? Application : Database;
    }

    private async Task<Clocks> ClocksAsync(KoratDbContext db, CancellationToken ct)
    {
        var instant = await db.Database.SqlQueryRaw<DateTimeOffset>(
            """SELECT clock_timestamp() AS "Value" """).SingleAsync(ct);
        var app = clock.GetUtcNow();
        if (app == DateTimeOffset.MaxValue || app == DateTimeOffset.MinValue) throw NotReady();
        return new(app, instant);
    }

    // Keep tenant selection rooted at the original request. The activation
    // version can change on revocation, even though this history still belongs
    // to that organization. Include only the length of a consistent slot.
    private sealed record Slot(Guid ActivationId, Guid RequestId, Guid Revision, Guid SnapshotId,
        Guid PreviousId, DateTimeOffset? Captured, bool Trusted, int Bytes, int? CoordinationSlot)
    {
        public override string ToString() => nameof(Slot);
    }

    private const string SelectSlots = """
        SELECT o."ActivationId", a."RequestId", o."Revision", o."SnapshotId", o."PreviousId",
            CASE WHEN ok.trusted AND o."PreviousCapturedAt" > timestamptz '0001-01-01 00:00:00+00'
                 AND o."PreviousCapturedAt" < timestamptz '10000-01-01 00:00:00+00'
                 THEN o."PreviousCapturedAt" END AS "Captured",
            ok.trusted AS "Trusted",
            CASE WHEN ok.trusted THEN octet_length(o."Previous") ELSE 0 END AS "Bytes",
            (SELECT k."Slot" FROM public."SyntheticEmployeeMaintenanceKeys" k
             WHERE k."ActivationId" = a."Id" AND k."InstallationId" = {2}) AS "CoordinationSlot"
        FROM public."MemberActivations" a
        JOIN public."MemberServiceRequests" r ON r."Id" = a."RequestId"
        JOIN public."MemberToolObservations" o ON o."ActivationId" = a."Id"
        """;

    // Count a missing grant as a mismatch in the inventory. Only lock
    // candidates with a grant, so every authority row can be locked.
    private const string BindSlots = """
        JOIN public."Grants" g ON g."Id" = a."GrantId"
        JOIN public."MemberConsentDecisions" c ON c."Revision" = a."ConsentRevision"
        CROSS JOIN LATERAL (SELECT (
            o."OrganizationId" = r."OrganizationId" AND c."OrganizationId" = r."OrganizationId"
            AND a."AccountId" = r."EmployeeId" AND a."AssignmentId" = r."AssignmentId"
            AND a."MemberGeneration" = r."MemberGeneration" AND a."ExpiresAt" IN (r."ExpiresAt", 'infinity')
            AND c."Approved" AND c."DecidedAt" = a."IssuedAt"
            AND c."AccountId" = r."EmployeeId" AND c."LoginId" = r."EmployeeLoginId"
            AND c."SpaceId" = r."SpaceId" AND c."BindingId" = r."BindingId"
            AND c."AssignmentId" = r."AssignmentId" AND c."MemberGeneration" = r."MemberGeneration"
            AND c."ApplicationId" = r."ApplicationId" AND c."ApplicationVersion" = r."ApplicationVersion"
            AND c."PublicationId" = r."PublicationId" AND c."CandidateId" = r."CandidateId"
            AND o."GrantId" = a."GrantId" AND g."MemberActivationId" = a."Id"
            AND g."ApprovedByUserId" = replace(r."OwnerId"::text, '-', '') AND g."ApprovedAt" = r."DecidedAt"
            AND g."ApprovedDefinitionDigest" = r."DefinitionDigest" AND g."CreatedFromAccessRequestId" IS NULL
            -- Same derivation as RecipientAssignmentInvalidation and SpaceMcpConsumerIdentity.
            AND g."AgentClientId" = 'cagg_' || left(encode(sha256(convert_to(
                'space-mcp-oauth:' || r."ClientId" || ':' || replace(r."EmployeeId"::text, '-', '')
                || ':' || r."SpaceId", 'UTF8')), 'hex'), 26)
            AND g."AgentClientId" = o."ConsumerId" AND g."SpaceId" = r."SpaceId"
            AND g."McpServerId" = r."ServerId" AND o."ServerId" = r."ServerId"
            AND o."SpaceId" = r."SpaceId" AND r."Mode" = 'anonymousHttp'
            AND o."SourceRevision" = r."SourceRevision" AND o."ExecutionBinding" = r."ExecutionBinding"
            AND o."SourceRevision" = o."ExecutionBinding") IS TRUE AS trusted) ok
        WHERE a."Id" = ANY({0}) AND r."OrganizationId" = {1} AND o."PreviousId" IS NOT NULL
        ORDER BY a."Id"
        """;

    private Task<List<Slot>> ReadAsync(KoratDbContext db, Guid organizationId, Guid[] keys,
        bool lockRow, CancellationToken ct) =>
        db.Database.SqlQueryRaw<Slot>(lockRow
            ? SelectSlots + " " + BindSlots + " FOR SHARE OF a, r, g, c FOR UPDATE OF o"
            : SelectSlots + " LEFT " + BindSlots, keys, organizationId, gate.InstallationId).ToListAsync(ct);

    private static async Task ClearAsync(KoratDbContext db, Slot slot, DateTimeOffset at, CancellationToken ct)
    {
        // Match the recorder's immutable snapshot ID contract. Compare every
        // other metadata field without transferring either binary payload.
        var metadata = db.Set<MemberToolObservation>().AsNoTracking()
            .Where(x => x.ActivationId == slot.ActivationId)
            .Select(x => new
            {
                x.GrantId, x.ActivationVersion, x.OrganizationId, x.SpaceId, x.ServerId,
                x.ConsumerId, x.SourceRevision, x.ExecutionBinding, x.Stamp, x.SessionId,
                x.StreamId, x.ObserverId, x.Revision, x.Status, x.CanCompare, x.UpdatedAt,
                x.LastCompletedAt, x.SnapshotCapturedAt, x.SnapshotId
            });
        var before = await metadata.SingleAsync(ct);
        var affected = await db.Database.ExecuteSqlAsync($"""
            UPDATE public."MemberToolObservations" SET "PreviousId" = NULL, "Previous" = NULL
            WHERE "ActivationId" = {slot.ActivationId} AND "Revision" = {slot.Revision}
                AND "SnapshotId" = {slot.SnapshotId} AND "PreviousId" = {slot.PreviousId}
                AND "PreviousCapturedAt" = {at}
            """, ct);
        if (affected != 1 || !before.Equals(await metadata.SingleAsync(ct)) ||
            !await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT 1 FROM public."MemberToolObservations" WHERE "ActivationId" = {slot.ActivationId}
                AND "Revision" = {slot.Revision} AND "SnapshotId" = {slot.SnapshotId}
                AND "PreviousId" IS NULL AND "Previous" IS NULL AND "PreviousCapturedAt" IS NULL) AS "Value"
            """).SingleAsync(ct)) throw NotReady();
    }
}
