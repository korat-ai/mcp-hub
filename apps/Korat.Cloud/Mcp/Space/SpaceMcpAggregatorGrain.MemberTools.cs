using Korat.Domain;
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
    private bool _memberToolsDirty;

    private void ClearMemberTools()
    {
        _memberToolRead = null;
        _memberToolScope = null;
        _memberTools = null;
        _memberToolsDirty = false;
    }

    // Reference identity distinguishes different attempts, even with the same verified pin.
    private MemberToolRead? BeginMemberToolRead()
    {
        if (Member is not { } pin) return null;
        return _memberToolRead = new(pin, _consumerIdentity);
    }

    private void MarkMemberToolsDirty()
    {
        // The read now in progress can no longer publish, even after its last page arrives.
        _memberToolRead = null;
        // A second notification before a complete read leaves a gap in the history.
        if (_memberToolsDirty) _memberTools = null;
        _memberToolsDirty = true;
    }

    // Called after rechecking the backend and the grant. No await between the two publications.
    // Reopening an idle source may preserve unchanged operations for requests waiting on it.
    private bool PublishTools(MemberToolRead? read, SpaceBackendSession backend, string displayName,
        (IReadOnlyList<ToolInfo> Tools, MemberToolDefinitions? Definitions) listing)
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
        return true;
    }

    // Pending calls carry only an opaque version, never a copy of the catalog.
    private object? MemberToolVersion(ToolRoute? route) =>
        !_memberToolsDirty && !_tornDown && !_memberInvalidated
        && _memberToolScope is { } read && Member == read.Pin && _consumerIdentity == read.Consumer
        && route is { Kind: RouteKind.Tool, OriginalName: { } original } && route.ServerId == read.Pin.ServerId
            ? _memberTools?.VersionOf(original)
            : null;
}
