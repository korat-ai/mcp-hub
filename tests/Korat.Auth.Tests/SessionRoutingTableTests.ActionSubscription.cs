using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Grpc.Core;
using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Http;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.GrainInterfaces;
using Korat.Relay.V1;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.Core;

namespace Korat.Auth.Tests;

public partial class SessionRoutingTableTests
{
    [Fact]
    public void ActionSubscriptionRequiresCanonicalCompletePacket()
    {
        var original = ActionPacket();
        var bytes = original.Encode();
        var dispatch = original.Reply.Dispatch;
        var receiver = dispatch.ReceiverId;
        var decoded = Assert.IsType<MemberReplyPacket>(MemberReplyPacket.TryDecode(bytes, receiver));
        Assert.Equal(original.TransferId, decoded.TransferId);
        Assert.Equal(original.SourceReservationId, decoded.SourceReservationId);
        Assert.Equal(original.PublicationId, decoded.PublicationId);
        Assert.Equal(dispatch, decoded.Reply.Dispatch);
        Assert.Equal(original.Reply.Bytes, decoded.Reply.Bytes);
        Assert.Equal(original.Reply.Digest(), decoded.Reply.Digest());
        Assert.Equal(nameof(MemberReplyPacket), decoded.ToString());

        Assert.Null(MemberReplyPacket.TryDecode(null, receiver));
        Assert.Null(MemberReplyPacket.TryDecode(bytes, Guid.NewGuid()));
        Assert.Null(MemberReplyPacket.TryDecode(bytes[..^1], receiver));
        Assert.Null(MemberReplyPacket.TryDecode([.. bytes, (byte)'\n'], receiver));
        Assert.Null(MemberReplyPacket.TryDecode([.. bytes[..2], 2, .. bytes[3..]], receiver));
        Assert.Null(MemberReplyPacket.TryDecode([.. bytes, .. new byte[1024 * 1024]], receiver));
        Assert.Throws<InvalidOperationException>(() =>
            (original with { Reply = MemberActionReply.Refused(dispatch) }).Encode());

        var duplicateResult = HttpMcpMessage.Parse("""{"jsonrpc":"2.0","id":17,"result":{"n":1,"n":2}}""");
        var ambiguous = Assert.IsType<MemberActionReply>(MemberActionReply.Bind(dispatch, duplicateResult));
        Assert.Throws<InvalidOperationException>(() => (original with { Reply = ambiguous }).Encode());

        var first = $"\"TransferId\":\"{original.TransferId}\"";
        var second = $"\"SourceReservationId\":\"{original.SourceReservationId}\"";
        Reject(first, $"{first},{first}");
        Reject($"{first},{second}", $"{second},{first}");
        Reject($"{first},", "");
        Reject(first, $"{first},\"Extra\":null");
        Reject(original.TransferId.ToString(), original.SourceReservationId.ToString());
        Reject(original.TransferId.ToString(), original.PublicationId.ToString());
        Reject(original.TransferId.ToString(), dispatch.AttemptId.ToString());
        Reject(dispatch.Generation.ToString(), Guid.NewGuid().ToString());
        Reject(dispatch.Evidence.Worker.ActivationVersion.ToString(), Guid.NewGuid().ToString());
        Reject("release-guide", "other-guide");
        Reject("\"id\":17", "\"id\":17,\"id\":17");
        Reject("\"id\":17", "\"id\":18");

        void Reject(string before, string after)
        {
            var text = Encoding.UTF8.GetString(bytes);
            Assert.Contains(before, text);
            Assert.Null(MemberReplyPacket.TryDecode(Encoding.UTF8.GetBytes(text.Replace(before, after)), receiver));
        }
    }

    [Fact]
    public async Task ActionSubscriptionPublishesOnceAndPropagatesUncertainty()
    {
        var packet = ActionPacket();
        var calls = 0;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nats = ActionStub<INatsConnection>((method, args) =>
        {
            Assert.Equal(nameof(INatsConnection.PublishAsync), method.Name);
            Assert.Equal(NatsSubjects.MemberReply(packet.Reply.Dispatch.ReceiverId), args![0]);
            Assert.Equal(packet.Encode(), Assert.IsType<byte[]>(args[1]));
            Interlocked.Increment(ref calls);
            return new ValueTask(completion.Task);
        });
        var publish = new NatsRelayBackplane(nats, NullLogger<NatsRelayBackplane>.Instance)
            .PrepareReplyPublication(packet, default);
        Assert.Equal(0, calls);
        var pending = publish();
        Assert.Equal(1, calls);
        Assert.False(pending.IsCompleted);
        completion.SetException(new IOException());
        await Assert.ThrowsAsync<IOException>(() => pending.WaitAsync(Deadline));
        await Assert.ThrowsAsync<InvalidOperationException>(publish);
        Assert.Equal(1, calls);
    }

    [SkippableFact]
    public Task ActionSubscriptionReadinessRequiresOriginalBoundReceiver() =>
        NatsRecipientIntegrationTests.WithBrokerAsync(async url =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = deadline.Token;
            var options = NatsUrl.ToOpts(url, "reply-source") with { RetryOnInitialConnect = false, MaxReconnectRetry = 0 };
            await using var source = new NatsConnection(options);
            await using var sink = new NatsConnection(options with { Name = "reply-sink" });
            await using var services = new ServiceCollection().BuildServiceProvider();
            await using var table = ActionTable(sink, services);
            var sender = new NatsRelayBackplane(source, NullLogger<NatsRelayBackplane>.Instance);
            var original = ActionPacket();
            var d = original.Reply.Dispatch;
            var address = new ConnectionId(d.Evidence.ConnectionId);
            var reservation = ActionReceiver(d, _ => Task.CompletedTask);
            var registration = table.BeginMemberStreamRegistration(address, new ReplyOnlyWriter(), ct, reservation);
            await registration.Registered.WaitAsync(ct);
            Assert.False(await sender.CheckReplyReceiverAsync(original, ct));
            Assert.True(registration.TryBindBackend(d.Evidence.SessionId));
            Assert.True(await sender.CheckReplyReceiverAsync(original, ct));
            Assert.False(await sender.CheckReplyReceiverAsync(ActionPacket(d with
            {
                Evidence = d.Evidence with { ConnectionId = ActionPacket().Reply.Dispatch.Evidence.ConnectionId }
            }), ct));

            var next = ActionPacket(d with { ReceiverId = Guid.NewGuid() });
            var replacement = table.BeginMemberStreamRegistration(address, new ReplyOnlyWriter(), ct,
                ActionReceiver(next.Reply.Dispatch, _ => Task.CompletedTask));
            await replacement.Registered.WaitAsync(ct);
            await registration.Cleanup.WaitAsync(ct);
            Assert.True(replacement.TryBindBackend(d.Evidence.SessionId));
            Assert.False(await sender.CheckReplyReceiverAsync(original, ct));
            Assert.True(await sender.CheckReplyReceiverAsync(next, ct));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActionSubscriptionRecoversAfterReadinessReplyFailure(bool replyCanceled)
    {
        var dispatch = ActionPacket().Reply.Dispatch;
        var evidence = dispatch.Evidence;
        var subject = NatsSubjects.MemberReplyReady(dispatch.ReceiverId);
        var data = Channel.CreateUnbounded<NatsMsg<byte[]>>();
        var readiness = Channel.CreateUnbounded<NatsMsg<byte[]>>();
        var first = MakeProbe();
        var second = MakeProbe();
        var third = MakeProbe();
        var replies = new List<(string Subject, byte[] Receipt)>();
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposals = 0;
        var nats = ActionStub<INatsConnection>((method, args) => method.Name switch
        {
            "get_Opts" => NatsOpts.Default,
            nameof(INatsConnection.PingAsync) => ValueTask.FromResult(TimeSpan.Zero),
            nameof(INatsConnection.SubscribeCoreAsync) => Subscribe((string)args![0]!, Assert.IsType<NatsSubOpts>(args[3])),
            nameof(INatsConnection.PublishAsync) => Respond((string)args![0]!, (byte[])args[1]!, (CancellationToken)args[^1]!),
            _ => throw new NotSupportedException(method.Name)
        });
        var backplane = new NatsRelayBackplane(nats, NullLogger<NatsRelayBackplane>.Instance);
        var subscription = await backplane.SubscribeRepliesAsync(dispatch.ReceiverId, new(evidence.ConnectionId),
            session => session == evidence.SessionId, (_, _, _) => throw new NotSupportedException(), default);
        try
        {
            Push(first, "reply.first");
            Push(second, "reply.second");
            await received.Task.WaitAsync(Deadline);
            Push(third, "reply.third");
            await closing.Task.WaitAsync(Deadline);
        }
        finally { await subscription.DisposeAsync().AsTask().WaitAsync(Deadline); }
        Assert.Equal(2, disposals);
        Assert.Collection(replies,
            reply => { Assert.Equal("reply.first", reply.Subject); Assert.Equal(SHA256.HashData(first), reply.Receipt); },
            reply => { Assert.Equal("reply.second", reply.Subject); Assert.Equal(SHA256.HashData(second), reply.Receipt); },
            reply => { Assert.Equal("reply.third", reply.Subject); Assert.Equal(SHA256.HashData(third), reply.Receipt); });

        byte[] MakeProbe() => JsonSerializer.SerializeToUtf8Bytes(new
        {
            Nonce = Guid.NewGuid(),
            dispatch.ReceiverId,
            evidence.SessionId,
            ConnectionHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(evidence.ConnectionId)))
        });

        void Push(byte[] bytes, string replyTo) => Assert.True(readiness.Writer.TryWrite(new NatsMsg<byte[]>
        {
            Subject = subject,
            ReplyTo = replyTo,
            Connection = nats,
            Data = bytes
        }));

        ValueTask Respond(string replyTo, byte[] receipt, CancellationToken token)
        {
            replies.Add((replyTo, receipt));
            if (replies.Count == 1) return replyCanceled
                ? ValueTask.FromCanceled(new CancellationToken(canceled: true))
                : ValueTask.FromException(new IOException());
            if (replies.Count == 2)
            {
                received.SetResult();
                return ValueTask.CompletedTask;
            }
            closing.SetResult();
            return new ValueTask(Task.Delay(Timeout.InfiniteTimeSpan, token));
        }

        ValueTask<INatsSub<byte[]>> Subscribe(string inboxSubject, NatsSubOpts opts)
        {
            Assert.Contains(inboxSubject, new[] { subject, NatsSubjects.MemberReply(dispatch.ReceiverId) });
            Assert.Equal(16, opts.ChannelOpts?.Capacity);
            Assert.Equal(BoundedChannelFullMode.DropWrite, opts.ChannelOpts?.FullMode);
            var channel = inboxSubject == subject ? readiness : data;
            return ValueTask.FromResult(ActionStub<INatsSub<byte[]>>((method, _) =>
            {
                if (method.Name == "get_Msgs") return channel.Reader;
                if (method.Name != nameof(IAsyncDisposable.DisposeAsync)) throw new NotSupportedException(method.Name);
                Interlocked.Increment(ref disposals);
                channel.Writer.Complete();
                return ValueTask.CompletedTask;
            }));
        }
    }

    [Fact]
    public async Task ActionSubscriptionLateSetupWaitsForBothInboxes()
    {
        var packet = ActionPacket();
        var d = packet.Reply.Dispatch;
        var connection = new ConnectionId(d.Evidence.ConnectionId);
        var normal = NatsSubjects.Conn(connection);
        var data = NatsSubjects.MemberReply(d.ReceiverId);
        var ready = NatsSubjects.MemberReplyReady(d.ReceiverId);
        var setupEntered = Signal();
        var allowSetup = Signal();
        var ordinaryClosing = Signal();
        var typedClosing = Signal();
        var allowOrdinary = Signal();
        var allowTyped = Signal();
        var confirmations = 0;
        var disposals = 0;
        var nats = ActionStub<INatsConnection>((method, args) => method.Name switch
        {
            "get_Opts" => NatsOpts.Default with { CommandTimeout = TimeSpan.FromSeconds(20) },
            nameof(INatsConnection.PingAsync) => ValueTask.FromResult(TimeSpan.Zero),
            nameof(INatsConnection.SubscribeCoreAsync) => SubscribeAsync((string)args![0]!),
            _ => throw new NotSupportedException(method.Name)
        });
        await using var services = new ServiceCollection().BuildServiceProvider();
        await using var table = ActionTable(nats, services);
        var registration = table.BeginMemberStreamRegistration(connection, new ReplyOnlyWriter(), default,
            ActionReceiver(d, _ => { Interlocked.Increment(ref confirmations); return Task.CompletedTask; }));
        try
        {
            await setupEntered.Task.WaitAsync(Deadline);
            registration.Close();
            Assert.False(registration.Cleanup.IsCompleted);
            allowSetup.SetResult();
            await Task.WhenAll(ordinaryClosing.Task, typedClosing.Task).WaitAsync(Deadline);
            Assert.False(registration.Cleanup.IsCompleted);
            Assert.Equal(0, Volatile.Read(ref confirmations));
            allowOrdinary.SetResult();
            Assert.False(registration.Cleanup.IsCompleted);
            allowTyped.SetResult();
            await registration.Cleanup.WaitAsync(Deadline);
            Assert.Equal(3, Volatile.Read(ref disposals));
            Assert.Equal(1, Volatile.Read(ref confirmations));
        }
        finally
        {
            allowSetup.TrySetResult();
            allowOrdinary.TrySetResult();
            allowTyped.TrySetResult();
        }

        static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        async ValueTask<INatsSub<byte[]>> SubscribeAsync(string subject)
        {
            Assert.Contains(subject, new[] { normal, data, ready });
            if (subject == ready)
            {
                setupEntered.SetResult();
                await allowSetup.Task.WaitAsync(Deadline);
            }
            var queue = Channel.CreateUnbounded<NatsMsg<byte[]>>();
            return ActionStub<INatsSub<byte[]>>((method, _) => method.Name switch
            {
                "get_Msgs" => queue.Reader,
                nameof(IAsyncDisposable.DisposeAsync) => DisposeAsync(),
                _ => throw new NotSupportedException(method.Name)
            });

            async ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref disposals);
                if (subject == normal)
                {
                    ordinaryClosing.SetResult();
                    await allowOrdinary.Task.WaitAsync(Deadline);
                }
                if (subject == data)
                {
                    typedClosing.SetResult();
                    await allowTyped.Task.WaitAsync(Deadline);
                }
                queue.Writer.Complete();
            }
        }
    }

    [Fact]
    public async Task ActionSubscriptionDrainsOnlyExactBufferedPacketsWithLiveDeadline()
    {
        var first = ActionPacket();
        var d = first.Reply.Dispatch;
        var second = ActionPacket(d with { AttemptId = Guid.NewGuid() });
        var data = Channel.CreateUnbounded<NatsMsg<byte[]>>();
        var readiness = Channel.CreateUnbounded<NatsMsg<byte[]>>();
        var nats = ActionStub<INatsConnection>((method, args) => method.Name switch
        {
            "get_Opts" => NatsOpts.Default,
            nameof(INatsConnection.PingAsync) => ValueTask.FromResult(TimeSpan.Zero),
            nameof(INatsConnection.SubscribeCoreAsync) => Subscribe((string)args![0]!),
            _ => throw new NotSupportedException(method.Name)
        });
        var backplane = new NatsRelayBackplane(nats, NullLogger<NatsRelayBackplane>.Instance);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new List<MemberReplyPacket>();
        var subscription = await backplane.SubscribeRepliesAsync(d.ReceiverId, new(d.Evidence.ConnectionId),
            _ => true, async (packet, closing, token) =>
            {
                if (closing)
                {
                    Assert.True(token.CanBeCanceled);
                    Assert.False(token.IsCancellationRequested);
                    observed.Add(packet);
                    return;
                }
                Assert.Equal(first.TransferId, packet.TransferId);
                entered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }, default);
        try
        {
            Push(first.Encode());
            await entered.Task.WaitAsync(Deadline);
            Push([0, 1]);
            Push(ActionPacket(d with { ReceiverId = Guid.NewGuid() }).Encode());
            Push(ActionPacket().Encode());
            Push(second.Encode());
        }
        finally { await subscription.DisposeAsync().AsTask().WaitAsync(Deadline); }
        Assert.Equal(second.Encode(), Assert.Single(observed).Encode());

        void Push(byte[] bytes) => Assert.True(data.Writer.TryWrite(new NatsMsg<byte[]> { Data = bytes }));

        ValueTask<INatsSub<byte[]>> Subscribe(string subject)
        {
            var channel = subject == NatsSubjects.MemberReply(d.ReceiverId) ? data : readiness;
            return ValueTask.FromResult(ActionStub<INatsSub<byte[]>>((method, _) =>
            {
                if (method.Name == "get_Msgs") return channel.Reader;
                if (method.Name != nameof(IAsyncDisposable.DisposeAsync)) throw new NotSupportedException(method.Name);
                channel.Writer.Complete();
                return ValueTask.CompletedTask;
            }));
        }
    }

    private static MemberReplyPacket ActionPacket(MemberActionDispatch? dispatch = null)
    {
        dispatch ??= new MemberActionDispatch(new(McpServerId.New().Value, SessionId.New().Value,
            SpaceMcpConsumerIdentity.SyntheticConnectionId(Convert.ToHexString(Guid.NewGuid().ToByteArray())).Value,
            ConsumerId.New().Value, Guid.NewGuid(), GrantId.New().Value, "get_runbook",
            new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid())),
            Guid.NewGuid(), 17, DateTimeOffset.UtcNow.AddMinutes(1), new string('A', 64), new string('B', 64),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            new string('C', 64));
        var response = HttpMcpMessage.Parse("""{"jsonrpc":"2.0","id":17,"result":{"title":"release-guide"}}""");
        return new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), MemberActionReply.Bind(dispatch, response)!);
    }

    private static SessionRoutingTable ActionTable(INatsConnection connection, IServiceProvider services) =>
        new(new NatsRelayBackplane(connection, NullLogger<NatsRelayBackplane>.Instance), new UnusedRouteResolver(),
            NoopInspector(), _ => throw new NotSupportedException(), _ => throw new NotSupportedException(),
            NullLogger<SessionRoutingTable>.Instance, new MemberTransferStore(null!),
            services.GetRequiredService<IServiceScopeFactory>());

    private static MemberReceiverReservation ActionReceiver(MemberActionDispatch dispatch,
        Func<CancellationToken, Task> confirm) => MemberFrameReceiver((_, _) => Task.FromResult(true), confirm) with
    {
        TransferTarget = new(dispatch.Evidence.ConnectionId[ConnectionId.AggregatorPrefix.Length..], dispatch.ReceiverId)
    };

    private sealed class ReplyOnlyWriter : IAsyncStreamWriter<GatewayToNodeMessage>, IMemberActionReplyWriter
    {
        public WriteOptions? WriteOptions { get; set; }
        public Task WriteAsync(GatewayToNodeMessage message) => throw new NotSupportedException();
        public Task<bool> WriteReplyAsync(MemberActionReply reply) => throw new NotSupportedException();
    }

    private static T ActionStub<T>(Func<MethodInfo, object?[]?, object?> handle) where T : class
    {
        var stub = DispatchProxy.Create<T, SpaceMcpTelemetryTests.InterfaceStub>();
        ((SpaceMcpTelemetryTests.InterfaceStub)(object)stub).Handler = handle;
        return stub;
    }
}
