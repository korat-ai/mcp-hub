using System.Text.Json.Serialization;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

// The ordinary detail card contains no names. Only the separate actions
// read can request a display projection after this check succeeds.
internal sealed record EmployeeActionListDto(string Status, DateTimeOffset? LastCompletedAt)
{
    // Also bound the time-only card when no live comparison can be made.
    [JsonIgnore] internal DateTimeOffset? ReviewUntil { get; init; }
}

internal sealed partial class OrganizationPublications
{
    // Absolute dates keep the cursor stable between reads of the same eligible pair.
    // Omitting an expired predecessor must invalidate paging even if its ID is unchanged.
    private sealed record EmployeeReviewWindow(DateTimeOffset Current, DateTimeOffset? Previous)
    {
        internal DateTimeOffset Until => Previous is { } prior && prior < Current ? prior : Current;
    }

    private sealed record EmployeeListCandidate(MemberToolWitnessKey Key, Guid Version, Guid Execution,
        int ExecutionCount, DateTimeOffset LastCompletedAt, Guid? PreviousId,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EmployeeReviewWindow? Window)
    {
        public override string ToString() => nameof(EmployeeListCandidate);
    }

    private sealed record EmployeeListCheck(EmployeeListCandidate Candidate, DateTimeOffset StartedAt,
        DateTimeOffset RecheckAt, DateTimeOffset? VerifiedAt, Guid? ChangeVersion = null);

    // Called inside an authorized detail read, on each side of the remote wait.
    // No client-provided observer, attempt, execution, or snapshot selectors.
    private async Task<(EmployeeActionListDto Status, EmployeeListCandidate? Candidate)> ReadEmployeeListEvidenceAsync(
        KoratDbContext db, MemberServiceSnapshot service, DateTimeOffset issuedAt, DateTimeOffset now, CancellationToken ct,
        LockedActionReview? locked = null)
    {
        var binding = service.Binding;
        if (binding.Mode != "anonymousHttp" || binding.ExecutionBinding != binding.SourceRevision ||
            service.Target.Server.Transport != McpServerTransports.HttpCloud) return (new("unsupported", null), null);
        if (MemberServicePolicy.Pin(service) is not { } pin) return (new("unconfirmed", null), null);

        var consumer = binding.Approval.Client.Consumer;
        var organization = binding.Approval.Client.Session.Organization.Value;
        var row = await db.Set<MemberToolObservation>().AsNoTracking().Where(o =>
                o.ActivationId == pin.ActivationId && o.GrantId == pin.GrantId &&
                o.ActivationVersion == binding.ActivationVersion && o.Stamp == pin.Stamp &&
                o.OrganizationId == organization && o.ConsumerId == consumer.Value &&
                o.SpaceId == pin.SpaceId && o.ServerId == pin.ServerId &&
                o.SourceRevision == binding.SourceRevision && o.ExecutionBinding == binding.ExecutionBinding)
            .Select(o => new { o.Status, o.SessionId, o.ObserverId, o.StreamId, o.Revision, o.SnapshotId,
                o.PreviousId, o.LastCompletedAt, o.SnapshotCapturedAt, o.PreviousCapturedAt,
                Pending = db.Set<MemberToolReadHead>().Any(h => h.ActivationId == o.ActivationId) })
            .SingleOrDefaultAsync(ct);

        // A failed attempt can preserve the last complete observation. Neither
        // UpdatedAt nor the current card check supplies a missing completion time.
        var last = row?.LastCompletedAt;
        EmployeeReviewWindow? window = null;
        if (row?.SnapshotId is not null && ReviewLimit(organization) is { } limit)
        {
            var at = await ReviewNowAsync(db, ct);
            if (ReviewDeadline(row.SnapshotCapturedAt, limit, at) is not { } current)
                return (new("refreshRequired", null), null);
            window = new(current, row.PreviousId.HasValue ? ReviewDeadline(row.PreviousCapturedAt, limit, at) : null);
        }
        if (last < issuedAt || last > now) return (new("unconfirmed", null), null);
        var unavailable = new EmployeeActionListDto("unconfirmed", last) { ReviewUntil = window?.Until };
        if (row is not { Status: "current", Pending: false, SnapshotId: { } snapshot } ||
            snapshot == Guid.Empty || row.ObserverId == Guid.Empty || row.Revision == Guid.Empty)
            return (unavailable, null);

        var marker = row.StreamId ?? Guid.Empty;
        if (await db.Set<MemberToolStreamGap>().AnyAsync(g => g.SessionId == row.SessionId && g.StreamId == marker, ct))
            return (unavailable, null);
        var stream = await db.Set<MemberToolStream>().AsNoTracking()
            .SingleOrDefaultAsync(s => s.SessionId == row.SessionId, ct);
        if (row.StreamId is null && stream is null) return (unavailable with { Status = "observed" }, null);
        if (stream is not { Connected: true } || stream.StreamId != marker || marker == Guid.Empty || last is null)
            return (unavailable, null);

        var session = await MemberSessionReceipt.ReadActiveSessionAsync(db, row.SessionId, ct);
        if (session is null || session.ConsumerId != consumer || session.GrantId.Value != pin.GrantId ||
            session.PublisherNodeId.Value != "" ||
            await ResolveMemberSessionAsync(db, session, opening: false, TimeSpan.Zero, ct, locked) is not { } verified ||
            MemberServicePolicy.Pin(verified.Service) != pin) return (unavailable, null);

        // Dispatch accepts some older openings. For a live witness require
        // positively tracked, still-running receiver and execution records.
        var connection = session.AgentConnectionId.Value;
        var receiver = await (
            from b in db.Set<MemberBackendIntent>()
            join i in db.Set<MemberConsumerRegistration>() on b.Handle equals i.Handle
            join r in db.Set<MemberReceiverStop>() on b.Handle equals r.Handle
            join receipt in db.Set<MemberSessionReceipt>() on b.SessionId equals receipt.SessionId
            where b.SessionId == row.SessionId && !i.Closed && i.ConsumerId == consumer.Value &&
                i.ReceiverId == r.ReceiverId && r.StartedAt != null && r.StartedAt <= now &&
                r.BlockedAt == null && r.DrainedAt == null && !receipt.Sealed && receipt.HttpExecutionCount > 0
            select new { b.Handle, r.ReceiverId, b.DefinitionDigest, b.Transport, receipt.HttpExecutionCount })
            .SingleOrDefaultAsync(ct);
        if (receiver?.HttpExecutionCount is not { } count || receiver.ReceiverId == Guid.Empty)
            return (unavailable, null);

        var history = db.Set<MemberHttpExecution>().Where(e => e.SessionId == row.SessionId);
        var executions = await history.Where(e => e.ConfirmedAt == null)
            .Select(e => new { e.ExecutionId, e.Handle, e.ConnectionId, e.OrganizationId, e.AccountId, e.ConsumerId,
                e.ActivationId, e.ActivationVersion, e.GrantId, e.SpaceId, e.ServerId, e.ExecutionBinding,
                e.DefinitionDigest, e.Transport }).Take(2).ToListAsync(ct);
        if (executions.Count != 1 || await history.LongCountAsync(ct) != count) return (unavailable, null);
        var running = executions[0];
        if (running.ExecutionId == Guid.Empty || running.Handle != receiver.Handle || running.ConnectionId != connection ||
            running.OrganizationId != organization || running.AccountId != pin.AccountId || running.ConsumerId != consumer.Value ||
            running.ActivationId != pin.ActivationId || running.ActivationVersion != binding.ActivationVersion ||
            running.GrantId != pin.GrantId || running.SpaceId != pin.SpaceId || running.ServerId != pin.ServerId ||
            running.ExecutionBinding != binding.ExecutionBinding || running.DefinitionDigest != receiver.DefinitionDigest ||
            running.Transport != receiver.Transport || !verified.Within()) return (unavailable, null);

        var key = new MemberToolWitnessKey(pin, consumer.Value, receiver.Handle, receiver.ReceiverId,
            row.SessionId, connection, row.ObserverId, row.Revision, snapshot, marker);
        return (unavailable, new(key, binding.ActivationVersion, running.ExecutionId, count, last.Value, row.PreviousId, window));
    }

    private async Task<EmployeeListCheck> CheckEmployeeListAsync(IClusterClient cluster, EmployeeListCandidate candidate,
        EmployeeGrantPage page, CancellationToken ct)
    {
        var unknown = new EmployeeListCheck(candidate, page.CheckedAt, page.RecheckAt, null);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        var token = limit.Token;
        var key = candidate.Key;
        try
        {
            var observer = cluster.GetGrain<ISpaceMcpAggregatorGrain>(key.Handle);
            var worker = cluster.GetGrain<IHttpMcpProxyGrain>(key.Pin.ServerId);
            Task<MemberToolWorkerStamp?> Observe()
            {
                token.ThrowIfCancellationRequested();
                return observer.ReadMemberToolWitnessAsync(key, token).WaitAsync(token);
            }
            Task<MemberToolWorkerStamp?> Inspect()
            {
                token.ThrowIfCancellationRequested();
                return worker.ReadMemberToolStampAsync(key.SessionId, key.ConnectionId, key.Pin.ActivationId,
                    key.Pin.GrantId, token).WaitAsync(token);
            }

            var expected = await Observe();
            if (expected is null || expected.ExecutionId != candidate.Execution ||
                expected.StreamId != key.StreamId || expected.ActivationVersion != candidate.Version ||
                expected.ChangeVersion == Guid.Empty || await Inspect() != expected) return unknown;
            // At this instant the two intervals overlap if both second reads
            // still agree. A fresh database snapshot must agree as well.
            var at = clock.GetUtcNow();
            if (at < page.CheckedAt || at >= page.RecheckAt || await Observe() != expected ||
                await Inspect() != expected || token.IsCancellationRequested) return unknown;
            return unknown with { VerifiedAt = at, ChangeVersion = expected.ChangeVersion };
        }
        catch (Exception)
        {
            ct.ThrowIfCancellationRequested();
            return unknown;
        }
    }
}
