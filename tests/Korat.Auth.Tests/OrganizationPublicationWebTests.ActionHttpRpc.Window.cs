using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;
using Korat.Cloud.Gateways;
using Korat.Domain;
using Korat.Domain.Persistence;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ActionHttpRpcApprovedReplyUsesItsOwnWindowAfterAQueuedWrite() =>
        WithEmployeeListStatusAsync(seed =>
        {
            var clock = new IdleNotificationClock(DateTimeOffset.UtcNow);
            return WithInstalledConnectionAsync(seed, async source =>
            {
                await source.AllowAsync();
                var ct = source.Token;
                var queue = source.Queue;
                var ticket = await QueuedTicketAsync(source);
                var offer = QueuedOffer(ticket, 593);
                var peer = SessionId.New();
                var connection = source.Session.AgentConnectionId;
                Assert.True(await seed.Opening.BackendAsync(source.Receiver.TransferTarget!.Handle, peer, ct));
                var registration = Assert.IsType<SessionRoutingTable.AgentStreamRegistration>(queue.ReplyRegistration);
                Assert.True(registration.TryBindBackend(peer.Value));

                var worker = HttpWorker(source.Probe, source.Session);
                var turn = PushTurn(source.Probe, source.Session);
                var pending = worker.GetType().GetField("_pending", BindingFlags.Instance | BindingFlags.NonPublic)!;
                int Owned() => Assert.IsType<int>(pending.GetValue(worker));
                var read = Assert.IsAssignableFrom<Task>(queue.NotificationRead);
                await clock.WaitForTimerAsync(MemberDispatchProtocol.RenewAfter, ct);
                while (Owned() != 1 || turn.CurrentCount != 1) await Task.Delay(1, ct);

                var entered = NewStopSignal();
                var release = NewStopSignal();
                var answered = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                var offered = NewStopSignal();
                var admissions = 0;
                queue.BeforeReplyAdmission = token =>
                {
                    Interlocked.Increment(ref admissions);
                    return entered.TrySetResult() ? release.Task.WaitAsync(token) : Task.CompletedTask;
                };
                queue.HoldResponse = (id, _) =>
                {
                    if (id == 593) answered.TrySetResult(Stopwatch.GetTimestamp());
                    return Task.CompletedTask;
                };
                Task<JsonNode>? peerFrame = null;
                var peerFirst = false;
                queue.BeforeReplyReturn = _ =>
                {
                    peerFrame = source.Probe.ReadFrame(peer, connection);
                    peerFirst = peerFrame.IsCompletedSuccessfully;
                    offered.TrySetResult();
                    return Task.FromResult(true);
                };

                var write = source.WorkerRoutes.PushHttpCloudResponseAsync(peer, connection,
                    """{"jsonrpc":"2.0","id":42,"result":{}}"""u8.ToArray(), ct);
                try
                {
                    await entered.Task.WaitAsync(ct);
                    await queue.SendAsync(offer);
                    var ready = await answered.Task.WaitAsync(ct);
                    // The frozen GET is idle. The worker owns one FIFO reference.
                    // PushGate alone precedes routing. Own adds the second reference
                    // only after the local route has reached the busy writer.
                    while (turn.CurrentCount != 0 || Owned() != 2) await Task.Delay(1, ct);
                    queue.AssertReceived(source, 593);
                    var previous = NotificationDeadline(worker);
                    var checkpoint = clock.TimerCount;
                    // WriteLock has a real-time timeout. Age only the permission
                    // clock, renewing the live GET midway through the wait.
                    // Step past the renewal point so its permission timeout
                    // cannot be mistaken for the next scheduled renewal.
                    var skew = MemberDispatchProtocol.RenewAfter / 4;
                    clock.Advance(MemberDispatchProtocol.RenewAfter + skew);
                    await clock.WaitForTimerAsync(MemberDispatchProtocol.RenewAfter, ct, checkpoint);
                    Assert.NotSame(previous, NotificationDeadline(worker));
                    clock.Advance(MemberDispatchProtocol.RenewAfter - skew / 2);
                    Assert.Equal(offer.Evidence.Worker, await queue.Proxy.ReadMemberToolStampAsync(
                        source.Session.Id.Value, connection.Value, offer.Evidence.ActivationId, offer.Evidence.GrantId, ct));
                    Assert.True(Stopwatch.GetElapsedTime(ready) < MemberDispatchProtocol.Lifetime,
                        "The real writer wait budget was exhausted while advancing the permission clock.");
                    Assert.False(read.IsCompleted);
                    Assert.False(write.IsCompleted);
                    Assert.Equal(0, turn.CurrentCount);
                    Assert.Equal(1, Volatile.Read(ref admissions));
                    Assert.Empty(queue.OfferedReplies);
                    queue.AssertNoOrdinaryReply();
                    queue.AssertNoReply();
                }
                finally { release.TrySetResult(); }

                Assert.True(await write.WaitAsync(ct));
                await Task.WhenAny(offered.Task, read).WaitAsync(ct);
                Assert.True(offered.Task.IsCompletedSuccessfully, "The live employee GET ended before the approved reply.");
                Assert.False(read.IsCompleted);
                Assert.True(peerFirst);
                Assert.Equal(42, (await peerFrame!)["id"]!.GetValue<int>());
                Assert.Equal(2, Volatile.Read(ref admissions));
                await queue.ReplyAsync(593, allowed: true);
                await WaitForOutputStateAsync(source, offer.AttemptId, "returned");
                Assert.Equal(offer, Assert.Single(queue.OfferedReplies).Dispatch);
                Assert.Equal(offer, Assert.Single(queue.ReturnedReplies).Dispatch);
                Assert.Empty(queue.DeniedReplies);
                await AssertStartedAsync(source, offer);
                Assert.Equal(ticket.Revision, (await QueuedTicketAsync(source)).Revision);
                queue.AssertReceived(source, 593);
                queue.AssertNoReply();
                queue.AssertNoOrdinaryReply();
            }, queuedReads: true, notificationClock: clock);
        }, reviewSeconds: 3600, restrictedEnrollment: true);
}
