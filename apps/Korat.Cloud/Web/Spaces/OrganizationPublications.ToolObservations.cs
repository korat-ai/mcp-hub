using System.Data;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    // One row per exact employee grant. A GUID on a pending row selects one
    // read attempt, including across processes. No transaction spans a page fetch.
    internal async Task<MemberToolReading> ObserveMemberToolsAsync(MemberToolScope scope,
        MemberToolOperation operation, Guid revision, MemberToolDefinitions? definitions, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (!db.Database.IsNpgsql()) return MemberToolReading.Unsupported;
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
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

        var result = ApplyObservation(row, scope, operation, revision, definitions, connected);
        if (!verified.Within()) return MemberToolReading.Unavailable;
        if (db.ChangeTracker.HasChanges())
        {
            row.UpdatedAt = clock.GetUtcNow();
            await db.SaveChangesAsync(ct);
        }
        if (!verified.Within()) return MemberToolReading.Unavailable;
        await tx.CommitAsync(ct);
        return verified.Within() ? result : MemberToolReading.Unavailable;
    }

    private static MemberToolReading ApplyObservation(MemberToolObservation row, MemberToolScope scope,
        MemberToolOperation operation, Guid revision, MemberToolDefinitions? definitions, Guid? connected)
    {
        var sameStream = row.ObserverId == scope.ObserverId && row.SessionId == scope.SessionId;
        if (operation is MemberToolOperation.Begin or MemberToolOperation.Restart)
        {
            // A second start can always replace a crashed or abandoned read.
            // Overlap, failure and connection changes break continuity.
            row.CanCompare = sameStream && connected.HasValue && row.StreamId == connected &&
                operation != MemberToolOperation.Restart && (row.Status == "current" ||
                row.Status == "unavailable" && revision != Guid.Empty && revision == row.Revision &&
                row.Snapshot is not null);
            row.Revision = Guid.NewGuid();
            row.Status = "pending";
            row.ObserverId = scope.ObserverId;
            row.SessionId = scope.SessionId;
            row.StreamId = connected;
            return new(MemberToolStatus.Pending, row.Revision);
        }
        if (!sameStream || row.StreamId != connected)
            return MemberToolReading.Unavailable;
        if (operation == MemberToolOperation.Read)
            return row.Status == "current" && row.Snapshot is { } bytes
                ? new(MemberToolStatus.Current, row.Revision, row.SnapshotId, MemberToolSnapshot.Decode(bytes))
                : MemberToolReading.Unavailable;

        // Completion, failure and invalidation only affect the attempt that
        // originated them. A late callback cannot invalidate a replacement.
        if (row.Revision != revision ||
            row.Status != "pending" && !(operation == MemberToolOperation.Invalidate && row.Status == "current"))
            return MemberToolReading.Unavailable;
        var compare = row.CanCompare;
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
