using Korat.Cloud.Mcp.Space;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Broker = Korat.Auth.Tests.NatsRecipientIntegrationTests;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RegisteredActionHttpReceiverRejectsRestoredDecisionBeforeHttp(bool telemetry) =>
        Broker.WithBrokerAsync(url => WithActionHttpEntryAsync(telemetry, async entry =>
        {
            const string updated = """{"content":[{"type":"text","text":"Synthetic guide after restore"}]}""";
            var network = Assert.IsType<ActionTransferNetwork>(entry.Network);
            var source = entry.Source;
            var ct = entry.Token;
            var request = WaiterRequest(17);
            var initialization = Assert.Single(await entry.WritesAsync());
            Assert.NotNull(initialization.ConfirmedAt);
            var (ready, release) = HoldReadyResponse(entry);
            var pending = entry.SendAsync(request);
            MemberActionResult held;
            Guid restoredRevision;
            try
            {
                Assert.Same(ready, await Task.WhenAny(ready, pending).WaitAsync(ct));
                held = await AssertOneActionSourceAsync(entry);
                AssertAppResult(entry, held, RunbookResult);
                await AssertRemoteReceiptAsync(entry, network, held);
                await AssertNoHttpAsync(held);

                await RemoveOutputActionAsync(source);
                AssertReaderWithheld(await source.SelectAsync());
                await entry.AssertPeerAsync();
                await source.AllowAsync();
                var restored = await QueuedTicketAsync(source);
                restoredRevision = restored.Revision;
                Assert.NotEqual(held.Source.Dispatch.PolicyRevision, restoredRevision);
                Assert.Equal(held.Source.Dispatch.Generation, restored.Selection!.Generation);
                Assert.False(pending.IsCompleted);
                await AssertNoHttpAsync(held);
            }
            finally { release.TrySetResult(); }

            Assert.Equal((404, 0, 0), (await pending.WaitAsync(ct)).Summary);
            await AssertNoHttpAsync(held);

            // Same handle and JSON-RPC ID, with a newly fetched synthetic result.
            source.Transport.OverrideCallResult = updated;
            var (nextReady, resume) = HoldReadyResponse(entry);
            var reply = entry.SendAsync(request);
            MemberActionResult fresh;
            try
            {
                Assert.Same(nextReady, await Task.WhenAny(nextReady, reply).WaitAsync(ct));
                Assert.Equal(2, entry.Selected.Count);
                fresh = entry.Selected.Last();
                Assert.False(fresh.Source.IsRefusal);
                AssertAppResult(entry, fresh, updated);
                var old = held.Source.Dispatch;
                var next = fresh.Source.Dispatch;
                Assert.Equal((old.Evidence.SessionId, old.Evidence.ConnectionId, old.Generation),
                    (next.Evidence.SessionId, next.Evidence.ConnectionId, next.Generation));
                Assert.Equal(held.ClientIdJson, fresh.ClientIdJson);
                Assert.NotEqual(old.AttemptId, next.AttemptId);
                Assert.NotEqual(old.RequestId, next.RequestId);
                Assert.Equal(restoredRevision, next.PolicyRevision);
                Assert.NotEqual(held.Digest, fresh.Digest);
                await entry.Queue.ReadReplyAsync(checked((int)next.RequestId), false);
                await AssertStartedAsync(source, next);
                await AssertRemoteReceiptAsync(entry, network, fresh);
                await AssertNoHttpAsync(fresh);
                Assert.False(reply.IsCompleted);
            }
            finally { resume.TrySetResult(); }

            var output = await reply.WaitAsync(ct);
            Assert.Equal(200, output.Status);
            Assert.Empty(output.SessionHandles);
            Assert.Equal(fresh.Bytes.ToByteArray(), output.Content);
            Assert.Equal(output.Content, Assert.Single(entry.Output.Offered));
            Assert.Equal(output.Content, Assert.Single(entry.Output.Returned));
            Assert.Null(await ReadHttpOutputAsync(entry, held));
            var returned = Assert.IsType<MemberActionOutput>(await ReadHttpOutputAsync(entry, fresh));
            Assert.Equal("returned", returned.State);
            Assert.NotNull(returned.InvokedAt);
            Assert.NotNull(returned.FinishedAt);
            var writes = await entry.WritesAsync();
            Assert.Equal(2, writes.Length);
            Assert.Contains(writes, write => write.AttemptId == initialization.AttemptId);
            Assert.Equal(returned.ReservationId, Assert.Single(writes, write => write.AttemptId != initialization.AttemptId).AttemptId);
            Assert.All(writes, write => Assert.NotNull(write.ConfirmedAt));

            var dispatches = new[] { held.Source.Dispatch, fresh.Source.Dispatch };
            entry.Queue.AssertReceived(source, dispatches.Select(d => checked((int)d.RequestId)).ToArray());
            Assert.Equal(dispatches, entry.Queue.OfferedReplies.Select(r => r.Dispatch));
            Assert.Equal(dispatches, entry.Queue.ReturnedReplies.Select(r => r.Dispatch));
            Assert.Equal(2, entry.Dispatches.Count);
            Assert.All(entry.Dispatches, call => Assert.Equal(nameof(ISpaceMcpAggregatorGrain.DispatchMemberToolCallAsync), call));
            Assert.Empty(entry.Ordinary);
            entry.Queue.AssertNoOrdinaryReply();
            network.AssertNoPacket();
            await using var observer = Database(entry.Writer);
            Assert.Equal(2L, await observer.Set<MemberResponseCoverage>().Where(c => c.Handle == entry.Handle)
                .Select(c => c.AttemptCount).SingleAsync(ct));
            Assert.Equal(2, await observer.Set<MemberActionStart>().CountAsync(s =>
                s.ActivationId == entry.Member.Opening.Pin.ActivationId, ct));
            Assert.Equal(2, await observer.Set<MemberTransferAttempt>().CountAsync(t =>
                t.Handle == entry.Handle && t.ActionId != null, ct));
            await entry.AssertPeerAsync();

            async Task AssertNoHttpAsync(MemberActionResult result)
            {
                var write = Assert.Single(await entry.WritesAsync());
                Assert.Equal(initialization.AttemptId, write.AttemptId);
                Assert.Equal(initialization.ConfirmedAt, write.ConfirmedAt);
                Assert.Empty(entry.Output.Offered);
                Assert.Empty(entry.Output.Returned);
                Assert.Null(await ReadHttpOutputAsync(entry, result));
            }
        }, brokerUrl: url));

    private static async Task AssertRemoteReceiptAsync(ActionHttpEntry entry, ActionTransferNetwork network,
        MemberActionResult result)
    {
        var packet = await network.ReadPacketAsync(entry.Token);
        var dispatch = result.Source.Dispatch;
        Assert.Equal(dispatch, packet.Reply.Dispatch);
        Assert.Equal(result.Source.Bytes.ToByteArray(), packet.Reply.Bytes.ToByteArray());
        Assert.Equal(result.Source.Digest(), packet.Reply.Digest());
        var transfer = await WaitForActionTransferAsync(entry.Source, dispatch.AttemptId, r => r.FinishedAt.HasValue);
        Assert.False(transfer.Withheld);
        Assert.NotNull(transfer.ClaimedAt);
        Assert.NotNull(transfer.ActionFinishId);
        // The receiver can finish before the publisher has saved its own return.
        await WaitForTransferStageAsync(entry.Source, dispatch.AttemptId, "publication", "returned");
        await WaitForTransferStageAsync(entry.Source, dispatch.AttemptId, "receiver", "returned");
        await AssertTransferBindingAsync(entry.Source, packet, transfer, "returned", "returned");
        Assert.Equal(entry.Handle, transfer.Handle);
    }
}
