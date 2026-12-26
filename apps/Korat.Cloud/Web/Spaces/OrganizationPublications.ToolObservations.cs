using System.Data;
using System.Security.Cryptography;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    private sealed class ReadClaim
    {
        public Guid Ticket { get; } = Guid.NewGuid();
        public bool Interrupted { get; set; }
        public MemberToolObservationCapacity.Admission? Admission { get; set; }
    }

    // Reserve the grant before touching the stream and snapshot tables. A failed
    // installation must still retire other sessions' pending or completed reads.
    internal Task<MemberToolReading> ObserveMemberToolsAsync(MemberToolScope scope,
        MemberToolOperation operation, Guid revision, MemberToolDefinitions? definitions, CancellationToken ct)
    {
        if (maintenanceGate?.ObservationCapacity is not null &&
            operation is MemberToolOperation.Begin or MemberToolOperation.Restart)
            return BeginWithCapacityAsync();
        return ObserveCoreAsync(scope, operation, revision, definitions, null, ct);

        async Task<MemberToolReading> BeginWithCapacityAsync()
        {
            var claim = new ReadClaim();
            try
            {
                var result = await ObserveCoreAsync(scope, operation, revision, definitions, claim, ct);
                if (result.Status == MemberToolStatus.Pending && claim.Admission is { } permit)
                    return result with { Admission = permit };
                if (claim.Admission is { } unused) await unused.FinishAsync();
                return result;
            }
            catch
            {
                if (claim.Admission is { } unacknowledged) await unacknowledged.FinishAsync();
                throw;
            }
        }
    }

    private async Task<MemberToolReading> ObserveCoreAsync(MemberToolScope scope, MemberToolOperation operation,
        Guid revision, MemberToolDefinitions? definitions, ReadClaim? claim, CancellationToken ct)
    {
        // In the disposable maintenance fixture, enter before either serializable
        // transaction. Release on return, including between upstream page fetches.
        using var budget = maintenanceGate is null ? null : CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (budget is not null)
        {
            budget.CancelAfter(TimeSpan.FromSeconds(5));
            ct = budget.Token;
        }
        using var observation = maintenanceGate is null ? null :
            await maintenanceGate.ObserveAsync(scope.Pin.ActivationId, ct);
        await using var coordination = maintenanceGate is null ? null :
            await MemberToolMaintenanceSession.AcquireAsync(factory, maintenanceGate.InstallationId, scope.Pin.ActivationId, ct,
                budget: maintenanceGate.Budget && operation is MemberToolOperation.Complete or MemberToolOperation.CompleteDiscovery);
        if (operation is MemberToolOperation.Begin or MemberToolOperation.Restart or MemberToolOperation.Change)
        {
            claim ??= new ReadClaim();
            var reserved = await ObserveMemberToolStepAsync(scope, operation, revision, definitions, claim, true, coordination, ct);
            if (reserved.Status != MemberToolStatus.Pending) return reserved;
            if (claim.Interrupted)
            {
                if (operation == MemberToolOperation.Change) revision = Guid.Empty;
                else operation = MemberToolOperation.Restart;
            }
        }
        return await ObserveMemberToolStepAsync(scope, operation, revision, definitions, claim, false, coordination, ct);
    }

    // Both steps revalidate the exact authority. No transaction spans a page fetch.
    private async Task<MemberToolReading> ObserveMemberToolStepAsync(MemberToolScope scope,
        MemberToolOperation operation, Guid revision, MemberToolDefinitions? definitions,
        ReadClaim? claim, bool reserve, MemberToolMaintenanceSession? coordination, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (!db.Database.IsNpgsql()) return MemberToolReading.Unsupported;
        await using var pinned = coordination is null ? null : await coordination.BeginStepAsync(db, ct);
        await using var tx = pinned is null ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct)
            : (await db.Database.UseTransactionAsync(pinned, ct))!;
        if (coordination is not null) await coordination.VerifyStepAsync(db, ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct);

        var session = await MemberSessionReceipt.ReadActiveSessionAsync(db, scope.SessionId, ct);
        if (session is null || session.ConsumerId != scope.Consumer || session.GrantId.Value != scope.Pin.GrantId)
            return MemberToolReading.Unavailable;
        // Use the opening lock order. Among other things this revalidates
        // both memberships, the approval, original handle and consumer index.
        var check = await ResolveMemberSessionAsync(db, session, opening: true, TimeSpan.Zero, ct);
        if (check is not { } verified || MemberServicePolicy.Pin(verified.Service) != scope.Pin)
            return MemberToolReading.Unavailable;
        var binding = verified.Service.Binding;
        if (binding.Mode != "anonymousHttp" || binding.ExecutionBinding != binding.SourceRevision ||
            session.PublisherNodeId.Value != "" ||
            verified.Service.Target.Server.Transport != McpServerTransports.HttpCloud)
            return MemberToolReading.Unsupported;

        // A close can leave the underlying approval active. Lock both the
        // receipt and original session after the authority checks above.
        var active = await db.Database.SqlQuery<string>($"""
            SELECT s."Id" AS "Value"
            FROM "MemberSessionReceipts" r JOIN "Sessions" s ON s."Id" = r."SessionId"
            WHERE s."Id" = {scope.SessionId} AND NOT r."Sealed" FOR SHARE OF r, s
            """).SingleOrDefaultAsync(ct);
        if (active != scope.SessionId || !verified.Within()) return MemberToolReading.Unavailable;

        if (reserve)
        {
            await tx.CreateSavepointAsync("before_head", ct);
            try
            {
                // A serializable search for a missing ticket can conflict with
                // inserts for unrelated activations in the same small index.
                // Let the unique key arbitrate the common, empty case first.
                var inserted = await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO "MemberToolReadHeads" ("ActivationId", "GrantId", "Revision")
                    VALUES ({binding.Key.ActivationId}, {session.GrantId.Value}, {claim!.Ticket})
                    ON CONFLICT ("ActivationId") DO NOTHING
                    """, ct);
                if (inserted == 0)
                {
                    // An outstanding ticket breaks continuity. Never replay a
                    // failed reservation or replace another grant's ticket.
                    var updated = await db.Database.ExecuteSqlAsync($"""
                        UPDATE "MemberToolReadHeads" SET "Revision" = {claim.Ticket}
                        WHERE "ActivationId" = {binding.Key.ActivationId}
                          AND "GrantId" COLLATE "C" = {session.GrantId.Value}
                        """, ct);
                    if (updated != 1) return MemberToolReading.Unavailable;
                    claim.Interrupted = true;
                }
                else if (inserted != 1) return MemberToolReading.Unavailable;
                if (!verified.Within()) return MemberToolReading.Unavailable;
                await tx.CommitAsync(ct);
                return verified.Within() ? new(MemberToolStatus.Pending, claim.Ticket) : MemberToolReading.Unavailable;
            }
            catch (Exception e) when (e.GetBaseException() is PostgresException
                                     { SqlState: PostgresErrorCodes.LockNotAvailable })
            {
                // If the reservation table itself is busy, retire the old revision
                // directly under the same grant locks. Do not publish this attempt.
                await tx.RollbackToSavepointAsync("before_head", ct);
                await db.Database.ExecuteSqlAsync($"""
                    UPDATE "MemberToolObservations" SET "Revision" = {Guid.NewGuid()},
                        "Status" = 'unavailable', "CanCompare" = FALSE, "UpdatedAt" = {clock.GetUtcNow()}
                    WHERE "ActivationId" = {scope.Pin.ActivationId} AND "GrantId" = {session.GrantId.Value}
                    """, ct);
                if (verified.Within()) await tx.CommitAsync(ct);
                return MemberToolReading.Unavailable;
            }
        }

        // A superseded installer, reader or callback cannot publish through
        // an outstanding claim. Consume the winning claim with the pending row.
        var head = await db.Set<MemberToolReadHead>().FromSql($"""
            SELECT * FROM "MemberToolReadHeads" WHERE "ActivationId" = {scope.Pin.ActivationId} FOR UPDATE
            """).SingleOrDefaultAsync(ct);
        if (head is not null && head.GrantId != session.GrantId.Value) return MemberToolReading.Unavailable;
        if (claim is null ? head is not null : head?.Revision != claim.Ticket)
            return MemberToolReading.Unavailable;
        if (claim is not null) db.Remove(head!);

        // A backend session can survive multiple HTTP notification streams.
        // Only an uninterrupted GET can carry versions between discoveries.
        var stream = await db.Set<MemberToolStream>().FromSql($"""
            SELECT * FROM "MemberToolStreams" WHERE "SessionId" = {scope.SessionId} FOR SHARE
            """).AsNoTracking().SingleOrDefaultAsync(ct);
        // A negotiated stream that ended is a gap, distinct from a service
        // that never established a stream. A later GET has its own identity.
        if (stream is { Connected: false }) return MemberToolReading.Unavailable;
        var connected = stream?.StreamId;
        var marker = connected ?? Guid.Empty;
        if (await db.Set<MemberToolStreamGap>().AnyAsync(g => g.SessionId == scope.SessionId &&
            g.StreamId == marker, ct)) return MemberToolReading.Unavailable;
        var row = await db.Set<MemberToolObservation>().FromSql($"""
            SELECT * FROM "MemberToolObservations"
            WHERE "ActivationId" = {scope.Pin.ActivationId} FOR UPDATE
            """).SingleOrDefaultAsync(ct);
        var organization = binding.Approval.Client.Session.Organization.Value;
        var account = coordination?.Budget;
        if (account is not null && account.OrganizationId != organization) return MemberToolReading.Unavailable;
        if (row is null)
        {
            if (operation is not (MemberToolOperation.Begin or MemberToolOperation.Restart))
                return MemberToolReading.Unavailable;
            row = new MemberToolObservation
            {
                ActivationId = binding.Key.ActivationId, ActivationVersion = binding.ActivationVersion,
                GrantId = session.GrantId.Value, OrganizationId = organization,
                ConsumerId = session.ConsumerId.Value, SpaceId = session.SpaceId.Value,
                ServerId = session.McpServerId.Value, SourceRevision = binding.SourceRevision,
                ExecutionBinding = binding.ExecutionBinding, Stamp = scope.Pin.Stamp,
                SessionId = scope.SessionId, Status = "unavailable"
            };
            db.Add(row);
        }
        else if (row.ActivationVersion != binding.ActivationVersion || row.OrganizationId != organization ||
            row.GrantId != session.GrantId.Value || row.ConsumerId != session.ConsumerId.Value ||
            row.SpaceId != session.SpaceId.Value || row.ServerId != session.McpServerId.Value ||
            row.SourceRevision != binding.SourceRevision || row.ExecutionBinding != binding.ExecutionBinding ||
            row.Stamp != scope.Pin.Stamp)
            return MemberToolReading.Unavailable;

        var capacity = maintenanceGate?.ObservationCapacity;
        if (capacity is not null)
        {
            if (operation is MemberToolOperation.Begin or MemberToolOperation.Restart)
            {
                claim!.Admission = await capacity.TryAdmitAsync(db, factory, organization, scope, claim.Ticket, ct);
                // The first transaction's durable read head continues to fence
                // this activation on refusal, missing authority, or a failed commit.
                if (claim.Admission is null) return MemberToolReading.Unavailable;
            }
            else if (operation is MemberToolOperation.Complete or MemberToolOperation.CompleteDiscovery &&
                !await capacity.OwnsRevisionAsync(db, organization, row.ActivationId, revision, ct))
                return MemberToolReading.Unavailable;
        }

        var reviewLimit = ReviewLimit(organization);
        var capturedAt = row.SnapshotCapturedAt;
        var usableSnapshot = !reviewLimit.HasValue ||
            ReviewDeadline(capturedAt, reviewLimit.Value, await ReviewNowAsync(db, ct)).HasValue;
        // Only the exact complete attempt may replace retained evidence. In particular,
        // failure, stream negotiation, old callbacks and denied scopes never clear slots.
        var accepting = operation is MemberToolOperation.Complete or MemberToolOperation.CompleteDiscovery &&
            definitions is not null && row.Status == "pending" && row.Revision == revision &&
            row.ObserverId == scope.ObserverId && row.SessionId == scope.SessionId && row.StreamId == connected;
        // A read head, stream gap or change can retire the old evidence at
        // once. Do not install a replacement while an earlier HTTP start is
        // unresolved. Fail this exact read so a fresh discovery is required.
        if (accepting && await MemberActionStart.HasPendingForChangeAsync(db, row.ActivationId, row.GrantId, ct))
        {
            operation = MemberToolOperation.Fail;
            accepting = false;
        }
        var inherited = accepting && usableSnapshot && row.CanCompare;
        var beforeBytes = 0L;
        if (accepting && (reviewLimit.HasValue || account is not null))
        {
            if (account is not null) beforeBytes = (row.Snapshot?.LongLength ?? 0) + (row.Previous?.LongLength ?? 0);
            await tx.CreateSavepointAsync("before_acceptance", ct);
        }

        var result = ApplyObservation(row, scope, operation, revision, definitions, connected, usableSnapshot,
            claim?.Admission?.Attempt);
        if (capacity is not null && operation == MemberToolOperation.CompleteDiscovery &&
            result.Status == MemberToolStatus.Pending)
            await capacity.MoveRevisionAsync(db, organization, row.ActivationId, revision, result.Revision, ct);
        if (!verified.Within()) return MemberToolReading.Unavailable;
        if (db.ChangeTracker.HasChanges())
        {
            row.UpdatedAt = clock.GetUtcNow();
            await db.SaveChangesAsync(ct);
        }
        if (accepting && reviewLimit is { } limit)
        {
            // Saving can wait behind database work long enough to outlive the instance
            // used for comparison. Replay this complete listing from the locked pending
            // row, without inheriting its generations, under the same authority locks.
            if (inherited && !ReviewDeadline(capturedAt, limit, await ReviewNowAsync(db, ct)).HasValue)
            {
                await tx.RollbackToSavepointAsync("before_acceptance", ct);
                await db.Entry(row).ReloadAsync(ct);
                result = ApplyObservation(row, scope, operation, revision, definitions, connected, false);
                row.UpdatedAt = clock.GetUtcNow();
                await db.SaveChangesAsync(ct);
                inherited = false;
            }
            // Rotate first so the database can authenticate the new capture time.
            // Then discard an unusable predecessor, atomically with that acceptance.
            if (row.PreviousId.HasValue &&
                !ReviewDeadline(row.PreviousCapturedAt, limit, await ReviewNowAsync(db, ct)).HasValue)
            {
                row.PreviousId = null;
                row.Previous = null;
                await db.SaveChangesAsync(ct);
            }
        }
        if (accepting && account is not null)
        {
            var saved = await account.AdmitPairAsync(db, maintenanceGate!.InstallationId, row.ActivationId,
                revision, beforeBytes, ct);
            if (!saved)
            {
                // This also restores the completion and both dates written by BEFORE triggers.
                // Retire just the exact pending attempt. Keep its retained pair, charges and dates.
                await tx.RollbackToSavepointAsync("before_acceptance", ct);
                var retired = await db.Database.ExecuteSqlAsync($"""
                    UPDATE public."MemberToolObservations" SET "Status" = 'unavailable', "CanCompare" = FALSE,
                        "Revision" = {Guid.NewGuid()}
                    WHERE "ActivationId" = {row.ActivationId} AND "GrantId" = {scope.Pin.GrantId}
                        AND "OrganizationId" = {organization} AND "Status" = 'pending' AND "Revision" = {revision}
                        AND "ObserverId" = {scope.ObserverId} AND "SessionId" = {scope.SessionId}
                        AND "StreamId" IS NOT DISTINCT FROM {connected}
                    """, ct);
                if (retired != 1) return MemberToolReading.Unavailable;
                result = MemberToolReading.Unavailable;
            }
            await account.RecordDecisionAsync(db, row.ActivationId, revision, saved, ct);
        }
        if (!await ReviewableAsync() || !verified.Within()) return MemberToolReading.Unavailable;
        await tx.CommitAsync(ct);
        // A comparison can retain older bytes, and an expiry or budget decision
        // can rebuild or reject the pair. Bind only the snapshot this completion
        // actually committed, never a re-encoding of the reported listing.
        var digest = accepting && result.Status == MemberToolStatus.Current && row.Snapshot is { } accepted
            ? Convert.ToHexString(SHA256.HashData(accepted)) : null;
        if (!await ReviewableAsync() || !verified.Within()) return MemberToolReading.Unavailable;
        return digest is not null && !ct.IsCancellationRequested ? result with { SnapshotDigest = digest } : result;

        async Task<bool> ReviewableAsync()
        {
            if (reviewLimit is not { } limit || result.Status != MemberToolStatus.Current) return true;
            var now = await ReviewNowAsync(db, ct);
            return ReviewDeadline(row.SnapshotCapturedAt, limit, now).HasValue &&
                (!inherited || ReviewDeadline(capturedAt, limit, now).HasValue);
        }
    }

    private static MemberToolReading ApplyObservation(MemberToolObservation row, MemberToolScope scope,
        MemberToolOperation operation, Guid revision, MemberToolDefinitions? definitions, Guid? connected,
        bool usableSnapshot, Guid? initialRevision = null)
    {
        var sameStream = row.ObserverId == scope.ObserverId && row.SessionId == scope.SessionId;
        if (operation == MemberToolOperation.Change)
        {
            // Every live session of this exact grant can report a new change.
            // Only a continuous observation of the very same revision may
            // compare unchanged siblings on the next successful discovery.
            var continuous = usableSnapshot && sameStream && connected.HasValue && connected == row.StreamId &&
                row.Status == "current" && revision == row.Revision;
            row.CanCompare = false;
            row.Status = "unavailable";
            row.Revision = Guid.NewGuid();
            return continuous ? new(MemberToolStatus.Unavailable, row.Revision) : MemberToolReading.Unavailable;
        }
        if (operation is MemberToolOperation.Begin or MemberToolOperation.Restart)
        {
            // A second start can always replace a crashed or abandoned read.
            // Overlap, failure and connection changes break continuity.
            row.CanCompare = usableSnapshot && sameStream && connected.HasValue && row.StreamId == connected &&
                operation != MemberToolOperation.Restart && (row.Status == "current" ||
                row.Status == "unavailable" && revision != Guid.Empty && revision == row.Revision &&
                row.Snapshot is not null);
            row.Revision = initialRevision ?? Guid.NewGuid();
            row.Status = "pending";
            row.ObserverId = scope.ObserverId;
            row.SessionId = scope.SessionId;
            row.StreamId = connected;
            return new(MemberToolStatus.Pending, row.Revision);
        }
        // The notification GET can become ready during the first tools/list.
        // Retire that page set. Only the exact pending attempt may reserve one
        // fresh read on the established stream, never over a newer session.
        if (operation == MemberToolOperation.CompleteDiscovery)
        {
            if (sameStream && row.Status == "pending" && row.Revision == revision &&
                row.StreamId is null && connected.HasValue)
            {
                row.Revision = Guid.NewGuid();
                row.StreamId = connected;
                row.CanCompare = false;
                return new(MemberToolStatus.Pending, row.Revision);
            }
            operation = MemberToolOperation.Complete;
        }
        if (!sameStream || row.StreamId != connected)
            return MemberToolReading.Unavailable;
        if (operation == MemberToolOperation.Read)
            return usableSnapshot && row.Status == "current" && row.Snapshot is { } bytes
                ? new(MemberToolStatus.Current, row.Revision, row.SnapshotId, MemberToolSnapshot.Decode(bytes))
                : MemberToolReading.Unavailable;

        // Completion, failure and invalidation only affect the attempt that
        // originated them. A late callback cannot invalidate a replacement.
        if (row.Revision != revision ||
            row.Status != "pending" && !(operation == MemberToolOperation.Invalidate && row.Status == "current"))
            return MemberToolReading.Unavailable;
        var compare = usableSnapshot && row.CanCompare;
        row.CanCompare = false;
        if (operation != MemberToolOperation.Complete || definitions is null)
        {
            // Only a single notified change to a complete, continuously
            // observed catalog can preserve the unchanged siblings.
            var wasCurrent = row.Status == "current";
            row.Status = "unavailable";
            row.Revision = Guid.NewGuid();
            return wasCurrent ? new(MemberToolStatus.Unavailable, row.Revision) : MemberToolReading.Unavailable;
        }

        var previous = compare && row.Snapshot is { } saved ? MemberToolSnapshot.Decode(saved) : null;
        var snapshot = MemberToolSnapshot.Create(definitions, previous);
        if (previous is null || !snapshot.SameVersions(previous))
        {
            var encoded = snapshot.Encode();
            row.PreviousId = row.SnapshotId;
            row.Previous = row.Snapshot;
            row.SnapshotId = Guid.NewGuid();
            row.Snapshot = encoded;
        }
        row.Status = "current";
        return new(MemberToolStatus.Current, row.Revision, row.SnapshotId, snapshot);
    }
}
