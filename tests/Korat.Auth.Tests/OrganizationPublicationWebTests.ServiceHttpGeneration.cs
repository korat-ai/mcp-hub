using System.Text.Json.Nodes;
using Korat.Cloud.Gateways;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Korat.Relay.V1;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ServiceHttpStopSeparatesTwoWorkersForOneAddressIncludingAnEarlyDenial(bool memberHttpCoverage) =>
        WithRegisteredEntryAsync(async (writer, reader, closed, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var client = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var independent = await InviteAsync(owner, space, colleague);
            var source = await AddSourceAsync(writer, space.SpaceId, name: AdmissionSourceName);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
            var second = await PublishForRenewalAsync(owner, reviewer, review, independent, source.Id.Value);
            Task RemoveAsync() => CloseRegisteredAssignmentAsync(owner, assignment);
            var approved = await ApproveRegisteredRunbookAsync(writer, reader, client, owner,
                employee, publication, clock, RemoveAsync);
            var opening = approved.Opening;
            await AssertEntryStatusAsync(reader, approved.Tokens.Access, BadRequest);
            await AssertEntryStatusAsync(closed, approved.Tokens.Access, NotFound);
            var other = (await ApproveRegisteredRunbookAsync(writer, reader, client, owner,
                colleague, second, clock, () => CloseRegisteredAssignmentAsync(owner, independent))).Opening;
            var repository = Assert.IsType<EfMetadataRepository>(reader.Services.GetRequiredService<IMetadataRepository>());
            async Task<RelaySession> AdmitAsync(ApprovedOpening approvedOpening)
            {
                var (handle, id) = await ReserveSessionOrderAsync(approvedOpening);
                var session = await ReceiveAsync(Receiver(repository, id), ReceiverRequest(approvedOpening, handle, id));
                var (_, receipt) = await ReadAdmissionReceiverAsync(approvedOpening, id);
                var stored = Assert.IsType<MemberSessionReceipt>(receipt);
                Assert.False(stored.Sealed);
                Assert.Equal(memberHttpCoverage ? 0 : (int?)null, stored.HttpExecutionCount);
                return session;
            }

            var session = await AdmitAsync(opening);
            var survivor = await AdmitAsync(other);
            Assert.Equal(session.McpServerId, survivor.McpServerId);
            Assert.Equal((employee.Id, colleague.Id), (opening.Pin.AccountId, other.Pin.AccountId));
            Assert.NotEqual(session.GrantId, survivor.GrantId);
            Assert.NotEqual(session.AgentConnectionId, survivor.AgentConnectionId);
            var first = NewStopSignal();
            var denied = NewStopSignal();
            var releaseFirst = NewStopSignal();
            var releaseDenied = NewStopSignal();
            var disposed = NewStopSignal();
            using var transport = new NotificationsHttpTransport(clientDisposed: index =>
            {
                if (index == 3) disposed.TrySetResult();
            });

            async Task HoldAsync(ConnectionId connection, GatewayToNodeMessage message, CancellationToken _)
            {
                if (connection != session.AgentConnectionId || message.Frame is not { } frame) return;
                var reply = JsonNode.Parse(frame.Ciphertext.ToByteArray())!;
                switch (reply["id"]!.GetValue<int>())
                {
                    case 11:
                        first.TrySetResult();
                        await releaseFirst.Task;
                        break;
                    case 12:
                        denied.TrySetResult();
                        await releaseDenied.Task;
                        break;
                }
            }

            await WithNotificationProxyAsync(opening, opening.Authority, transport, TimeProvider.System, async probe =>
            {
                var ct = probe.Token;
                var proxy = probe.Proxy;
                await using var witness = await opening.Databases.CreateDbContextAsync(ct);
                var executions = witness.Set<MemberHttpExecution>().AsNoTracking();
                var removedExecutions = executions.Where(row => row.SessionId == session.Id.Value);
                try
                {
                    await ReadHttpStopRunbookAsync(probe, survivor, 20);
                    var independentWorker = proxy.ObserveExecution(survivor.Id, survivor.AgentConnectionId);
                    Assert.NotNull(independentWorker);
                    probe.ReadRunbook(session, 11);
                    await first.Task.WaitAsync(ct);
                    var old = proxy.ObserveExecution(session.Id, session.AgentConnectionId);
                    Assert.NotNull(old);
                    var original = memberHttpCoverage ? await removedExecutions.SingleAsync(ct) : null;
                    if (original is not null)
                    {
                        Assert.Equal((old.ExecutionId, old.ConnectionId.Value, employee.Id),
                            (original.ExecutionId, original.ConnectionId, original.AccountId));
                        Assert.Null(original.ConfirmedAt);
                    }
                    await RemoveAsync();
                    await Receiver(repository, session.Id).CloseAsync(SessionCloseReason.Revoked).WaitAsync(ct);
                    await proxy.CloseConsumerSessionAsync(session.Id).WaitAsync(ct);
                    Assert.Null(proxy.ObserveExecution(session.Id, session.AgentConnectionId));
                    var (closedSession, sealedReceipt) = await ReadAdmissionReceiverAsync(opening, session.Id);
                    AssertAdmissionReceiverClosed(closedSession, sealedReceipt);

                    // A frame already travelling to this grain can arrive after close.
                    var before = transport.Sent.ToArray();
                    probe.ReadRunbook(session, 12);
                    HttpMcpProxyGrain.ConsumerExecution? late = null;
                    if (original is null)
                    {
                        await denied.Task.WaitAsync(ct);
                        late = proxy.ObserveExecution(session.Id, session.AgentConnectionId);
                        Assert.NotNull(late);
                        Assert.NotEqual(old.ExecutionId, late.ExecutionId);
                        await proxy.CloseConsumerSessionAsync(session.Id).WaitAsync(ct);
                    }
                    // In the covered case the late client must dispose on its own.
                    await disposed.Task.WaitAsync(ct);
                    Assert.Equal(before, transport.Sent.ToArray());
                    if (original is not null)
                    {
                        Assert.False(denied.Task.IsCompleted);
                        Assert.Null(proxy.ObserveExecution(session.Id, session.AgentConnectionId));
                        var pending = await removedExecutions.SingleAsync(ct);
                        Assert.Equal(original.ExecutionId, pending.ExecutionId);
                        Assert.Null(pending.ConfirmedAt);
                        probe.AssertEmpty();
                    }
                    await ReadHttpStopRunbookAsync(probe, survivor, 21);
                    Assert.False(old.Stopped.IsCompleted);
                    releaseFirst.TrySetResult();
                    await old.Stopped.WaitAsync(ct);
                    var response = await probe.ReadFrame(session);
                    Assert.Equal(11, response["id"]!.GetValue<int>());
                    AssertRunbookResult(response["result"]);
                    if (late is not null)
                    {
                        Assert.False(late.Stopped.IsCompleted);
                        releaseDenied.TrySetResult();
                        await late.Stopped.WaitAsync(ct);
                        var rejection = await probe.ReadFrame(session);
                        Assert.Equal(12, rejection["id"]!.GetValue<int>());
                        Assert.Equal(-32000, rejection["error"]!["code"]!.GetValue<int>());
                        Assert.Null(rejection["result"]);
                    }
                    if (original is not null)
                    {
                        var stopped = await removedExecutions.SingleAsync(ct);
                        Assert.Equal((original.ExecutionId, original.ConnectionId, original.AccountId, original.ReservedAt),
                            (stopped.ExecutionId, stopped.ConnectionId, stopped.AccountId, stopped.ReservedAt));
                        Assert.NotNull(stopped.ConfirmedAt);
                    }
                    await ReadHttpStopRunbookAsync(probe, survivor, 22);
                    Assert.Same(independentWorker, proxy.ObserveExecution(survivor.Id, survivor.AgentConnectionId));
                    Assert.False(independentWorker.Stopped.IsCompleted);
                    if (original is not null)
                    {
                        var pending = await executions.SingleAsync(row => row.SessionId == survivor.Id.Value, ct);
                        Assert.Equal((independentWorker.ExecutionId, survivor.AgentConnectionId.Value, colleague.Id),
                            (pending.ExecutionId, pending.ConnectionId, pending.AccountId));
                        Assert.Null(pending.ConfirmedAt);
                    }
                    probe.AssertEmpty();
                }
                finally
                {
                    releaseFirst.TrySetResult();
                    releaseDenied.TrySetResult();
                }
            }, beforePublish: HoldAsync);
        }, memberHttpCoverage: memberHttpCoverage);
}
