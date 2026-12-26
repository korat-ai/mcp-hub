using System.Text.Json;
using Korat.Cloud.Mcp.Space;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    internal Task<MemberActionCatalog> ListMemberActionsAsync(MemberActionAdmission admission, MemberActionLive live,
        CancellationToken ct) =>
        ReadMemberActionsAsync(admission, live, (read, _) =>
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
        ReadMemberCallAsync(admission, live, name, null, ct);

    internal Task<MemberActionCall> RecheckMemberActionAsync(MemberActionAdmission admission, MemberActionLive live,
        string name, MemberActionTicket? ticket, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ticket is null || ticket.Admission != admission || ticket.Name != name)
            return Task.FromResult(MemberActionCall.Unavailable);
        return ReadMemberCallAsync(admission, live, name, ticket, ct);
    }

    private Task<MemberActionCall> ReadMemberCallAsync(MemberActionAdmission admission, MemberActionLive live,
        string name, MemberActionTicket? pending, CancellationToken ct) =>
        ReadMemberActionsAsync(admission, live, (read, witness) =>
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
    private async Task<T> ReadMemberActionsAsync<T>(MemberActionAdmission admission, MemberActionLive live,
        Func<ActionRead, MemberActionWitness?, T> project, T unavailable, CancellationToken ct)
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
            if (admission.Enrollment is not (MemberActionEnrollment.Compatible or MemberActionEnrollment.Restricted) ||
                admission.ReceiverId == Guid.Empty || !live.IsActive(admission)) return unavailable;
            var first = await ReadActionSnapshotAsync(admission, null, ct);
            if (first is null || !live.IsActive(admission) || !first.Current(clock)) return unavailable;
            if (first.Policy.Mode == MemberActionMode.ServiceWide) return project(first, null);

            if (first.Candidate is not { } candidate ||
                await CheckInstalledActionsAsync(admission, live, candidate, first.Digest!, ct) is not { } witness ||
                !first.Current(clock)) return unavailable;
            // Project before the last snapshot, including for large listings.
            var projection = project(first, witness);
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
