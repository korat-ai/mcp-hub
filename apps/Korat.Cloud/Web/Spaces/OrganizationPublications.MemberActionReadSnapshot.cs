using System.Data;
using System.Security.Cryptography;
using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    private sealed record ActionRead(MemberActionScope Scope, MemberActionEnrollment Enrollment,
        MemberActionPolicyRecord Row, MemberActionPolicy Policy,
        EmployeeListCandidate? Candidate, MemberActionObservation? Observation, string? Digest,
        Func<bool> Within, DateTimeOffset Until, long Tick, TimeSpan Remaining)
    {
        internal bool Current(TimeProvider clock) =>
            Within() && clock.GetUtcNow() < Until && clock.GetElapsedTime(Tick) < Remaining;

        public override string ToString() => nameof(ActionRead);
    }

    // Each pass owns its repeatable-read context. Session resolution also
    // rebuilds the current service authority and pins the consumer index.
    private async Task<ActionRead?> ReadActionSnapshotAsync(MemberActionAdmission admission, ActionRead? first,
        CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct);
        var pin = admission.Pin;
        var session = await MemberSessionReceipt.ReadActiveSessionAsync(db, admission.SessionId, ct);
        if (session is null || session.ConsumerId != admission.Consumer || session.GrantId.Value != pin.GrantId ||
            session.AgentConnectionId.Value != admission.ConnectionId ||
            await ResolveMemberSessionAsync(db, session, opening: false, TimeSpan.Zero, ct) is not { } verified)
            return null;
        var service = verified.Service;
        var scope = ActionScope(service);
        if (scope.Pin != pin || scope.Consumer != admission.Consumer || first is not null && first.Scope != scope)
            return null;

        if (await ReadActionApprovalAsync(db, scope, ct) is not { } approval) return null;
        var (enrollment, row) = approval;
        if (first is not null && first.Enrollment != enrollment) return null;
        MemberActionPolicy policy;
        if (first is null) policy = CompileStoredChoices(scope, row);
        else
        {
            // Reuse the validated index only for the exact same stored bytes.
            ValidateStoredScope(scope, row);
            if (row.Revision != first.Row.Revision || row.Mode != first.Row.Mode || row.Stamp != first.Row.Stamp ||
                row.Rules is null || !row.Rules.AsSpan().SequenceEqual(first.Row.Rules)) return null;
            policy = first.Policy;
        }

        var now = clock.GetUtcNow();
        var binding = service.Binding;
        var until = new[] { service.DirectoryUntil, binding.Path.ExpiresAt, binding.ExpiresAt }.Min();
        EmployeeListCandidate? candidate = null;
        MemberActionObservation? observation = null;
        string? digest = null;
        if (policy.Mode == MemberActionMode.Restricted)
        {
            var issuedAt = await db.Set<MemberActivation>()
                .Where(a => a.Id == pin.ActivationId && a.GrantId == pin.GrantId).Select(a => a.IssuedAt).SingleAsync(ct);
            var evidence = await ReadEmployeeListEvidenceAsync(db, service, issuedAt, now, ct);
            candidate = evidence.Candidate;
            if (candidate?.Window is not { } window || !admission.Matches(candidate.Key) ||
                first is not null && candidate != first.Candidate) return null;
            if (window.Current < until) until = window.Current;
            var key = candidate.Key;
            var bytes = await db.Set<MemberToolObservation>().AsNoTracking()
                .Where(o => o.ActivationId == pin.ActivationId && o.GrantId == pin.GrantId &&
                    o.Revision == key.Revision && o.SnapshotId == key.SnapshotId && o.Status == "current")
                .Select(o => o.Snapshot).SingleOrDefaultAsync(ct);
            if (bytes is null) return null;
            digest = Convert.ToHexString(SHA256.HashData(bytes));
            if (first is not null && first.Digest != digest) return null;
            observation = first?.Observation ?? new(scope, new(MemberToolStatus.Current, key.Revision,
                key.SnapshotId, MemberToolSnapshot.Decode(bytes)));
        }
        else if (policy.Mode != MemberActionMode.ServiceWide || enrollment != MemberActionEnrollment.Compatible ||
                 admission.Enrollment != MemberActionEnrollment.Compatible ||
                 !await HasAdmittedReceiverAsync(db, admission, now, ct)) return null;

        // Include elapsed time during commit even if the application clock
        // trails PostgreSQL. A new snapshot cannot renew the original window.
        var tick = clock.GetTimestamp();
        var checkedAt = await ReviewNowAsync(db, ct);
        if (checkedAt >= until || !verified.Within()) return null;
        await tx.CommitAsync(ct);
        ct.ThrowIfCancellationRequested();
        return new(scope, enrollment, row, policy, candidate, observation, digest, verified.Within, until, tick, until - checkedAt);
    }

    // Both live and idle reads use the issuance and the stored policy from
    // the same snapshot that verified the service. No compatibility default.
    private static async Task<(MemberActionEnrollment Enrollment, MemberActionPolicyRecord Row)?>
        ReadActionApprovalAsync(KoratDbContext db, MemberActionScope scope, CancellationToken ct)
    {
        var pin = scope.Pin;
        var row = await db.Set<MemberActionPolicyRecord>().AsNoTracking()
            .SingleOrDefaultAsync(p => p.ActivationId == pin.ActivationId && p.GrantId == pin.GrantId, ct);
        if (row is null) return null;
        var enrollment = await ReadActionEnrollmentAsync(db, pin.ActivationId, pin.GrantId, scope.ActivationVersion, ct);
        RequireEnrolledMode(enrollment, row);
        return (enrollment, row);
    }

    // Ordinary grants have no tool observation to establish this association.
    private static Task<bool> HasAdmittedReceiverAsync(KoratDbContext db, MemberActionAdmission admission,
        DateTimeOffset now, CancellationToken ct) =>
        (from backend in db.Set<MemberBackendIntent>()
         join registration in db.Set<MemberConsumerRegistration>() on backend.Handle equals registration.Handle
         join receiver in db.Set<MemberReceiverStop>() on backend.Handle equals receiver.Handle
         where backend.SessionId == admission.SessionId && backend.Handle == admission.Handle &&
             !registration.Closed && registration.ConsumerId == admission.Consumer.Value &&
             registration.ReceiverId == admission.ReceiverId && receiver.ReceiverId == admission.ReceiverId &&
             receiver.StartedAt != null && receiver.StartedAt <= now &&
             receiver.BlockedAt == null && receiver.DrainedAt == null
         select backend.Handle).AnyAsync(ct);
}
