using System.Data;
using System.Security.Cryptography;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal sealed record MemberStartPermit(MemberActionDispatch Dispatch, Guid ReservationId,
    MemberActionTicket Ticket, Func<bool> Current)
{
    public override string ToString() => nameof(MemberStartPermit);
}

internal sealed partial class OrganizationPublications
{
    // Follow the owner edit lock order under employee authority. Commit the
    // start record before returning to the worker. A connection loss must
    // never release a permission writer while a paused sender can still run.
    internal async Task<MemberStartPermit?> ReserveActionStartAsync(MemberActionDispatch dispatch,
        Guid reservationId, CancellationToken ct)
    {
        var evidence = dispatch.Evidence;
        var worker = evidence.Worker;
        if (reservationId == Guid.Empty || DateTimeOffset.UtcNow >= dispatch.ExpiresAt) return null;
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct);

        var pinned = await PinActionDecisionAsync(db, dispatch, ct);
        if (pinned is null ||
            await db.Set<MemberActionStart>().AnyAsync(s => s.AttemptId == dispatch.AttemptId ||
                s.SessionId == evidence.SessionId && s.RequestId == dispatch.RequestId, ct)) return null;
        var ticket = pinned.Ticket;
        db.Add(new MemberActionStart
        {
            AttemptId = dispatch.AttemptId, ReservationId = reservationId,
            ActivationId = evidence.ActivationId, ActivationVersion = worker.ActivationVersion,
            GrantId = evidence.GrantId, OrganizationId = ticket.Scope.Organization.Value, PolicyRevision = dispatch.PolicyRevision,
            SessionId = evidence.SessionId, ExecutionId = worker.ExecutionId, RequestId = dispatch.RequestId,
            ReservedAt = pinned.CheckedAt
        });
        await db.SaveChangesAsync(ct);
        if (!pinned.Current()) return null;
        await tx.CommitAsync(ct);
        return new(dispatch, reservationId, ticket, pinned.Current);
    }

    private sealed record PinnedActionDecision(MemberActionTicket Ticket, DateTimeOffset CheckedAt, Func<bool> Current);

    // A response is a new decision. Both releases take the same locks, in
    // the same order, and reconstruct the complete original selection.
    private async Task<PinnedActionDecision?> PinActionDecisionAsync(KoratDbContext db,
        MemberActionDispatch dispatch, CancellationToken ct, ResponseRequest? response = null)
    {
        var evidence = dispatch.Evidence;
        var worker = evidence.Worker;
        var input = await (
            from a in db.Set<MemberActivation>()
            join r in db.Set<MemberServiceRequest>() on a.RequestId equals r.Id
            where a.Id == evidence.ActivationId && a.GrantId == evidence.GrantId && a.RevokedAt == null &&
                a.Version == worker.ActivationVersion && r.ServerId == evidence.ServerId
            select new { a.AuthorizationId, a.AccountId, a.IssuedAt, r.ApplicationId, r.ClientId, r.SpaceId, r.ServerId })
            .SingleOrDefaultAsync(ct);
        if (input is null) return null;
        var binding = new MemberBindingKey(evidence.ActivationId, input.AuthorizationId, input.AccountId,
            input.ApplicationId, input.ClientId, input.SpaceId, input.ServerId);
        if (await PinVerifiedMemberAsync(db, binding, clock.GetUtcNow(), ct, editingActions: true) is not { } member)
            return null;
        var service = member.Service;
        // Pin the token after the authorization and before receiver/session
        // locks. Never upgrade a shared activation lock on the HTTP leg.
        if (response is not null && !await PinResponseIdentityAsync(db, service, response,
            service.CheckedAt, ct, dispatch.ReceiverId)) return null;
        var scope = ActionScope(service);
        var pin = scope.Pin;
        if (!scope.IsWellFormed() || pin.GrantId != evidence.GrantId || scope.Consumer.Value != evidence.ConsumerId ||
            scope.ActivationVersion != worker.ActivationVersion) return null;
        var handle = await db.Set<MemberBackendIntent>().Where(b => b.SessionId == evidence.SessionId)
            .Select(b => b.Handle).SingleOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(handle) || response is not null && response.Handle != handle ||
            SpaceMcpConsumerIdentity.SyntheticConnectionId(handle).Value != evidence.ConnectionId) return null;
        var key = new MemberToolWitnessKey(pin, evidence.ConsumerId, handle, dispatch.ReceiverId, evidence.SessionId,
            evidence.ConnectionId, dispatch.ObserverId, dispatch.ObservationRevision, dispatch.SnapshotId, worker.StreamId);
        await PinActionEvidenceAsync(db, key, ct);
        var locked = new LockedActionReview(db, key.SessionId, service);
        var (_, candidate) = await ReadEmployeeListEvidenceAsync(db, service, input.IssuedAt, clock.GetUtcNow(), ct, locked);
        if (candidate?.Window is not { } window || candidate.Key != key ||
            candidate.Execution != worker.ExecutionId || candidate.Version != worker.ActivationVersion) return null;

        await db.Database.ExecuteSqlAsync($"""
            SELECT "ActivationId" FROM "MemberActionPolicies"
            WHERE "ActivationId" = {pin.ActivationId} AND "GrantId" = {pin.GrantId} FOR UPDATE
            """, ct);
        if (await ReadActionApprovalAsync(db, scope, ct) is not { } approval ||
            approval.Row.Mode != "restricted" || approval.Row.Revision != dispatch.PolicyRevision ||
            await MemberActionStart.HasPendingAsync(db, pin.ActivationId, pin.GrantId, ct)) return null;
        var admission = new MemberActionAdmission(pin, scope.Consumer, handle, dispatch.ReceiverId,
            evidence.SessionId, evidence.ConnectionId, approval.Enrollment);
        if (MemberActionOffer.AdmissionDigest(admission, scope) != dispatch.AdmissionDigest) return null;
        var bytes = await db.Set<MemberToolObservation>().AsNoTracking()
            .Where(o => o.ActivationId == pin.ActivationId && o.GrantId == pin.GrantId &&
                o.Revision == key.Revision && o.SnapshotId == key.SnapshotId && o.Status == "current")
            .Select(o => o.Snapshot).SingleOrDefaultAsync(ct);
        if (bytes is null || Convert.ToHexString(SHA256.HashData(bytes)) != dispatch.SnapshotDigest) return null;
        var observation = new MemberActionObservation(scope, new(MemberToolStatus.Current, key.Revision,
            key.SnapshotId, MemberToolSnapshot.Decode(bytes)));
        var decision = MemberActionPolicy.Evaluate(scope, CompileStoredChoices(scope, approval.Row), observation,
            evidence.ToolName);
        if (decision.Client != MemberActionClient.Selected || decision.Selection is not { } selection ||
            selection.Generation != dispatch.Generation || selection.PolicyRevision != dispatch.PolicyRevision) return null;

        var ticket = new MemberActionTicket(admission, scope, evidence.ToolName, dispatch.PolicyRevision, selection,
            key, new(worker, dispatch.SnapshotDigest));
        var time = clock;
        var until = new[] { service.DirectoryUntil, service.Binding.Path.ExpiresAt,
            service.Binding.ExpiresAt, window.Current, dispatch.ExpiresAt }.Min();
        var within = SessionDeadline(time, service.CheckedAt, until, TimeSpan.Zero);
        var tick = time.GetTimestamp();
        var checkedAt = await ReviewNowAsync(db, ct);
        bool Current() => within() && time.GetElapsedTime(tick) < until - checkedAt &&
            DateTimeOffset.UtcNow < dispatch.ExpiresAt;
        return Current() ? new(ticket, checkedAt, Current) : null;
    }

    internal async Task<bool> ActionStartCurrentAsync(MemberStartPermit permit, bool started, CancellationToken ct)
    {
        var ticket = permit.Ticket;
        var dispatch = permit.Dispatch;
        if (!permit.Current() || ticket.Selection is not { } selection) return false;
        await using (var db = await factory.CreateDbContextAsync(ct))
        {
            if (!await OwnStart(db, dispatch, permit.ReservationId, started ? "started" : "pending")
                .AnyAsync(ct)) return false;
        }
        var read = await ReadActionSnapshotAsync(ticket.Admission, null, ct);
        return read is { Candidate: { } candidate } && read.Scope == ticket.Scope &&
            read.Enrollment == ticket.Admission.Enrollment && read.Row.Revision == ticket.Revision &&
            read.Digest == dispatch.SnapshotDigest && candidate.Key == ticket.Key &&
            candidate.Execution == dispatch.Evidence.Worker.ExecutionId &&
            candidate.Version == dispatch.Evidence.Worker.ActivationVersion &&
            MemberActionPolicy.Recheck(selection, read.Scope, read.Policy, read.Observation, ticket.Name)
                .Client == MemberActionClient.Selected && read.Current(clock) && permit.Current();
    }

    private static IQueryable<MemberActionStart> OwnStart(KoratDbContext db, MemberActionDispatch dispatch,
        Guid reservationId, string state)
    {
        var evidence = dispatch.Evidence;
        return db.Set<MemberActionStart>().Where(s => s.AttemptId == dispatch.AttemptId &&
            s.ReservationId == reservationId && s.State == state && s.ActivationId == evidence.ActivationId &&
            s.GrantId == evidence.GrantId && s.ActivationVersion == evidence.Worker.ActivationVersion &&
            s.PolicyRevision == dispatch.PolicyRevision && s.SessionId == evidence.SessionId &&
            s.ExecutionId == evidence.Worker.ExecutionId && s.RequestId == dispatch.RequestId);
    }

    internal async Task<bool> FinishActionStartAsync(MemberActionDispatch dispatch, Guid reservationId,
        string outcome, CancellationToken ct)
    {
        if (outcome is not ("started" or "skipped" or "uncertain")) return false;
        await using var db = await factory.CreateDbContextAsync(ct);
        var evidence = dispatch.Evidence;
        var changed = await db.Database.ExecuteSqlAsync($"""
            UPDATE "MemberActionStarts" SET "State" = {outcome}, "FinishedAt" = GREATEST(clock_timestamp(), "ReservedAt")
            WHERE "AttemptId" = {dispatch.AttemptId} AND "ReservationId" = {reservationId}
                AND "ActivationId" = {evidence.ActivationId} AND "GrantId" = {evidence.GrantId}
                AND "ActivationVersion" = {evidence.Worker.ActivationVersion} AND "PolicyRevision" = {dispatch.PolicyRevision}
                AND "SessionId" = {evidence.SessionId} AND "ExecutionId" = {evidence.Worker.ExecutionId}
                AND "RequestId" = {dispatch.RequestId} AND "State" = 'pending' AND "FinishedAt" IS NULL
            """, ct);
        // An acknowledgement can vanish after the terminal write committed.
        return changed == 1 || await OwnStart(db, dispatch, reservationId, outcome).AnyAsync(ct);
    }
}
