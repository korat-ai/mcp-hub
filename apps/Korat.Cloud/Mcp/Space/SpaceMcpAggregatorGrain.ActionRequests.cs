using Korat.Cloud.Web.Spaces;
using Korat.Mcp;

namespace Korat.Cloud.Mcp.Space;

public sealed partial class SpaceMcpAggregatorGrain
{
    // One request can span many turns. Neither a matching route name nor a
    // new session at the same address may replace a captured registration.
    private sealed record ActionRequest(IMemberActionAccess Access, MemberActionContext Context,
        SpaceBackendSession? Backend, Func<bool> SameRegistration, Func<bool> SameBackend,
        Func<bool> SamePublication)
    {
        public override string ToString() => nameof(ActionRequest);
    }

    private ActionRequest? CaptureActionRequest()
    {
        if (Member is not { } pin || memberPolicy is not IMemberActionAccess access) return null;
        var binding = _binding;
        var consumer = _consumerIdentity;
        var connection = _syntheticConn;
        var registration = _memberRegistration;
        var delivery = _delivery;
        var backend = FindLiveBackend(pin.ServerId);
        var publication = _memberToolScope;
        var witness = _memberToolWitness;

        bool SameRegistration() => _initialized && !_tornDown && !_memberInvalidated &&
            ReferenceEquals(_binding, binding) && Member == pin && consumer == _consumerIdentity &&
            pin.OwnerId == _owner.Value && pin.SpaceId == _spaceId.Value && connection == _syntheticConn &&
            ReferenceEquals(registration, _memberRegistration) && ReferenceEquals(delivery, _delivery) &&
            delivery is not { IsActive: false };
        bool SameBackend() => SameRegistration() && ReferenceEquals(backend, FindLiveBackend(pin.ServerId)) &&
            (backend is null || IsCurrentBackend(backend));
        bool SamePublication() => SameBackend() && ReferenceEquals(publication, _memberToolScope) &&
            ReferenceEquals(witness, _memberToolWitness) && !_memberToolsDirty;
        MemberActionLive Bind(MemberActionAdmission admission)
        {
            if (!SameBackend()) return MemberActionLive.Unavailable;
            var live = BindMemberActionLive(admission);
            // An ordinary selection can survive a change to a sibling tool.
            // A restricted one must use the publication captured on entry.
            return live with { ReadLocal = key => SamePublication() ? live.ReadLocal(key) : null };
        }

        var context = new MemberActionContext(pin, consumer,
            delivery is { IsActive: true } ? registration?.TransferTarget : null,
            connection.Value, backend?.SessionId, Bind);
        return new(access, context, backend, SameRegistration, SameBackend, SamePublication);
    }

    private async Task<string?> ProjectMemberCatalogAsync(ActionRequest? request)
    {
        if (request is null || !request.SamePublication()) return null;
        var context = request.Context;
        try
        {
            var result = await request.Access.ListAsync(context, CancellationToken.None);
            if (!request.SamePublication() || !_catalog.HasGrantedServer(context.Pin.ServerId)) return null;
            if (result.Client == MemberActionClient.UseServiceRoute) return _catalog.ToolsListJson();
            if (result.Client != MemberActionClient.Selected || request.Backend is not { } backend ||
                _memberTools is not { } installed) return null;
            return _catalog.MemberToolsListJson(context.Pin.ServerId, backend.Slug, installed, result.Tools);
        }
        catch (Exception)
        {
            return null;
        }
    }

    // A null ticket permits only a lazy open under the stored ordinary
    // revision. A restricted ticket is never passed to the ordinary sender.
    private sealed record PendingAction(ActionRequest Request, MemberToolSelection Definition,
        MemberActionReopen Basis, MemberActionTicket? Ticket)
    {
        public override string ToString() => nameof(PendingAction);
    }

    private static bool MatchesAction(MemberActionContext context, MemberActionTicket ticket, string name) =>
        ticket.Scope.Pin == context.Pin && ticket.Scope.Consumer == context.Consumer &&
        ticket.Revision != Guid.Empty && ticket.Name == name && ticket.Admission.Pin == context.Pin &&
        ticket.Admission.Consumer == context.Consumer && ticket.Admission.SessionId == context.SessionId &&
        context.SessionId is not null;

    private static bool OrdinaryAction(MemberActionCall call) =>
        call is { Client: MemberActionClient.UseServiceRoute, Ticket: { Selection: null, Witness: null, Key: null,
            Admission.Enrollment: MemberActionEnrollment.Compatible } };

    private async Task<PendingAction?> SelectActionAsync(ActionRequest? request, ToolRoute route,
        MemberToolSelection? definition)
    {
        if (request is null || !request.SameRegistration() || route.OriginalName is not { } name ||
            definition is null || !MemberToolIsCurrent(route, definition)) return null;
        // If the request entered idle, a peer may have finished the shared
        // open during the first service check. Keep the original idle basis.
        // The live backend must acquire its own ticket under that basis.
        if (request.Backend is not null && !request.SameBackend())
        {
            // The ordinary backend can go idle during the initial service
            // check, before any action ticket exists. Require a separate
            // durable reopen decision. Never follow a replacement session.
            if (definition.Evidence is not null || request.Backend is not { IsAlive: false } ||
                CaptureActionRequest() is not { Backend: null } idle) return null;
            request = idle;
        }
        var context = request.Context;
        try
        {
            if (request.Backend is null)
            {
                if (definition.Evidence is not null) return null;
                var basis = await request.Access.AllowReopenAsync(context, CancellationToken.None);
                if (basis is null || basis.Scope.Pin != context.Pin || basis.Scope.Consumer != context.Consumer ||
                    basis.Revision == Guid.Empty || !request.SameRegistration() || !MemberToolIsCurrent(route, definition))
                    return null;
                return new(request, definition, basis, null);
            }

            var call = await request.Access.SelectAsync(context, name, CancellationToken.None);
            if (!request.SameBackend() || !MemberToolIsCurrent(route, definition) ||
                call.Ticket is not { } ticket || !MatchesAction(context, ticket, name)) return null;
            if (!OrdinaryAction(call) &&
                (call.Client != MemberActionClient.Selected || ticket.Selection is null ||
                 !request.SamePublication() || definition.Evidence is not { } evidence ||
                 ticket.Key != evidence.Key || ticket.Witness?.Stamp != evidence.Dispatch.Worker)) return null;
            return new(request, definition, new(ticket.Scope, ticket.Revision), ticket);
        }
        catch (Exception)
        {
            return null;
        }
    }

    // Only the idle path and a proven non-delivery can acquire a fresh
    // ordinary ticket. Carry the original scope, revision and definition.
    private async Task<PendingAction?> BindOrdinaryActionAsync(PendingAction action, ToolRoute route,
        SpaceBackendSession backend, bool retry)
    {
        if (!action.Request.SameRegistration() || !MemberToolIsCurrent(route, action.Definition)) return null;
        if (!retry && action.Ticket is not null)
            return ReferenceEquals(backend, action.Request.Backend) && action.Request.SameBackend() ? action : null;
        if (action.Definition.Evidence is not null || action.Ticket?.Selection is not null) return null;
        // An idle catalog has no witness. An ordinary open may now have
        // installed one. Pin that evidence to this new session and use it
        // on the wire and on return, without replacing the original definition.
        var current = CaptureActionRequest();
        if (current is null || !ReferenceEquals(backend, current.Backend) ||
            SelectMemberTool(route) is not { } reopened || reopened.Version != action.Definition.Version) return null;
        var fresh = await SelectActionAsync(current, route, reopened);
        return fresh is { Ticket.Selection: null } && fresh.Basis == action.Basis &&
            action.Request.SameRegistration() ? fresh : null;
    }

    // A newly observed session cannot use a plain offer while its caller
    // waits for the member handoff or for the final decision.
    private bool CurrentActionForDelivery(ToolRoute route, MemberToolSelection selected) =>
        (selected.Evidence is not null || _memberToolWitness is null) && MemberToolIsCurrent(route, selected);

    private static async Task<bool> RecheckOrdinaryActionAsync(PendingAction action, string name, CancellationToken ct)
    {
        var request = action.Request;
        if (!request.SameBackend() || action.Ticket is not { Selection: null } ticket ||
            ticket.Name != name) return false;
        var current = await request.Access.RecheckAsync(request.Context, name, ticket, ct);
        return OrdinaryAction(current) && current.Ticket == ticket && request.SameBackend();
    }
}
