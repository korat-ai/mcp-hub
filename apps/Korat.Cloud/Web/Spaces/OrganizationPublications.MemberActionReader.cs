using System.Text.Json;
using Korat.Cloud.Mcp.Space;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    internal Task<MemberActionCatalog> ListMemberActionsAsync(MemberActionAdmission admission, MemberActionLive live,
        CancellationToken ct) =>
        ListMemberActionsAsync(new(admission, live), ct);

    internal Task<MemberActionCatalog> ListMemberActionsAsync(MemberActionBindings bindings, CancellationToken ct) =>
        ReadMemberActionsAsync(bindings, (read, _, _) =>
        {
            if (read.Policy.Mode == MemberActionMode.ServiceWide) return MemberActionCatalog.UseServiceRoute;
            if (read.Observation?.Reading.Snapshot is not { } snapshot) return MemberActionCatalog.Unavailable;

            var permitted = new List<JsonElement>();
            foreach (var name in snapshot.Names)
            {
                ct.ThrowIfCancellationRequested();
                var decision = MemberActionPolicy.Evaluate(read.Scope, read.Policy, read.Observation, name);
                if (decision.Client == MemberActionClient.Selected && snapshot.DefinitionOf(name) is { } tool)
                    permitted.Add(tool);
            }
            return new(MemberActionClient.Selected, permitted.AsReadOnly());
        }, MemberActionCatalog.Unavailable, ct);

    internal Task<MemberActionCall> SelectMemberActionAsync(MemberActionAdmission admission, MemberActionLive live,
        string name, CancellationToken ct) =>
        SelectMemberActionAsync(new(admission, live), name, ct);

    internal Task<MemberActionCall> SelectMemberActionAsync(MemberActionBindings bindings,
        string name, CancellationToken ct) =>
        ReadMemberCallAsync(bindings, name, null, ct);

    internal Task<MemberActionCall> RecheckMemberActionAsync(MemberActionAdmission admission, MemberActionLive live,
        string name, MemberActionTicket? ticket, CancellationToken ct) =>
        RecheckMemberActionAsync(new(admission, live), name, ticket, ct);

    internal Task<MemberActionCall> RecheckMemberActionAsync(MemberActionBindings bindings, string name,
        MemberActionTicket? ticket, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ticket is null || ticket.Name != name ||
            ticket.Admission.Enrollment is not (MemberActionEnrollment.Compatible or MemberActionEnrollment.Restricted) ||
            ticket.Admission != bindings.For(ticket.Admission.Enrollment).Admission)
            return Task.FromResult(MemberActionCall.Unavailable);
        return ReadMemberCallAsync(bindings, name, ticket, ct);
    }

    private Task<MemberActionCall> ReadMemberCallAsync(MemberActionBindings bindings,
        string name, MemberActionTicket? pending, CancellationToken ct) =>
        ReadMemberActionsAsync(bindings, (read, admission, witness) =>
        {
            var decision = pending?.Selection is { } selection
                ? MemberActionPolicy.Recheck(selection, read.Scope, read.Policy, read.Observation, name)
                : MemberActionPolicy.Evaluate(read.Scope, read.Policy, read.Observation, name);
            if (decision.Client == MemberActionClient.Unavailable) return MemberActionCall.Unavailable;
            var ticket = new MemberActionTicket(admission, read.Scope, name, read.Row.Revision, decision.Selection,
                read.Candidate?.Key, witness);
            return pending is null || pending == ticket
                ? new(decision.Client, ticket) : MemberActionCall.Unavailable;
        }, MemberActionCall.Unavailable, ct);

    // Both projections remain private until the same admission and live state
    // have survived the waits. No owner login, audit write or call to this grain.
    private async Task<T> ReadMemberActionsAsync<T>(MemberActionBindings bindings,
        Func<ActionRead, MemberActionAdmission, MemberActionWitness?, T> project, T unavailable, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        T result;
        try
        {
            result = await ReadAsync();
        }
        catch (Exception)
        {
            // No storage or worker errors, names or private reasons on the employee path.
            result = unavailable;
        }
        // Cancellation also wins when a retiring local observer returns no witness.
        ct.ThrowIfCancellationRequested();
        return result;

        async Task<T> ReadAsync()
        {
            var initial = bindings.Admission;
            if (initial.Enrollment is not (MemberActionEnrollment.Compatible or MemberActionEnrollment.Restricted) ||
                initial.ReceiverId == Guid.Empty || !bindings.IsActive()) return unavailable;
            var first = await ReadActionSnapshotAsync(initial, null, ct);
            if (first is null) return unavailable;
            var (admission, live) = bindings.For(first.Enrollment);
            if (!live.IsActive(admission) || !first.Current(clock)) return unavailable;
            if (first.Policy.Mode == MemberActionMode.ServiceWide) return project(first, admission, null);

            if (first.Candidate is not { } candidate ||
                await CheckInstalledActionsAsync(admission, live, candidate, first.Digest!, ct) is not { } witness ||
                !first.Current(clock)) return unavailable;
            // Project before the last snapshot, including for large listings.
            var projection = project(first, admission, witness);
            var last = await ReadActionSnapshotAsync(admission, first, ct);
            if (last is null || live.ReadLocal(candidate.Key) != witness || !live.IsActive(admission) ||
                !first.Current(clock) || !last.Current(clock)) return unavailable;
            return projection;
        }
    }

    private static async Task<MemberActionWitness?> CheckInstalledActionsAsync(MemberActionAdmission admission,
        MemberActionLive live, EmployeeListCandidate candidate, string digest, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        var token = budget.Token;
        var key = candidate.Key;
        var witness = live.ReadLocal(key);
        if (witness is not { Stamp: { } expected } || witness.SnapshotDigest != digest ||
            expected.ExecutionId != candidate.Execution || expected.StreamId != key.StreamId ||
            expected.ActivationVersion != candidate.Version || expected.ChangeVersion == Guid.Empty) return null;

        token.ThrowIfCancellationRequested();
        if (await live.ReadWorker(token).WaitAsync(token) != expected ||
            !live.IsActive(admission) || live.ReadLocal(key) != witness) return null;
        token.ThrowIfCancellationRequested();
        if (await live.ReadWorker(token).WaitAsync(token) != expected || !live.IsActive(admission)) return null;
        token.ThrowIfCancellationRequested();
        return witness;
    }
}
