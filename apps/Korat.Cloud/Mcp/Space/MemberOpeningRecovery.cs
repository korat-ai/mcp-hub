using System.Data;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Cloud.Mcp.Space;

// A reservation can identify the original attempted open. It cannot
// authorize dispatch or establish what the peer has received.
internal sealed partial class MemberOpeningRecovery(IDbContextFactory<KoratDbContext> databases)
{
    private const int Limit = 64;

    // Keep the seek keys private. A caller can only reuse a returned position
    // or restart from the beginning. The cursor is never accepted over the wire.
    internal abstract record Cursor;

    private sealed record Position(Guid OrganizationId, Guid ActivationId, string GrantId,
        string Handle, string? SessionId) : Cursor
    {
        public override string ToString() => nameof(Cursor);
    }

    internal enum Admission { Unknown, Blocked, RequiresTransport }
    internal enum PublisherStop { Pending, Confirmed }
    internal enum HttpStop { Pending, NoRegisteredWork, Confirmed }
    internal enum ResponseHistory { Unknown, Pending, NoWrites, AllReturned }
    internal enum ReceiverHistory { Unknown, Planned, Started, Blocked, Drained }
    internal enum RegistrationHistory { Unknown, Open, Closed }
    internal enum TransferHistory { Unknown, NoTransfers, Pending, AllSettled }

    internal sealed record Item(string Handle, MemberServicePin Pin, ConsumerId Consumer,
        Guid ActivationVersion, MemberBackendIntent? Backend)
    {
        internal Admission Evidence { get; init; } = Admission.Unknown;
        internal bool SealedTerminal { get; init; }
        // Preserve the distinction between missing history and a pending
        // acknowledgement without changing cleanup states or counters.
        internal bool DisputedTransport { get; init; }
        internal bool DisputedResponse { get; init; }
        // Independent of admission and any outstanding gateway or consumer writes.
        internal PublisherStop? LocalStop { get; init; }
        internal HttpStop? LocalHttpStop { get; init; }
        // The employee HTTP response belongs to the parent handle. It can
        // exist before any backend was opened, even for initialization alone.
        internal ResponseHistory ResponseWrites { get; init; } = ResponseHistory.Unknown;
        // A registration can still be in flight without an upstream session.
        internal ReceiverHistory Receiver { get; init; } = ReceiverHistory.Unknown;
        internal RegistrationHistory Registration { get; init; } = RegistrationHistory.Unknown;
        internal TransferHistory Transfers { get; init; } = TransferHistory.Unknown;
        // An inconsistent child can advance the seek position, never identify
        // a receiver or acquire a receipt. Its parent may still be verified.
        internal string? DisputedSessionId { get; init; }
        internal string Checkpoint => Handle + (Backend?.SessionId ?? DisputedSessionId);
        internal bool PendingChild => DisputedSessionId != null ||
            Backend != null && Evidence != Admission.Blocked;
        public override string ToString() => nameof(Item);
    }

    internal sealed record Page(IReadOnlyList<Item> Items, Cursor? Next)
    {
        internal int Skipped { get; init; }
        internal int Sealed { get; init; }
        internal string? Checkpoint => Next is Position p ? p.Handle + p.SessionId : null;
    }

    // null is unresolved, distinct from a verified withdrawal with no opens.
    internal Task<Page?> ReadAsync(Guid organizationId, Guid activationId, string grantId,
        Cursor? cursor = null, CancellationToken ct = default) =>
        ScanAsync(organizationId, activationId, grantId, cursor, Limit, seal: false, ct);

    // Only the durable worker resumes a database position. Both components
    // have fixed lengths and alphabets enforced by the intent tables.
    internal async Task<Page?> SealMissingAsync(MemberInvalidationProgress item, string grantId,
        int limit, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, Limit);
        if (item.BackendThrough != null || item.BackendAfter is not { } key) return null;
        Position? after = null;
        if (key.Length != 0)
        {
            if (key.Length is not (32 or 64) ||
                key.AsSpan(0, 32).ContainsAnyExcept("0123456789ABCDEF") ||
                key.AsSpan(32).ContainsAnyExcept("0123456789abcdef")) return null;
            after = new(item.OrganizationId, item.ActivationId, grantId, key[..32],
                key.Length == 64 ? key[32..] : null);
        }
        try
        {
            return await ScanAsync(item.OrganizationId, item.ActivationId, grantId, after, limit, seal: true, ct);
        }
        catch (Exception ex) when (ex.GetBaseException() is PostgresException
            { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected })
        {
            // A competing admission or close committed outside this snapshot.
            // Revisit the session scan with a fresh view of the winning row.
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    // A session can be found by grant before its reservation page is read.
    // Apply the same historical checks before contacting either receiver.
    internal sealed partial class OriginalTarget(MemberActivation activation, MemberServiceRequest request,
        MemberClient client, DateTimeOffset approvedAt, string transport, string publisherNode,
        MemberOpeningCoverage? coverage)
    {
        internal Item? Verify(MemberHandleIntent h, MemberBackendIntent? b)
        {
            if (h.ActivationId != activation.Id || h.GrantId != activation.GrantId ||
                h.ConsumerId != client.Consumer.Value || h.CreatedAt < activation.IssuedAt ||
                coverage != null && (coverage.GrantId != h.GrantId ||
                    coverage.ActivationVersion != h.ActivationVersion) ||
                b != null && (b.Handle != h.Handle || b.ExecutionBinding != request.ExecutionBinding ||
                    b.DefinitionDigest != request.DefinitionDigest || b.CreatedAt < h.CreatedAt ||
                    b.Transport != transport || b.PublisherNodeId != publisherNode)) return null;

            // Retirement rotates the activation version. An older opening may
            // still be cleaned up, but cannot supply its own proof of coverage.
            var pin = OriginalPin(activation, request, client, approvedAt, coverage?.ActivationVersion ?? h.ActivationVersion);
            return pin.Stamp == h.Stamp ? new(h.Handle, pin, client.Consumer, h.ActivationVersion, b) : null;
        }

        internal async Task ReadTransfersAsync(KoratDbContext db, List<Item> items, bool seal,
            bool requireAdmission, CancellationToken ct)
        {
            if (items.Count == 0) return;
            var absent = await db.Database.SqlQueryRaw<bool>("""
                SELECT to_regclass('"MemberTransferCoverages"') IS NULL
                    AND to_regclass('"MemberTransferAttempts"') IS NULL AS "Value"
                """).SingleAsync(ct);
            if (absent && (await db.Database.GetAppliedMigrationsAsync(ct)).LastOrDefault() is
                "20261215130702_AddMemberPublisherStops" or "20261215175826_AddMemberHttpExecutions" or
                "20261215231604_AddMemberResponseWrites" or "20261216001154_AddMemberReceiverStops" or
                "20261216011859_AddMemberConsumerRegistrations") return;

            // Children can span pages. Count every attempt for each verified parent
            // here, including attempts whose claimed backend cannot be corroborated.
            var handles = items.Select(i => i.Handle).Distinct().ToArray();
            if (seal)
            {
                // A sender holds the open registration for share but updates
                // only its coverage. Closing the index can wait for that sender
                // without refreshing this repeatable-read snapshot. Lock the
                // counter too: a concurrent increment must force a fresh pass.
                await db.Database.ExecuteSqlAsync($"""
                    SELECT "Handle" FROM "MemberTransferCoverages"
                    WHERE "Handle" = ANY ({handles}) ORDER BY "Handle" FOR SHARE
                    """, ct);
            }
            var rows = await db.Database.SqlQuery<TransferCounts>($"""
                SELECT c."Handle", c."AttemptCount", COUNT(a."AttemptId") AS "Total",
                    COUNT(a."AttemptId") FILTER (WHERE a."ReceiverId" = c."ReceiverId"
                        AND a."AttemptId" <> {Guid.Empty} AND isfinite(a."ReservedAt")
                        AND s."StartedAt" IS NOT NULL AND s."BlockedAt" IS NULL
                        AND b."CreatedAt" >= h."CreatedAt"
                        AND b."Transport" = {transport} AND b."PublisherNodeId" = {publisherNode}
                        AND b."ExecutionBinding" = {request.ExecutionBinding}
                        AND b."DefinitionDigest" = {request.DefinitionDigest}
                        AND (NOT {requireAdmission} OR EXISTS (
                            SELECT 1 FROM "Sessions" admitted WHERE admitted."Id" = b."SessionId"))
                        AND (a."ClaimedAt" IS NULL OR
                            (isfinite(a."ClaimedAt") AND a."ClaimedAt" >= a."ReservedAt"))
                        AND (a."FinishedAt" IS NULL OR
                            (isfinite(a."FinishedAt") AND a."FinishedAt" >= COALESCE(a."ClaimedAt", a."ReservedAt")
                             AND (a."ClaimedAt" IS NOT NULL OR a."Withheld")))
                        AND (NOT a."Withheld" OR a."FinishedAt" IS NOT NULL)) AS "Exact",
                    COUNT(a."FinishedAt") AS "Finished"
                FROM "MemberTransferCoverages" c
                JOIN "MemberHandleIntents" h ON h."Handle" = c."Handle"
                JOIN "MemberConsumerRegistrations" i ON i."Handle" = c."Handle"
                    AND i."ReceiverId" = c."ReceiverId" AND i."ConsumerId" = h."ConsumerId"
                JOIN "MemberReceiverStops" s ON s."Handle" = c."Handle" AND s."ReceiverId" = c."ReceiverId"
                LEFT JOIN "MemberTransferAttempts" a ON a."Handle" = c."Handle"
                LEFT JOIN "MemberBackendIntents" b ON b."SessionId" = a."SessionId" AND b."Handle" = c."Handle"
                WHERE c."Handle" = ANY ({handles}) AND c."ReceiverId" <> {Guid.Empty}
                GROUP BY c."Handle", c."AttemptCount"
                """).ToDictionaryAsync(row => row.Handle, ct);
            for (var index = 0; index < items.Count; index++)
            {
                var item = items[index];
                if (item.Receiver == ReceiverHistory.Unknown || !rows.TryGetValue(item.Handle, out var row) ||
                    row.AttemptCount != row.Total || row.Exact != row.Total) continue;
                var state = row.Total == 0 ? TransferHistory.NoTransfers :
                    row.Finished == row.Total ? TransferHistory.AllSettled : TransferHistory.Pending;
                items[index] = item with { Transfers = state };
            }
        }

        internal async Task<Dictionary<string, HttpExecutionHistory>> ReadHttpExecutionsAsync(KoratDbContext db,
            string[] ids, CancellationToken ct)
        {
            // Aggregate all rows for each verified session before checking identities. A row with
            // different pins must be visible even if the confirmed matching count looks complete.
            var executions = from e in db.Set<MemberHttpExecution>()
                             join b in db.Set<MemberBackendIntent>() on e.SessionId equals b.SessionId
                             join h in db.Set<MemberHandleIntent>() on b.Handle equals h.Handle
                             where ids.Contains(e.SessionId)
                             select new
                             {
                                 e.SessionId,
                                 Confirmed = e.ConfirmedAt != null,
                                 Exact = e.ReservedAt > DateTimeOffset.MinValue &&
                                     (e.ConfirmedAt == null || e.ConfirmedAt >= e.ReservedAt && e.ConfirmedAt < DateTimeOffset.MaxValue) &&
                                     e.ExecutionId != Guid.Empty && e.ConnectionId == ConnectionId.AggregatorPrefix + h.Handle &&
                                     e.Handle == h.Handle && e.OrganizationId == request.OrganizationId &&
                                     e.AccountId == activation.AccountId && e.ConsumerId == h.ConsumerId &&
                                     e.ActivationId == h.ActivationId && e.ActivationVersion == h.ActivationVersion &&
                                     e.GrantId == h.GrantId && e.SpaceId == request.SpaceId && e.ServerId == request.ServerId &&
                                     e.Transport == b.Transport && e.ExecutionBinding == b.ExecutionBinding &&
                                     e.DefinitionDigest == b.DefinitionDigest
                             };
            return await executions.GroupBy(e => e.SessionId)
                .Select(g => new
                {
                    SessionId = g.Key,
                    Total = g.LongCount(),
                    Exact = g.LongCount(e => e.Exact),
                    ExactConfirmed = g.LongCount(e => e.Exact && e.Confirmed)
                })
                .ToDictionaryAsync(e => e.SessionId, e => new HttpExecutionHistory(e.Total, e.Exact, e.ExactConfirmed), ct);
        }
    }

    private sealed record TransferCounts(string Handle, long AttemptCount, long Total, long Exact, long Finished);

    internal sealed record HttpExecutionHistory(long Total, long Exact, long ExactConfirmed);

    internal static async Task<OriginalTarget?> ReadTargetAsync(KoratDbContext db, Guid organizationId,
        Guid activationId, string grantId, CancellationToken ct)
    {
        // Re-read the exact original assignment even after a session scan.
        // A new invitation for the same person cannot stand in for it.
        var closed = db.ClosedRecipientActivations().Where(id => id == activationId);
        var target = await (from a in db.Set<MemberActivation>()
                            join r in db.Set<MemberServiceRequest>() on a.RequestId equals r.Id
                            join g in db.Grants on a.GrantId equals g.Id
                            join p in db.Set<OrganizationPublication>() on r.PublicationId equals p.Id
                            where a.Id == activationId && a.GrantId == grantId && r.OrganizationId == organizationId &&
                                a.InvalidationCompletedAt == null &&
                                a.AccountId == r.EmployeeId && a.AssignmentId == r.AssignmentId &&
                                a.MemberGeneration == r.MemberGeneration &&
                                (a.ExpiresAt == MemberActivation.UntilRevoked || a.ExpiresAt == r.ExpiresAt) &&
                                g.MemberActivationId == a.Id &&
                                ((a.RevokedAt != null && g.Status == GrantStatus.Revoked && g.RevokedAt != null) ||
                                    closed.Contains(a.Id)) &&
                                g.SpaceId == r.SpaceId && g.McpServerId == r.ServerId &&
                                g.ApprovedAt == r.DecidedAt && g.ApprovedDefinitionDigest == r.DefinitionDigest &&
                                p.BindingId == r.BindingId && p.ServerId == r.ServerId && p.Approved == true &&
                                p.CandidateId == r.CandidateId && p.SourceRevision == r.SourceRevision &&
                                p.ExecutionBinding == r.ExecutionBinding && p.DefinitionDigest == r.DefinitionDigest &&
                                p.Mode == r.Mode && p.PublisherId == r.PublisherId && p.RecipientId == r.EmployeeId &&
                                p.RecipientAssignmentId == r.AssignmentId && p.RecipientGeneration == r.MemberGeneration
                            select new { Activation = a, Request = r, g.ConsumerId, g.ApprovedByUserId, g.ApprovedAt,
                                p.PublisherNode })
            .AsNoTracking().SingleOrDefaultAsync(ct);
        if (target == null) return null;

        var activation = target.Activation;
        var request = target.Request;
        var client = new MemberClient(new(new(organizationId), new(activation.AccountId), activation.MemberGeneration),
            new(request.SpaceId), request.ClientId);
        if (target.ConsumerId != client.Consumer.Value || target.ApprovedByUserId != request.OwnerId.ToString("N"))
            return null;

        // Detached bindings and retired publications retain the original
        // address. Today's profile may already point at a different node.
        if (!await db.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM "OrganizationSpaceBindings"
            WHERE "Id" = {request.BindingId} AND "OrganizationId" = {organizationId}
                AND "SpaceId" = {request.SpaceId} AND "OwnerId" = {request.OwnerId}
            """).AnyAsync(ct)) return null;
        var transport = request.Mode switch
        {
            "anonymousHttp" when target.PublisherNode is null => McpServerTransports.HttpCloud,
            "localProfile" when NodeId.IsWellFormed(target.PublisherNode) => "Stdio",
            _ => null
        };
        return transport is null ? null :
            new(activation, request, client, target.ApprovedAt, transport, target.PublisherNode ?? "",
                await ReadCoverageAsync(db, activationId, ct));
    }

    private async Task<Page?> ScanAsync(Guid organizationId, Guid activationId, string grantId,
        Cursor? cursor, int limit, bool seal, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var after = cursor as Position;
        if (cursor != null && (after == null || after.OrganizationId != organizationId ||
            after.ActivationId != activationId || after.GrantId != grantId)) return null;

        await using var db = await databases.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var target = await ReadTargetAsync(db, organizationId, activationId, grantId, ct);
        if (target is null) return null;

        var page = await ReadPageAsync(db, target, organizationId, activationId, grantId, after, limit,
            seal ? ReadMode.Seal : ReadMode.Inspect, null, ct);
        await tx.CommitAsync(ct);
        return page;
    }

    private enum ReadMode { Inspect, Seal, VerifyCompletion }

    private static async Task<Page?> ReadPageAsync(KoratDbContext db, OriginalTarget target,
        Guid organizationId, Guid activationId, string grantId, Position? after, int limit, ReadMode mode,
        Item? previousParent, CancellationToken ct)
    {
        var seal = mode == ReadMode.Seal;
        // Seek both indexes in database order. The previous handle can still
        // have children. If it has none left, suppress its synthetic null row.
        var handles = after == null ? db.Set<MemberHandleIntent>().AsQueryable() :
            db.Set<MemberHandleIntent>().FromSql($"""
                SELECT * FROM "MemberHandleIntents" WHERE "Handle" >= {after.Handle}
                """);
        var backends = after == null ? db.Set<MemberBackendIntent>().AsQueryable() :
            db.Set<MemberBackendIntent>().FromSql($"""
                SELECT * FROM "MemberBackendIntents"
                WHERE ("Handle", "SessionId") > ({after.Handle}, {after.SessionId ?? ""})
                """);
        var previous = after?.Handle;
        var rows = await (from h in handles
                          join child in backends on h.Handle equals child.Handle into children
                          from b in children.DefaultIfEmpty()
                          where h.ActivationId == activationId && h.GrantId == grantId &&
                              (h.Handle != previous || b != null)
                          orderby h.Handle, b.SessionId
                          select new { Handle = h, Backend = b })
            .AsNoTracking().Take(limit + 1).ToArrayAsync(ct);

        var items = new List<Item>(limit);
        List<Item>? continued = null;
        foreach (var row in rows.Take(limit))
        {
            if (target.Verify(row.Handle, row.Backend) is not { } verified)
            {
                if (!seal) return null;
                // The parent has its own conditional close. Keep only a seek
                // key for the disputed child, outside the set we can seal.
                if (row.Backend is { } disputed && target.Verify(row.Handle, null) is { } parent)
                    items.Add(parent with { DisputedSessionId = disputed.SessionId });
                continue;
            }
            // Only the final, single-snapshot reader can reuse parent counts
            // across pages. Do not carry any child evidence over this boundary.
            if (mode == ReadMode.VerifyCompletion && previousParent?.Handle == verified.Handle)
            {
                continued ??= [];
                continued.Add(verified with
                {
                    ResponseWrites = previousParent.ResponseWrites, DisputedResponse = previousParent.DisputedResponse,
                    Registration = previousParent.Registration,
                    Receiver = previousParent.Receiver, Transfers = previousParent.Transfers
                });
            }
            else items.Add(verified);
        }
        var next = rows.Length > limit
            ? new Position(organizationId, activationId, grantId, rows[limit - 1].Handle.Handle,
                rows[limit - 1].Backend?.SessionId)
            : null;
        await ReadResponsesAsync(db, items, ct);
        await ReadRegistrationsAsync(db, items, seal, ct);
        await ReadReceiversAsync(db, items, seal, ct);
        await target.ReadTransfersAsync(db, items, seal, mode == ReadMode.VerifyCompletion, ct);
        if (continued != null) items.InsertRange(0, continued);
        var sealedCount = mode == ReadMode.Inspect ? 0 : await ReadAdmissionsAsync(db, target, items, seal, ct);
        return new(items, next) { Skipped = Math.Min(rows.Length, limit) - items.Count, Sealed = sealedCount };
    }

    private static async Task ReadRegistrationsAsync(KoratDbContext db, List<Item> items, bool seal,
        CancellationToken ct)
    {
        if (items.Count == 0 ||
            await MemberConsumerIndex.SchemaAsync(db, ct) != MemberConsumerIndex.Schema.Indexed) return;
        // Each parent on this page passed OriginalTarget.Verify in this same
        // snapshot. The registration belongs to that immutable parent and its
        // original receiver, even when several children span a page boundary.
        var handles = items.Select(i => i.Handle).Distinct().ToArray();
        var consumer = items[0].Consumer.Value;
        var registrations = db.Set<MemberConsumerRegistration>().Where(i =>
            handles.Contains(i.Handle) && i.ConsumerId == consumer &&
            db.Set<MemberReceiverStop>().Any(s => s.Handle == i.Handle && s.ReceiverId == i.ReceiverId));
        if (seal)
            await registrations.Where(i => !i.Closed)
                .ExecuteUpdateAsync(set => set.SetProperty(i => i.Closed, true), ct);
        var states = await registrations.ToDictionaryAsync(i => i.Handle, i => i.Closed, ct);
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            if (states.TryGetValue(item.Handle, out var closed))
                items[index] = item with { Registration = closed ? RegistrationHistory.Closed : RegistrationHistory.Open };
        }
    }

    private static async Task ReadReceiversAsync(KoratDbContext db, List<Item> items, bool seal,
        CancellationToken ct)
    {
        if (items.Count == 0) return;
        // A recovery node may precede the upgrade. A missing table on a
        // current database is an error, never evidence of a completed drain.
        var absent = await db.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('"MemberReceiverStops"') IS NULL AS "Value"
            """).SingleAsync(ct);
        if (absent && (await db.Database.GetAppliedMigrationsAsync(ct)).LastOrDefault() is
            "20261215175826_AddMemberHttpExecutions" or "20261215231604_AddMemberResponseWrites")
            return;

        var handles = items.Select(i => i.Handle).Distinct().ToArray();
        if (seal)
        {
            // Only the verified withdrawal snapshot can prevent a late start.
            // Start and block contend on the same row. An in-flight start
            // forces a fresh snapshot or leaves the original owner responsible.
            await db.Database.ExecuteSqlAsync($"""
                UPDATE "MemberReceiverStops" s SET "BlockedAt" = statement_timestamp()
                FROM "MemberHandleIntents" h
                WHERE s."Handle" = ANY ({handles}) AND h."Handle" = s."Handle"
                    AND s."StartedAt" IS NULL AND s."BlockedAt" IS NULL AND s."DrainedAt" IS NULL
                    AND h."CreatedAt" <= statement_timestamp()
                """, ct);
        }
        var rows = await (from s in db.Set<MemberReceiverStop>()
                          join h in db.Set<MemberHandleIntent>() on s.Handle equals h.Handle
                          where handles.Contains(s.Handle)
                          select new { Stop = s, h.CreatedAt })
            .AsNoTracking().ToDictionaryAsync(r => r.Stop.Handle, ct);
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (!rows.TryGetValue(item.Handle, out var row) || row.Stop.ReceiverId == Guid.Empty) continue;
            var status = (row.Stop.StartedAt, row.Stop.BlockedAt, row.Stop.DrainedAt) switch
            {
                (null, null, null) => ReceiverHistory.Planned,
                (null, { } b, null) when b >= row.CreatedAt => ReceiverHistory.Blocked,
                ({ } s, null, null) when s >= row.CreatedAt => ReceiverHistory.Started,
                ({ } s, null, { } d) when s >= row.CreatedAt && d >= s => ReceiverHistory.Drained,
                _ => ReceiverHistory.Unknown
            };
            items[i] = item with { Receiver = status };
        }
    }

    private static async Task ReadResponsesAsync(KoratDbContext db, List<Item> items, CancellationToken ct)
    {
        if (items.Count == 0) return;
        // Recovery runs independently of employee entry. A recovery-only
        // node may encounter the preceding schema before the migration job.
        // Continue old cleanup with unknown history. Other SQL failures must
        // still abort this snapshot instead of reporting a successful pass.
        var absent = await db.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('"MemberResponseCoverages"') IS NULL
                AND to_regclass('"MemberResponseWrites"') IS NULL AS "Value"
            """).SingleAsync(ct);
        if (absent && (await db.Database.GetAppliedMigrationsAsync(ct)).LastOrDefault() ==
            "20261215175826_AddMemberHttpExecutions") return;
        var handles = items.Select(i => i.Handle).Distinct().ToArray();
        // Count every attempt, including inconsistent rows. Filtering out a
        // mismatch before counting could make incomplete history look complete.
        var history = await (from c in db.Set<MemberResponseCoverage>()
                             join h in db.Set<MemberHandleIntent>() on c.Handle equals h.Handle
                             where handles.Contains(c.Handle)
                             select new
                             {
                                 c.Handle, c.AttemptCount,
                                 Total = db.Set<MemberResponseWrite>().LongCount(w => w.Handle == c.Handle),
                                 Confirmed = db.Set<MemberResponseWrite>().LongCount(w =>
                                     w.Handle == c.Handle && w.ConfirmedAt != null),
                                 Exact = db.Set<MemberResponseWrite>().LongCount(w =>
                                     w.Handle == c.Handle && w.ActivationId == h.ActivationId &&
                                     w.ActivationVersion == h.ActivationVersion && w.Stamp == h.Stamp &&
                                     w.GrantId == h.GrantId && w.ConsumerId == h.ConsumerId &&
                                     w.AttemptId != Guid.Empty && w.ReservedAt >= h.CreatedAt &&
                                     (w.ConfirmedAt == null || w.ConfirmedAt >= w.ReservedAt))
                             }).ToDictionaryAsync(row => row.Handle, ct);
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            if (!history.TryGetValue(item.Handle, out var row) || row.AttemptCount != row.Total) continue;
            var state = row.Total == 0 ? ResponseHistory.NoWrites :
                row.Total == row.Exact && row.Total == row.Confirmed ? ResponseHistory.AllReturned : ResponseHistory.Pending;
            items[index] = item with { ResponseWrites = state, DisputedResponse = row.Total != row.Exact };
        }
    }

    // Only verified children from this repeatable-read snapshot are eligible.
    // Admission commits a receipt and session together. Never update a receipt
    // it won, or turn an active row terminal ahead of transport cleanup.
    private static async Task<int> ReadAdmissionsAsync(KoratDbContext db, OriginalTarget target,
        List<Item> items, bool seal, CancellationToken ct)
    {
        var ids = items.Where(i => i.Backend != null).Select(i => i.Backend!.SessionId).ToArray();
        if (ids.Length == 0) return 0;
        if (seal)
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "MemberSessionReceipts" ("SessionId", "Sealed")
                SELECT b."SessionId", TRUE FROM "MemberBackendIntents" b
                WHERE b."SessionId" = ANY ({ids})
                  AND NOT EXISTS (SELECT 1 FROM "Sessions" s WHERE s."Id" = b."SessionId")
                ON CONFLICT ("SessionId") DO NOTHING
                """, ct);

        // Join by ID alone. Filtering by the expected address in the join
        // would make a conflicting session look like a blocked late open.
        var history = await (from r in db.Set<MemberSessionReceipt>()
                             join session in db.Sessions on r.SessionId equals session.Id into sessions
                             from s in sessions.DefaultIfEmpty()
                             join stop in db.Set<MemberPublisherStop>() on r.SessionId equals stop.SessionId into stops
                             from p in stops.DefaultIfEmpty()
                             where ids.Contains(r.SessionId)
                             select new { r.SessionId, r.Sealed, r.HttpExecutionCount, Session = s, Stop = p })
            .AsNoTracking().ToDictionaryAsync(x => x.SessionId, ct);
        var executions = await target.ReadHttpExecutionsAsync(db, ids, ct);
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.Backend is not { } backend) continue;
            var http = backend.Transport == McpServerTransports.HttpCloud;
            if (!history.TryGetValue(backend.SessionId, out var entry))
            {
                if (http) items[i] = item with { LocalHttpStop = HttpStop.Pending };
                continue;
            }

            var workerHistory = executions.GetValueOrDefault(backend.SessionId);
            var hasHttpHistory = entry.HttpExecutionCount != null || workerHistory != null;
            var evidence = entry.Session switch
            {
                // A persisted installation or execution history requires corroboration.
                null when entry.Sealed && entry.Stop is null && !hasHttpHistory => Admission.Blocked,
                { } s when s.GrantId == item.Pin.GrantId && s.ConsumerId == item.Consumer.Value &&
                    s.SpaceId == item.Pin.SpaceId && s.McpServerId == item.Pin.ServerId &&
                    MatchesAdmission(s, backend, entry.Sealed) => Admission.RequiresTransport,
                _ => Admission.Unknown
            };
            PublisherStop? local = null;
            if (entry.Stop is { } stop)
            {
                if (evidence != Admission.RequiresTransport || backend.Transport != "Stdio" ||
                    stop.SessionId != backend.SessionId || stop.Handle != item.Handle ||
                    stop.SpaceId != item.Pin.SpaceId || stop.ServerId != item.Pin.ServerId ||
                    stop.ConsumerId != item.Consumer.Value || stop.GrantId != item.Pin.GrantId ||
                    stop.ActivationId != item.Pin.ActivationId || stop.ActivationVersion != item.ActivationVersion ||
                    stop.ExecutionBinding != backend.ExecutionBinding || stop.DefinitionDigest != backend.DefinitionDigest ||
                    stop.PublisherNodeId != backend.PublisherNodeId ||
                    stop.Epoch == Guid.Empty || stop.LeaseId == Guid.Empty ||
                    stop.ReservedAt == DateTimeOffset.MinValue || stop.ConfirmedAt == DateTimeOffset.MaxValue ||
                    stop.ConfirmedAt < stop.ReservedAt)
                    evidence = Admission.Unknown;
                else
                    local = stop.ConfirmedAt is null ? PublisherStop.Pending : PublisherStop.Confirmed;
            }
            HttpStop? httpStop = null;
            if ((http && evidence != Admission.Blocked) || hasHttpHistory)
            {
                httpStop = HttpStop.Pending;
                if (http && entry.Sealed && evidence == Admission.RequiresTransport)
                {
                    if (entry.HttpExecutionCount == 0 && workerHistory is null)
                        httpStop = HttpStop.NoRegisteredWork;
                    else if (entry.HttpExecutionCount is > 0 and var expected && workerHistory is { } workers &&
                        workers.Total == expected && workers.ExactConfirmed == workers.Total)
                        httpStop = HttpStop.Confirmed;
                }
            }
            var terminal = entry.Sealed && evidence == Admission.RequiresTransport &&
                entry.Session?.EndedAt is { } end && end != DateTimeOffset.MinValue && end != DateTimeOffset.MaxValue;
            var disputed = http
                ? entry.HttpExecutionCount != (workerHistory?.Total ?? 0) || workerHistory?.Total != workerHistory?.Exact
                : hasHttpHistory || entry.Sealed && local is null;
            items[i] = item with
            {
                Evidence = evidence, LocalStop = local, LocalHttpStop = httpStop, SealedTerminal = terminal,
                DisputedTransport = evidence == Admission.RequiresTransport && (disputed || entry.Sealed && !terminal)
            };
        }
        return history.Values.Count(x => x.Sealed);
    }

    // Both the grant scan and the reservation scan must recognize the
    // original receiver. Only an admitted session can have an open receipt.
    internal static bool MatchesAdmission(SessionRecord session, MemberBackendIntent backend, bool? sealedReceipt) =>
        session.Id == backend.SessionId && session.PublisherNodeId == backend.PublisherNodeId &&
        session.ClientNodeId == WellKnownNodeIds.AggregatorSentinelNodeId &&
        session.AgentConnectionId == ConnectionId.AggregatorPrefix + backend.Handle &&
        !string.IsNullOrWhiteSpace(session.HomeGatewayId) &&
        (session.Status switch
        {
            SessionStatus.Active => sealedReceipt == false && session.EndedAt is null && session.CloseReason is null,
            SessionStatus.Closed or SessionStatus.Failed =>
                sealedReceipt == true && session.EndedAt != null && session.CloseReason != null,
            _ => false
        });

    // Retirement rotates the activation version. Recreate the opening stamp
    // from the historical request and grant, independent of today's directory.
    internal static MemberServicePin OriginalPin(MemberActivation a, MemberServiceRequest r, MemberClient client,
        DateTimeOffset approvedAt, Guid openingVersion)
    {
        var key = new MemberBindingKey(a.Id, a.AuthorizationId, a.AccountId, r.ApplicationId, r.ClientId,
            r.SpaceId, r.ServerId);
        var account = new AssignedAccount(client.Session.User, a.MemberGeneration);
        var service = new SharedService(client.Session.Organization, client.Space, new(r.ServerId));
        var review = new ReviewedPublication(service, r.CandidateId, r.DefinitionDigest);
        var binding = new LiveMemberBinding(key, openingVersion, r.ApplicationVersion, r.Resource, r.RedirectDigest,
            r.OfflineAccess, r.BindingId, r.PublicationId, r.SourceRevision, r.ExecutionBinding, r.Mode,
            new(new(a.GrantId), client, a.ConsentRevision, review),
            new(a.AssignmentId, account, a.MemberGeneration, a.PathExpiresAt), a.ExpiresAt);
        return new(a.Id, a.AuthorizationId, a.AccountId, r.ApplicationId, r.ClientId, r.SpaceId, r.ServerId,
            a.GrantId, r.OwnerId, MemberServicePolicy.Stamp(binding, account, approvedAt, new UserId(r.OwnerId)));
    }
}
