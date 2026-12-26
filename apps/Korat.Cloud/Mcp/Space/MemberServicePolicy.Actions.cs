using System.Text.Json.Serialization;
using Korat.Cloud.Gateways;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;

namespace Korat.Cloud.Mcp.Space;

// Local to one grain turn and its continuations. No client supplies the
// enrollment, and neither a name nor a cached catalog can issue a ticket.
internal sealed record MemberActionContext(MemberServicePin Pin, ConsumerId Consumer, MemberTransferTarget? Receiver,
    string ConnectionId, string? SessionId, Func<MemberActionAdmission, MemberActionLive> Bind)
{
    public override string ToString() => nameof(MemberActionContext);
}

internal sealed record MemberActionReopen([property: JsonIgnore] MemberActionScope Scope,
    [property: JsonIgnore] Guid Revision)
{
    public override string ToString() => nameof(MemberActionReopen);
}

internal interface IMemberActionAccess
{
    Task<MemberActionCatalog> ListAsync(MemberActionContext context, CancellationToken ct);
    Task<MemberActionCall> SelectAsync(MemberActionContext context, string name, CancellationToken ct);
    Task<MemberActionCall> RecheckAsync(MemberActionContext context, string name, MemberActionTicket ticket,
        CancellationToken ct);
    Task<MemberActionReopen?> AllowReopenAsync(MemberActionContext context, CancellationToken ct);
}

internal sealed partial class MemberServicePolicy : IMemberActionAccess
{
    internal Task<MemberReceiptProof> ReadReceiptAsync(MemberActionContext context, MemberActionTicket ticket,
        MemberActionReply reply, Func<bool> stillWaiting, CancellationToken ct) =>
        InActionScopeAsync(context, reader => reader.ReadActionReceiptAsync(reply, ticket, stillWaiting, ct),
            MemberReceiptProof.Missing, ct);

    public async Task<MemberActionCatalog> ListAsync(MemberActionContext context, CancellationToken ct)
    {
        if (context.SessionId is null)
            return await AllowReopenAsync(context, ct) is not null
                ? MemberActionCatalog.UseServiceRoute : MemberActionCatalog.Unavailable;
        return await ReadActionsAsync(context, (reader, bindings) => reader.ListMemberActionsAsync(bindings, ct),
            MemberActionCatalog.Unavailable, ct);
    }

    public Task<MemberActionCall> SelectAsync(MemberActionContext context, string name, CancellationToken ct) =>
        ReadActionsAsync(context, (reader, bindings) => reader.SelectMemberActionAsync(bindings, name, ct),
            MemberActionCall.Unavailable, ct);

    public Task<MemberActionCall> RecheckAsync(MemberActionContext context, string name, MemberActionTicket ticket,
        CancellationToken ct) =>
        ReadActionsAsync(context, (reader, bindings) => reader.RecheckMemberActionAsync(bindings, name, ticket, ct),
            MemberActionCall.Unavailable, ct);

    public Task<MemberActionReopen?> AllowReopenAsync(MemberActionContext context, CancellationToken ct) =>
        InActionScopeAsync<MemberActionReopen?>(context, reader => reader.ReadMemberActionReopenAsync(context, ct),
            null, ct);

    private Task<T> ReadActionsAsync<T>(MemberActionContext context,
        Func<OrganizationPublications, MemberActionBindings, Task<T>> read, T unavailable, CancellationToken ct) =>
        InActionScopeAsync(context, reader =>
        {
            if (context.SessionId is not { Length: 32 } session || !session.All(char.IsAsciiHexDigitLower))
                return Task.FromResult(unavailable);

            // Capture both views of the same registration before yielding.
            // Only the approval in the reader's snapshot can choose one.
            var receiver = context.Receiver!;
            var compatible = new MemberActionAdmission(context.Pin, context.Consumer, receiver.Handle,
                receiver.ReceiverId, session, context.ConnectionId, MemberActionEnrollment.Compatible);
            return read(reader, new(compatible, context.Bind));
        }, unavailable, ct);

    private async Task<T> InActionScopeAsync<T>(MemberActionContext context,
        Func<OrganizationPublications, Task<T>> read, T unavailable, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Coherent(context.Pin, context.Consumer) || context.Receiver is not { Handle.Length: 32 } receiver ||
            receiver.ReceiverId == Guid.Empty || !receiver.Handle.All(char.IsAsciiHexDigitUpper) ||
            SpaceMcpConsumerIdentity.SyntheticConnectionId(receiver.Handle).Value != context.ConnectionId)
            return unavailable;

        T result;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            result = await read(scope.ServiceProvider.GetRequiredService<OrganizationPublications>());
        }
        catch (Exception)
        {
            // A missing reader or ambiguous result cannot enable service routing.
            result = unavailable;
        }
        ct.ThrowIfCancellationRequested();
        return result;
    }
}
