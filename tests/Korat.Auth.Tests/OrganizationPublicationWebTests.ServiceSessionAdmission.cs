using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.GrainInterfaces;
using Korat.Grains;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ServiceSessionReceiverAdmissionReturnsOrClosesACommittedOpen(bool withdrawAfterOpen) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var handle = MintIntentHandle();
            Assert.True(await opening.HandleAsync(handle));
            AdmissionReceiverProbe? probe = null;
            SessionId? received = null;

            async Task AfterOpen(RelaySession session)
            {
                received = session.Id;
                var (row, receipt) = await ReadAdmissionReceiverAsync(opening, session.Id);
                Assert.Equal(SessionStatus.Active, Assert.IsType<SessionRecord>(row).Status);
                Assert.False(Assert.IsType<MemberSessionReceipt>(receipt).Sealed);
                if (withdrawAfterOpen) await opening.Withdraw();
            }

            var admission = await SessionAdmissionCharacterizationTests.AdmitApprovedServiceAsync(opening.Policy,
                opening.Pin, opening.Consumer, opening.Target.Server, handle,
                sessionFactory: id => probe = new(Receiver(opening, id), afterOpen: AfterOpen));
            var receivedId = Assert.IsType<SessionId>(received);
            var receiver = Assert.IsType<AdmissionReceiverProbe>(probe);
            Assert.Equal(0, receiver.GetCalls);
            var (session, finalReceipt) = await ReadAdmissionReceiverAsync(opening, receivedId);

            if (withdrawAfterOpen)
            {
                Assert.IsType<AdmissionResult.Denied>(admission);
                AssertAdmissionReceiverClosed(session, finalReceipt);
                return;
            }

            var opened = Assert.IsType<AdmissionResult.Opened>(admission);
            Assert.Equal(receivedId, opened.SessionId);
            var stored = Assert.IsType<SessionRecord>(session);
            Assert.Equal(SessionStatus.Active, stored.Status);
            Assert.Equal((opening.Pin.GrantId, opening.Consumer.Value, opened.HomeGatewayId.Value),
                (stored.GrantId, stored.ConsumerId, stored.HomeGatewayId));
            Assert.False(Assert.IsType<MemberSessionReceipt>(finalReceipt).Sealed);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ServiceSessionReceiverAdmissionSealsACommitFailure(bool committed)
    {
        var fault = new SessionOrderCommitFault(committed);
        return WithApprovedOpeningAsync(async opening =>
        {
            var independentHandle = MintIntentHandle();
            Assert.True(await opening.HandleAsync(independentHandle));
            var independent = Assert.IsType<AdmissionResult.Opened>(
                await SessionAdmissionCharacterizationTests.AdmitApprovedServiceAsync(opening.Policy,
                    opening.Pin, opening.Consumer, opening.Target.Server, independentHandle,
                    sessionFactory: id => Receiver(opening, id)));

            var handle = MintIntentHandle();
            Assert.True(await opening.HandleAsync(handle));
            AdmissionReceiverProbe? probe = null;
            (SessionStatus? Status, bool? Sealed)? beforeCleanup = null;

            ISessionGrain CreateReceiver(SessionId id)
            {
                Assert.Null(fault.Session);
                fault.Session = id;
                return probe = new(Receiver(opening, id), beforeClose: async () =>
                {
                    var (row, receipt) = await ReadAdmissionReceiverAsync(opening, id);
                    beforeCleanup = (row?.Status, receipt?.Sealed);
                });
            }

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SessionAdmissionCharacterizationTests.AdmitApprovedServiceAsync(opening.Policy,
                    opening.Pin, opening.Consumer, opening.Target.Server, handle, sessionFactory: CreateReceiver));
            Assert.Contains("could not be confirmed", error.Message);
            Assert.Equal(1, fault.CommitAttempts);
            Assert.Equal(committed ? 1 : 0, fault.Commits);
            Assert.Equal(0, Assert.IsType<AdmissionReceiverProbe>(probe).GetCalls);

            var failedId = Assert.IsType<SessionId>(fault.Session);
            Assert.NotEqual(independent.SessionId, failedId);
            var before = Assert.IsType<(SessionStatus? Status, bool? Sealed)>(beforeCleanup);
            Assert.Equal(committed ? SessionStatus.Active : (SessionStatus?)null, before.Status);
            Assert.Equal(committed ? false : (bool?)null, before.Sealed);

            var (session, receipt) = await ReadAdmissionReceiverAsync(opening, failedId);
            if (committed)
                AssertAdmissionReceiverClosed(session, receipt);
            else
            {
                Assert.Null(session);
                Assert.True(Assert.IsType<MemberSessionReceipt>(receipt).Sealed);
            }

            var request = ReceiverRequest(opening, handle, failedId);
            Assert.NotNull(await opening.Policy.ResolveAsync(opening.Pin, opening.Consumer,
                request.SpaceId, request.McpServerId, default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => ReceiveAsync(Receiver(opening, failedId), request));
            Assert.Equal(1, fault.CommitAttempts);

            var (afterRetry, retryReceipt) = await ReadAdmissionReceiverAsync(opening, failedId);
            if (committed)
            {
                AssertAdmissionReceiverClosed(afterRetry, retryReceipt);
                Assert.Equal(session!.EndedAt, afterRetry!.EndedAt);
            }
            else
            {
                Assert.Null(afterRetry);
                Assert.True(Assert.IsType<MemberSessionReceipt>(retryReceipt).Sealed);
            }

            var (neighbor, neighborReceipt) = await ReadAdmissionReceiverAsync(opening, independent.SessionId);
            Assert.Equal(SessionStatus.Active, Assert.IsType<SessionRecord>(neighbor).Status);
            Assert.False(Assert.IsType<MemberSessionReceipt>(neighborReceipt).Sealed);
        }, fault);
    }

    [Fact]
    public Task ServiceSessionReceiverRecoveryAfterLostReplyAndFailedClosePreservesReapproval()
    {
        var close = new FailFirstSessionClose();
        var fault = new SessionOrderCommitFault(committed: true, close);
        return WithApprovedOpeningAsync(async original =>
        {
            var handle = MintIntentHandle();
            Assert.True(await original.HandleAsync(handle));
            ISessionGrain CreateReceiver(SessionId id)
            {
                Assert.Null(fault.Session);
                close.Session = fault.Session = id;
                return Receiver(original, id);
            }

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SessionAdmissionCharacterizationTests.AdmitApprovedServiceAsync(original.Policy,
                    original.Pin, original.Consumer, original.Target.Server, handle, sessionFactory: CreateReceiver));
            Assert.Contains("could not be confirmed", error.Message);
            var id = Assert.IsType<SessionId>(fault.Session);
            Assert.Equal(1, fault.Commits);
            Assert.Null(close.Session); // The attempted close reached SaveChanges and rolled back.
            var (row, receipt) = await ReadAdmissionReceiverAsync(original, id);
            Assert.Equal(SessionStatus.Active, Assert.IsType<SessionRecord>(row).Status);
            Assert.False(Assert.IsType<MemberSessionReceipt>(receipt).Sealed);

            await original.Withdraw();
            var renewed = await original.Reapprove();
            var next = MintIntentHandle();
            Assert.True(await renewed.HandleAsync(next));
            var current = Assert.IsType<AdmissionResult.Opened>(
                await SessionAdmissionCharacterizationTests.AdmitApprovedServiceAsync(renewed.Policy,
                    renewed.Pin, renewed.Consumer, renewed.Target.Server, next,
                    sessionFactory: key => Receiver(renewed, key)));
            Assert.Equal((original.Consumer, original.Pin.ServerId), (renewed.Consumer, renewed.Pin.ServerId));
            Assert.NotEqual(original.Pin.GrantId, renewed.Pin.GrantId);
            Assert.NotEqual(id, current.SessionId);

            // No original receiver or in-memory registry survives. Only the
            // historical reservation identifies which session may be closed.
            await using var observer = await original.Databases.CreateDbContextAsync();
            var pin = original.Pin;
            var org = await observer.Set<MemberServiceRequest>().Select(r => r.OrganizationId).Distinct().SingleAsync();
            var recovery = new MemberOpeningRecovery(original.Databases);
            var page = Assert.IsType<MemberOpeningRecovery.Page>(await recovery.ReadAsync(org, pin.ActivationId, pin.GrantId));
            Assert.Null(page.Next);
            var found = Assert.Single(page.Items);
            Assert.Equal((handle, pin, id.Value), (found.Handle, found.Pin, found.Backend!.SessionId));
            await Receiver(original, new(found.Backend.SessionId)).CloseAsync(SessionCloseReason.Revoked);
            var (closed, sealedReceipt) = await ReadAdmissionReceiverAsync(original, id);
            AssertAdmissionReceiverClosed(closed, sealedReceipt);
            var (active, currentReceipt) = await ReadAdmissionReceiverAsync(renewed, current.SessionId);
            Assert.Equal((renewed.Pin.GrantId, SessionStatus.Active),
                (Assert.IsType<SessionRecord>(active).GrantId, active!.Status));
            Assert.False(Assert.IsType<MemberSessionReceipt>(currentReceipt).Sealed);
            Assert.Null((await observer.Set<MemberActivation>().AsNoTracking()
                .SingleAsync(a => a.Id == pin.ActivationId)).InvalidationCompletedAt);
        }, fault);
    }

    private static async Task<(SessionRecord? Row, MemberSessionReceipt? Receipt)> ReadAdmissionReceiverAsync(
        ApprovedOpening opening, SessionId id)
    {
        await using var db = await opening.Databases.CreateDbContextAsync();
        var row = await db.Sessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id.Value);
        var receipt = await db.Set<MemberSessionReceipt>().AsNoTracking().SingleOrDefaultAsync(r => r.SessionId == id.Value);
        return (row, receipt);
    }

    private static void AssertAdmissionReceiverClosed(SessionRecord? row, MemberSessionReceipt? receipt)
    {
        var session = Assert.IsType<SessionRecord>(row);
        Assert.Equal(SessionStatus.Closed, session.Status);
        Assert.Equal(SessionCloseReason.Revoked, session.CloseReason);
        Assert.NotNull(session.EndedAt);
        Assert.True(Assert.IsType<MemberSessionReceipt>(receipt).Sealed);
    }

    private sealed class AdmissionReceiverProbe(SessionGrain receiver, Func<RelaySession, Task>? afterOpen = null,
        Func<Task>? beforeClose = null) : ISessionGrain
    {
        public int GetCalls { get; private set; }

        public async Task<RelaySession> OpenAsync(GrantId grantId, ConsumerId agentClientId, McpServerId mcpServerId,
            NodeId clientNodeId, NodeId publisherNodeId, GatewayId homeGatewayId, SpaceId spaceId,
            ConnectionId agentConnectionId = default)
        {
            var opened = await receiver.OpenAsync(grantId, agentClientId, mcpServerId, clientNodeId, publisherNodeId,
                homeGatewayId, spaceId, agentConnectionId);
            if (afterOpen is not null) await afterOpen(opened);
            return opened;
        }

        public async Task CloseAsync(SessionCloseReason reason)
        {
            if (beforeClose is not null) await beforeClose();
            await receiver.CloseAsync(reason);
        }

        public Task<RelaySession> GetAsync()
        {
            GetCalls++;
            return receiver.GetAsync();
        }

        public Task RecordBytesAsync(long sent, long received) => receiver.RecordBytesAsync(sent, received);

        public Task RevokeAsync() => receiver.RevokeAsync();
    }
}
