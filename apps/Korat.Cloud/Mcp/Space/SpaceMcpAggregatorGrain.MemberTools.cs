using Korat.Domain;
using Korat.GrainInterfaces;
using Korat.Mcp;

namespace Korat.Cloud.Mcp.Space;

public sealed partial class SpaceMcpAggregatorGrain
{
    // One activation serves one member, consumer and service. Keep definitions local to that
    // activation. The existing member policy remains the authority on every read and send.
    private sealed record MemberToolRead(MemberServicePin Pin, ConsumerId Consumer);
    private MemberToolRead? _memberToolRead;
    private MemberToolRead? _memberToolScope;
    private MemberToolDefinitions? _memberTools;
    private MemberToolWitness? _memberToolWitness;
    private bool _memberToolsDirty;

    private void ClearMemberTools()
    {
        _memberToolRead = null;
        _memberToolScope = null;
        _memberTools = null;
        _memberToolWitness = null;
        _memberToolsDirty = false;
    }

    // Reference identity distinguishes different attempts, even with the same verified pin.
    private MemberToolRead? BeginMemberToolRead()
    {
        if (Member is not { } pin) return null;
        _memberToolWitness = null;
        return _memberToolRead = new(pin, _consumerIdentity);
    }

    private void MarkMemberToolsDirty()
    {
        // The read now in progress can no longer publish, even after its last page arrives.
        _memberToolRead = null;
        _memberToolWitness = null;
        // A second notification before a complete read leaves a gap in the history.
        if (_memberToolsDirty) _memberTools = null;
        _memberToolsDirty = true;
    }

    // Called after rechecking the backend and the grant. No await between the two publications.
    // Reopening an idle source may preserve unchanged operations for requests waiting on it.
    private bool PublishTools(MemberToolRead? read, SpaceBackendSession backend, string displayName,
        MemberToolListing listing)
    {
        if (read is null)
        {
            if (Member is not null || backend.Approval is null) return false;
            _catalog.SetGranted(backend.ServerId, backend.Slug, displayName, listing.Tools, backend.Approval);
            return true;
        }
        if (!ReferenceEquals(_memberToolRead, read) || _memberInvalidated || _tornDown
            || Member != read.Pin || _consumerIdentity != read.Consumer || read.Pin.ServerId != backend.ServerId
            || listing.Definitions is null) return false;

        var next = listing.Definitions.Reconcile(read == _memberToolScope ? _memberTools : null);
        _catalog.SetGranted(backend.ServerId, backend.Slug, displayName, listing.Tools);
        _memberToolScope = read;
        _memberToolRead = null;
        _memberTools = next;
        _memberToolsDirty = false;
        _memberToolWitness = listing.Witness is { } witness
            ? witness with { ConnectionId = _syntheticConn.Value, Receiver = _memberRegistration?.TransferTarget }
            : null;
        return true;
    }

    // Owner reads only inspect the exact published catalog and observer. Never
    // resolve a target, open a backend, wait on a pending read or fetch pages here.
    public Task<MemberToolWorkerStamp?> ReadMemberToolWitnessAsync(MemberToolWitnessKey key,
        CancellationToken cancellationToken) =>
        Task.FromResult(cancellationToken.IsCancellationRequested ? null : CurrentMemberToolWitness(key));

    private MemberToolWorkerStamp? CurrentMemberToolWitness(MemberToolWitnessKey key)
    {
        if (key is null || !_initialized || _tornDown || _memberInvalidated ||
            _memberToolsDirty || _memberToolRead is not null || _memberToolScope is not { } published ||
            _memberToolWitness is not { } witness || Member != key.Pin || published.Pin != key.Pin ||
            _consumerIdentity.Value != key.ConsumerId || published.Consumer.Value != key.ConsumerId ||
            _syntheticConn.Value != key.ConnectionId || _delivery is not { IsActive: true } ||
            _memberRegistration?.TransferTarget is not { } receiver || receiver.Handle != key.Handle ||
            receiver.ReceiverId != key.ReceiverId || key.ReceiverId == Guid.Empty ||
            string.IsNullOrWhiteSpace(key.SessionId) ||
            !_backendsBySessionId.TryGetValue(key.SessionId, out var backend) || !backend.IsAlive ||
            backend.ServerId != key.Pin.ServerId || !ReferenceEquals(FindLiveBackend(key.Pin.ServerId), backend) ||
            _dirtyCatalogs.Contains(key.SessionId) || !_catalog.HasGrantedServer(backend.ServerId))
            return null;

        return backend.ToolWatch?.ReadWitness(witness, key);
    }

    private sealed record WitnessedTool(MemberToolWitnessKey Key, MemberToolDispatchStamp Dispatch);
    private sealed record MemberToolSelection(object Version, WitnessedTool? Evidence);

    // Capture before the first await. A selection with a witness can never fall
    // back to an unobserved call, even if the same definition survives a refresh.
    private MemberToolSelection? SelectMemberTool(ToolRoute? route)
    {
        if (route?.OriginalName is not { } originalName || MemberToolVersion(route) is not { } version) return null;
        if (_memberToolWitness is not { } witness) return new(version, null);
        if (witness.Receiver is not { } receiver || string.IsNullOrWhiteSpace(witness.ConnectionId)) return null;

        var scope = witness.Scope;
        var key = new MemberToolWitnessKey(scope.Pin, scope.Consumer.Value, receiver.Handle, receiver.ReceiverId,
            scope.SessionId, witness.ConnectionId, scope.ObserverId, witness.Revision, witness.SnapshotId, witness.Stamp.StreamId);
        if (CurrentMemberToolWitness(key) != witness.Stamp) return null;
        var stamp = new MemberToolDispatchStamp(scope.Pin.ServerId, key.SessionId, key.ConnectionId, key.ConsumerId,
            scope.Pin.ActivationId, scope.Pin.GrantId, originalName, witness.Stamp);
        return new(version, new(key, stamp));
    }

    private bool MemberToolIsCurrent(ToolRoute route, MemberToolSelection selection) =>
        selection.Version == MemberToolVersion(route) && (selection.Evidence is not { } evidence ||
            route.OriginalName == evidence.Dispatch.ToolName && CurrentMemberToolWitness(evidence.Key) == evidence.Dispatch.Worker);

    // Pending calls keep the identity of the definition, never a copy of the catalog.
    private object? MemberToolVersion(ToolRoute? route) =>
        !_memberToolsDirty && !_tornDown && !_memberInvalidated
        && _memberToolScope is { } read && Member == read.Pin && _consumerIdentity == read.Consumer
        && route is { Kind: RouteKind.Tool, OriginalName: { } original } && route.ServerId == read.Pin.ServerId
            ? _memberTools?.VersionOf(original)
            : null;
}
