using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Google.Protobuf;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Domain.Entities;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Korat.Relay.V1;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static Task WithQueuedActionsAsync(Func<InstalledConnection, QueuedReads, Task> run, string replyTarget = "typed") =>
        WithEmployeeListStatusAsync(seed => WithQueuedConnectionAsync(seed, run, replyTarget),
            reviewSeconds: 3600, restrictedEnrollment: true);

    private static Task WithQueuedConnectionAsync(EmployeeListCard seed, Func<InstalledConnection, QueuedReads, Task> run,
        string replyTarget = "typed") =>
        WithInstalledConnectionAsync(seed, async source =>
        {
            Assert.NotSame(seed.WriterServices, seed.ReaderServices);
            await source.AllowAsync();
            await run(source, source.Queue);
        }, queuedReads: true, replyTarget: replyTarget);

    private static byte[] QueuedBytes(int id) => Encoding.UTF8.GetBytes(RunbookCall(id, qualified: false));

    private static MemberActionDispatch QueuedOffer(MemberActionTicket ticket, int id) =>
        MemberActionOffer.Freeze(ticket, QueuedBytes(id), DateTimeOffset.UtcNow.AddMinutes(2));

    private static async Task<MemberActionTicket> QueuedTicketAsync(InstalledConnection source) =>
        Assert.IsType<MemberActionTicket>((await source.SelectAsync()).Ticket);

    // This starts below the closed employee entry. Only discovery uses the fixture's
    // in-process forwarder. Each call must pass through the router and the live FIFO.
    private sealed class QueuedCallBoundary(HttpMcpProxyGrain receiver)
    {
        private readonly ConcurrentDictionary<Guid, TaskCompletionSource> accepted = new();
        internal Action<MemberActionDispatch>? Enqueued { get; set; }
        internal Func<MemberActionDispatch, Task>? AfterDecision { get; set; }

        internal Task WaitForEnqueueAsync(Guid id, CancellationToken ct) =>
            accepted.GetOrAdd(id, _ => NewStopSignal()).Task.WaitAsync(ct);

        internal IHttpMcpProxyGrain Proxy => InvalidationFake<IHttpMcpProxyGrain>((method, args) =>
            method.Name switch
            {
                nameof(IHttpMcpProxyGrain.DispatchRestrictedMemberToolAsync) =>
                    ForwardAsync((byte[])args![0]!, (Korat.Domain.ConnectionId)args[1]!, (Korat.Domain.SessionId)args[2]!,
                        (MemberActionDispatch)args[3]!, (CancellationToken)args[4]!),
                nameof(IHttpMcpProxyGrain.CancelRestrictedMemberToolAsync) =>
                    receiver.CancelRestrictedMemberToolAsync((MemberActionDispatch)args![0]!, (CancellationToken)args[1]!),
                _ => throw new NotSupportedException(method.Name)
            });

        // Orleans only relays a caller's cancellation while the grain call
        // is active. A direct in-memory token would survive a premature ACK.
        private async Task ForwardAsync(byte[] bytes, Korat.Domain.ConnectionId connection, Korat.Domain.SessionId session,
            MemberActionDispatch dispatch, CancellationToken caller)
        {
            using var remote = new CancellationTokenSource();
            using var registration = caller.Register(remote.Cancel);
            var decision = receiver.DispatchRestrictedMemberToolAsync(bytes, connection, session, dispatch, remote.Token);
            accepted.GetOrAdd(dispatch.AttemptId, _ => NewStopSignal()).TrySetResult();
            Enqueued?.Invoke(dispatch);
            await decision;
            if (AfterDecision is { } hold) await hold(dispatch);
        }
    }

    private sealed class QueuedReads(NotificationProbe probe, RelaySession session, SessionRoutingTable table,
        MemberReceiverReservation receiver)
    {
        private readonly TaskCompletionSource reached = NewStopSignal();
        private readonly TaskCompletionSource release = NewStopSignal();
        private int? held;
        internal HttpMcpProxyGrain Proxy => probe.Proxy;
        internal QueuedCallBoundary Boundary => probe.Restricted;
        internal Task? NotificationRead => probe.NotificationCompletion(session);
        internal Func<int?, CancellationToken, Task>? HoldResponse { get; set; }
        internal int? LoseResponse { get; set; }
        internal ConcurrentQueue<JsonNode> Received { get; } = new();
        internal Func<CancellationToken, Task>? BeforeReplyAdmission { get; set; }
        internal Func<MemberActionReply, Task<bool>>? BeforeReplyReturn { get; set; }
        internal ConcurrentQueue<MemberActionReply> OfferedReplies { get; } = new();
        internal ConcurrentQueue<MemberActionReply> ReturnedReplies { get; } = new();
        internal TaskCompletionSource DenialRecorded { get; } = NewStopSignal();
        internal ConcurrentQueue<MemberActionReply> DeniedReplies { get; } = new();
        internal SessionRoutingTable.AgentStreamRegistration? ReplyRegistration { get; set; }
        private readonly Channel<MemberActionReply> replies = Channel.CreateUnbounded<MemberActionReply>();

        internal Task<bool> RecordReplyAsync(MemberActionReply reply)
        {
            OfferedReplies.Enqueue(reply);
            Assert.Equal(session.AgentConnectionId.Value, reply.Dispatch.Evidence.ConnectionId);
            Assert.Equal(session.Id.Value, reply.Dispatch.Evidence.SessionId);
            Assert.Equal(receiver.TransferTarget!.ReceiverId, reply.Dispatch.ReceiverId);
            // Evaluate the test callback before crossing an async boundary, so
            // a synchronous exception and a faulted write task are distinct.
            var completion = BeforeReplyReturn?.Invoke(reply) ?? Task.FromResult(true);
            return ObserveCompletionAsync(completion);

            async Task<bool> ObserveCompletionAsync(Task<bool> pending)
            {
                if (!await pending)
                {
                    DeniedReplies.Enqueue(reply);
                    DenialRecorded.TrySetResult();
                    return false;
                }
                ReturnedReplies.Enqueue(reply);
                Assert.True(replies.Writer.TryWrite(reply));
                return true;
            }
        }

        internal async Task<JsonNode> ReadReplyAsync(int id, bool? refusal = null)
        {
            var reply = await replies.Reader.ReadAsync(probe.Token);
            Assert.Equal((long)id, reply.Dispatch.RequestId);
            if (refusal is { } expected) Assert.Equal(expected, reply.IsRefusal);
            Assert.Equal((byte)'\n', reply.Bytes[reply.Bytes.Length - 1]);
            var json = JsonNode.Parse(reply.Bytes.ToByteArray())!;
            Assert.Equal(id, json["id"]!.GetValue<int>());
            probe.AssertEmpty();
            return json;
        }

        internal void SetOutputBudget(long bytes) => probe.SetOutputBudget(session, bytes);
        internal Task ExpectOutputLimitAsync(long bytes) => probe.ExpectOutputLimitAsync(session, bytes);
        internal void AssertNoOrdinaryReply() => probe.AssertEmpty();
        internal void AssertNoReply() => Assert.False(replies.Reader.TryPeek(out _));

        internal Task BeforeResponseAsync(int? id, CancellationToken ct)
        {
            if (HoldResponse is { } hold) return hold(id, ct);
            if (id is not null && LoseResponse == id)
                throw new TaskCanceledException("Synthetic timeout after the source received the read.");
            if (held is null || held != id) return Task.CompletedTask;
            reached.TrySetResult();
            return release.Task.WaitAsync(ct);
        }

        internal Task<FrameForwardOutcome> ForwardAsync(MemberActionDispatch dispatch, CancellationToken? cancellation = null) =>
            table.ForwardRestrictedMemberToolAsync(session.ClientNodeId, new RelayFrame
            {
                SessionId = session.Id.Value,
                Direction = "client_to_server",
                Ciphertext = ByteString.CopyFrom(QueuedBytes(checked((int)dispatch.RequestId)))
            }, dispatch, cancellation ?? probe.Token);

        internal Task WaitForEnqueueAsync(MemberActionDispatch dispatch) =>
            probe.Restricted.WaitForEnqueueAsync(dispatch.AttemptId, probe.Token);

        internal Task CancelAsync(MemberActionDispatch dispatch, CancellationToken cancellation) =>
            table.CancelRestrictedMemberToolAsync(dispatch, cancellation);

        internal async Task SendAsync(MemberActionDispatch dispatch, CancellationToken? cancellation = null) =>
            Assert.Equal(FrameForwardOutcome.Delivered, await ForwardAsync(dispatch, cancellation));

        internal async Task ReplyAsync(int id, bool allowed)
        {
            var reply = await ReadReplyAsync(id, refusal: !allowed);
            if (!allowed) AssertEmployeeCatalogError(reply, id, -32000, "The observed tool is unavailable.");
            else
            {
                Assert.Null(reply["error"]);
                AssertRunbookResult(reply["result"]);
            }
        }

        internal async Task WhileHeldAsync(InstalledConnection source, MemberActionDispatch first,
            MemberActionDispatch second, Func<Task> act, CancellationToken? caller = null, bool stop = false)
        {
            Task<FrameForwardOutcome> waiting;
            held = checked((int)first.RequestId);
            try
            {
                await SendAsync(first);
                await reached.Task.WaitAsync(probe.Token);
                // Receipt can precede the acknowledgement transaction. Observe it
                // independently, while the HTTP response is still held.
                var rows = source.Card.Db.Set<MemberActionStart>().AsNoTracking();
                while (!await rows.AnyAsync(r => r.AttemptId == first.AttemptId && r.FinishedAt != null, probe.Token))
                    await Task.Delay(10, probe.Token);
                await AssertStartedAsync(source, first);
                waiting = ForwardAsync(second, caller);
                await probe.Restricted.WaitForEnqueueAsync(second.AttemptId, probe.Token);
                Assert.False(waiting.IsCompleted);
                await act();
                AssertReceived(source, held.Value);
                probe.AssertEmpty();
                AssertNoReply();
            }
            finally { release.TrySetResult(); }
            if (caller?.IsCancellationRequested == true)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(probe.Token));
            else
                Assert.Equal(stop ? FrameForwardOutcome.DeliveryUnknown : FrameForwardOutcome.Delivered,
                    await waiting.WaitAsync(probe.Token));
        }

        internal void AssertReceived(InstalledConnection source, params int[] ids)
        {
            // Count handler entries before parsing, decoded calls and valid fixture receipts independently.
            var decoded = source.Transport.Sent.ToArray();
            Assert.Equal(decoded.Length, source.Transport.Attempts);
            Assert.Equal(ids.Length, decoded.Count(method => method == "tools/call"));
            var bodies = Received.ToArray();
            Assert.Equal(ids, bodies.Select(body => body["id"]!.GetValue<int>()));
            foreach (var (id, body) in ids.Zip(bodies))
                Assert.True(JsonNode.DeepEquals(JsonNode.Parse(QueuedBytes(id)), body));
        }
    }

    private static async Task AssertStartedAsync(InstalledConnection source, MemberActionDispatch dispatch)
    {
        var row = await source.Card.Db.Set<MemberActionStart>().AsNoTracking()
            .SingleAsync(r => r.AttemptId == dispatch.AttemptId, source.Token);
        Assert.Equal("started", row.State);
        Assert.NotNull(row.FinishedAt);
        Assert.Equal(dispatch.PolicyRevision, row.PolicyRevision);
        Assert.Equal(dispatch.RequestId, row.RequestId);
        Assert.Equal(dispatch.Evidence.ActivationId, row.ActivationId);
        Assert.Equal(dispatch.Evidence.GrantId, row.GrantId);
        Assert.Equal(dispatch.Evidence.SessionId, row.SessionId);
        Assert.Equal(dispatch.Evidence.Worker.ExecutionId, row.ExecutionId);
        Assert.Equal(dispatch.Evidence.Worker.ActivationVersion, row.ActivationVersion);
        var privateFields = new[]
        {
            dispatch.AttemptId.ToString(), row.ReservationId.ToString(), dispatch.PolicyRevision.ToString(),
            dispatch.FrameDigest, dispatch.AdmissionDigest, dispatch.Generation.ToString(), dispatch.ReceiverId.ToString(),
            dispatch.ObserverId.ToString(), dispatch.SnapshotDigest, dispatch.SnapshotId.ToString(),
            dispatch.ObservationRevision.ToString(), row.ActivationId.ToString(), row.ActivationVersion.ToString(),
            row.ExecutionId.ToString(), row.OrganizationId.ToString(), row.GrantId, row.SessionId
        };
        foreach (var value in privateFields.Concat(privateFields.Where(v => Guid.TryParse(v, out _))
            .Select(v => Guid.Parse(v).ToString("N"))))
            Assert.All(source.Http, request => Assert.DoesNotContain(value, request, StringComparison.OrdinalIgnoreCase));
    }
}
