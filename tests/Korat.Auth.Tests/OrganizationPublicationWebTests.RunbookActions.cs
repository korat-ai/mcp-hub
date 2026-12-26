using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Mcp;
using Microsoft.AspNetCore.Builder;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static async Task<MemberReceiverReservation> StartRunbookReceiverAsync(
        ApprovedOpening opening, string handle, CancellationToken ct)
    {
        var registration = await ReserveReceiverAsync(opening, handle, ct);
        Assert.True(await registration.StartAsync(ct));
        return registration;
    }

    private static async Task<SpaceMcpAggregatorGrain> OpenRunbookAsync(WebApplication host, ReviewClock clock,
        SpaceMcpPrincipal principal, string handle, Func<JsonRpcMessage, Task<string>> reply)
    {
        var opening = await RegisteredOwnerRecoveryOpeningAsync(host, principal, clock,
            () => throw new InvalidOperationException("This fixture withdraws through the employee."));
        return await OpenRunbookAsync(opening, principal, handle, default, reply);
    }

    private static Task<SpaceMcpAggregatorGrain> OpenRunbookAsync(RegisteredRunbookApproval member,
        string handle, CancellationToken ct, Func<JsonRpcMessage, Task<string>> reply) =>
        OpenRunbookAsync(member.Opening, member.Principal, handle, ct, reply);

    private static async Task<SpaceMcpAggregatorGrain> OpenRunbookAsync(ApprovedOpening opening,
        SpaceMcpPrincipal principal, string handle, CancellationToken ct, Func<JsonRpcMessage, Task<string>> reply,
        MemberReceiverReservation? started = null)
    {
        var registration = started ?? await StartRunbookReceiverAsync(opening, handle, ct);
        var id = SessionId.New();
        Assert.True(await opening.BackendAsync(handle, id, ct));
        var receiver = Receiver(opening, id);
        var request = ReceiverRequest(opening, handle, id);
        await ReceiveAsync(receiver, request);
        await AssertReceiverActiveAsync(opening, receiver, request);
        return await MemberCatalogTests.RunbookFixtureAsync(principal, opening.Policy, registration, id, reply);
    }

    // Two HTTP tests require zero backend reservations or stored sessions.
    // Keep the exact registered approval and substitute only the local source.
    // No transport, retry, remote action or production dispatch is exercised.
    private static async Task<SpaceMcpAggregatorGrain> LocalRunbookResponseAsync(
        IMemberServicePolicy policy, SpaceMcpPrincipal member, string handle, CancellationToken ct,
        Func<JsonRpcMessage, Task<string>> reply)
    {
        var pin = Assert.IsType<MemberServicePin>(member.Member);
        var registration = Assert.IsType<MemberReceiverReservation>(await Assert.IsAssignableFrom<IMemberReceiverPolicy>(policy)
            .ReserveReceiverAsync(pin, member.ConsumerIdentity, handle, ct));
        Assert.True(await registration.StartAsync(ct));
        var receiver = Assert.IsType<MemberTransferTarget>(registration.TransferTarget);
        var id = SessionId.New();
        var source = new LocalRunbookPolicy(policy, Assert.IsAssignableFrom<IMemberActionAccess>(policy),
            pin, member.ConsumerIdentity, receiver, id.Value);
        return await MemberCatalogTests.RunbookFixtureAsync(member, source, registration, id, reply);
    }

    // The local source accepts exactly the portable fixture's read. Its
    // transport double separately validates all arguments before replying.
    private sealed class LocalRunbookPolicy(IMemberServicePolicy service, IMemberActionAccess actions,
        MemberServicePin pin, ConsumerId consumer, MemberTransferTarget receiver, string session)
        : IMemberServicePolicy, IMemberActionAccess
    {
        public Task<MemberServiceTarget?> ResolveAsync(MemberServicePin expected, ConsumerId caller,
            SpaceId space, McpServerId server, CancellationToken ct) =>
            expected == pin && caller == consumer ? service.ResolveAsync(expected, caller, space, server, ct)
                : Task.FromResult<MemberServiceTarget?>(null);

        public Task<MemberActionCatalog> ListAsync(MemberActionContext context, CancellationToken ct) =>
            Task.FromResult(MemberActionCatalog.Unavailable);

        public Task<MemberActionReopen?> AllowReopenAsync(MemberActionContext context, CancellationToken ct) =>
            Task.FromResult<MemberActionReopen?>(null);

        public async Task<MemberActionCall> SelectAsync(MemberActionContext context, string name, CancellationToken ct)
        {
            if (name != "get_runbook" || context.Pin != pin || context.Consumer != consumer ||
                context.Receiver != receiver || context.SessionId != session ||
                context.ConnectionId != SpaceMcpConsumerIdentity.SyntheticConnectionId(receiver.Handle).Value)
                return MemberActionCall.Unavailable;
            var admission = new MemberActionAdmission(pin, consumer, receiver.Handle, receiver.ReceiverId, session,
                context.ConnectionId, MemberActionEnrollment.Compatible);
            var live = context.Bind(admission);
            if (!live.IsActive(admission) ||
                await actions.AllowReopenAsync(context with { SessionId = null }, ct) is not { } ordinary ||
                !live.IsActive(admission)) return MemberActionCall.Unavailable;
            return new(MemberActionClient.UseServiceRoute,
                new(admission, ordinary.Scope, name, ordinary.Revision, null, null, null));
        }

        public async Task<MemberActionCall> RecheckAsync(MemberActionContext context, string name,
            MemberActionTicket ticket, CancellationToken ct)
        {
            var current = await SelectAsync(context, name, ct);
            return current.Ticket == ticket ? current : MemberActionCall.Unavailable;
        }
    }
}
