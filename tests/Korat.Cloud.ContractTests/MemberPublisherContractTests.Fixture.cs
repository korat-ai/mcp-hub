using System.Collections.Concurrent;
using System.Threading.Channels;
using Google.Protobuf;
using Grpc.Core;
using Korat.Cli.Commands;
using Korat.Cli.Mcp;
using Korat.Cloud.Gateways;
using Korat.Cloud.Observability;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Korat.Relay.V1;
using Microsoft.Extensions.Logging.Abstractions;
using McpServerSpec = Korat.Cli.Mcp.McpServerSpec;
using NodeGatewayService = Korat.Cloud.Gateways.NodeGatewayService;

namespace Korat.Cloud.ContractTests;

public sealed partial class MemberPublisherContractTests
{
    private sealed class Fixture : IAsyncDisposable, ISessionRouteResolver, IMemberPublisherAuthority, ISessionBridgeGateway
    {
        private static readonly NodeId Sender = new(WellKnownNodeIds.AggregatorSentinelNodeId);
        private readonly ConcurrentDictionary<string, RecordingSession> _sessions = new();
        private readonly ConcurrentDictionary<SessionId, byte> _withdrawn = new();
        private readonly SessionBridge _bridge;
        private readonly bool _serviceMode;
        private readonly Wire<GatewayToNodeMessage> _toSender = new(GatewayToNodeMessage.Parser);
        private readonly Channel<RecordingProcess> _launches = Channel.CreateUnbounded<RecordingProcess>();

        public NodeId Publisher { get; } = NodeId.New();
        public SpaceId Space { get; } = SpaceId.New();
        public McpServerId Server { get; } = McpServerId.New();
        public ConnectionId Connection { get; } = new(ConnectionId.AggregatorPrefix + Guid.NewGuid().ToString("N"));
        public McpServerSpec Spec { get; }
        public string Digest { get; }
        public Guid Epoch { get; private set; }
        public bool CurrentOnCluster { get; set; } = true;
        public bool LocalProfilePresent { get; set; } = true;
        public ManualClock PublisherClock { get; } = new();
        public ManualClock GatewayClock { get; } = new();
        public SessionRoutingTable Table { get; }
        public Wire<GatewayToNodeMessage> ToPublisher { get; } = new(GatewayToNodeMessage.Parser);
        public Wire<NodeToGatewayMessage> FromPublisher { get; } = new(NodeToGatewayMessage.Parser);
        public Wire<NodeToGatewayMessage> StopReceipts { get; } = new(NodeToGatewayMessage.Parser);
        public StopStore Stops { get; } = new();
        public PublisherWriter PublisherWriter { get; }
        public int ToSenderCount => _toSender.WrittenCount;
        public ConcurrentQueue<RecordingProcess> Processes { get; } = new();

        public ConcurrentQueue<(SessionId Session, ConnectionId Connection, SpaceId Space, McpServerId Server,
            NodeId Publisher, Guid Profile, string Digest)> AuthorityChecks { get; } = new();

        public Fixture(bool serviceMode)
        {
            _serviceMode = serviceMode;
            PublisherWriter = new(ToPublisher);
            var local = new LocalMcpServer
            {
                DisplayName = "synthetic-member-publisher",
                LaunchCommand = "unused-fixture.exe",
                LaunchArguments = "--synthetic request",
                MemberProfileId = Guid.NewGuid().ToString("N"),
                MemberServerId = Server.Value
            };
            Spec = McpServerSpec.FromLocal(local);
            Digest = McpServerDefinition.Digest("Stdio", local.LaunchCommand, local.LaunchArguments, null, null, null);
            _bridge = new SessionBridge(this, new Dictionary<string, McpServerSpec> { [Server.Value] = Spec },
                launch: spec =>
                {
                    var process = new RecordingProcess(spec);
                    Processes.Enqueue(process);
                    _launches.Writer.TryWrite(process);
                    return process;
                },
                clock: PublisherClock, readServers: () => LocalProfilePresent ? [local] : []);

            var inspector = new McpToolCallInspector(new NoopToolCallSink(), NullLogger<McpToolCallInspector>.Instance);
            Table = new SessionRoutingTable(new NullRelayBackplane(), this, inspector, session => _sessions[session],
                _ => throw new NotSupportedException("No HTTP backend in this fixture."),
                NullLogger<SessionRoutingTable>.Instance);
        }

        public async Task ConnectAsync()
        {
            await Table.RegisterAgentStreamAsync(Connection, _toSender, default);
            Epoch = await RegisterPublisherAsync(PublisherWriter);
        }

        private MemberPublisherRegistration Registration() => new(Space, this, Stops,
            session => _sessions[session], () => Task.FromResult(CurrentOnCluster), GatewayClock);

        public Task<Guid> RegisterPublisherAsync(PublisherWriter writer) =>
            Table.RegisterStreamAsync(Publisher, writer, default, Registration());

        public async Task ReplacePublisherWithLegacyAsync() =>
            Epoch = await Table.RegisterStreamAsync(Publisher, new PublisherWriter(ToPublisher), default);

        public async Task<(SessionId Session, Wire<GatewayToNodeMessage> Consumer)> OpenOwnerSessionOnAnotherConnectionAsync()
        {
            var connection = new ConnectionId(ConnectionId.AggregatorPrefix + Guid.NewGuid().ToString("N"));
            var consumer = new Wire<GatewayToNodeMessage>(GatewayToNodeMessage.Parser);
            await Table.RegisterAgentStreamAsync(connection, consumer, default);
            return (OpenSession(member: false, connection), consumer);
        }

        public SessionId OpenSession(bool member, ConnectionId? connection = null)
        {
            var session = SessionId.New();
            Assert.True(_sessions.TryAdd(session.Value, new RecordingSession()));
            Table.OpenSession(session, Sender, Publisher, Server, Space, connection ?? Connection, isMemberPublisher: member);
            return session;
        }

        public MemberPublisherInbox CreateInbox() => new(Table, Publisher, Epoch, Registration(), HandlePublisherCloseAsync,
            NullLogger<MemberPublisherInbox>.Instance, default);

        public Task<FrameForwardOutcome> SendAsync(SessionId session, ulong sequence, ByteString payload, bool member)
        {
            var frame = new RelayFrame
            {
                SessionId = session.Value,
                SequenceNumber = sequence,
                Direction = "client_to_server",
                Ciphertext = payload
            };
            return Table.ForwardFrameWithOutcomeAsync(Sender, frame, default, memberAuthorized: member);
        }

        public Task DispatchAsync(GatewayToNodeMessage message)
        {
            var identity = new LocalIdentity { NodeId = Publisher.Value };
            return _serviceMode
                ? ServiceCommand.DispatchMessageAsync(null!, _bridge, null!, identity, message, default)
                : UpCommand.DispatchMessageAsync(_bridge, identity, message, default);
        }

        public async Task DispatchOrdinaryFrameAsync(SessionId session, ulong sequence, ByteString payload)
        {
            var message = await ToPublisher.ReadAsync();
            Assert.Equal(new RelayFrame
            {
                SessionId = session.Value,
                McpServerId = Server.Value,
                SequenceNumber = sequence,
                Direction = "client_to_server",
                Ciphertext = payload
            }, message.Frame);
            await DispatchAsync(message).WaitAsync(Deadline);
        }

        public async Task<MemberOutput> ReadPublisherOutputAsync(MemberDispatchOffer first, ByteString payload, ulong sequence = 1)
        {
            var reply = await FromPublisher.ReadAsync();
            var output = Assert.IsType<MemberOutput>(reply.MemberOutput);
            Assert.Equal(new MemberOutput
            {
                LeaseId = first.OfferId,
                Frame = new RelayFrame
                {
                    SessionId = first.SessionId,
                    Direction = "server_to_client",
                    SequenceNumber = sequence,
                    Ciphertext = payload
                }
            }, output);
            return output;
        }

        public async Task RoutePublisherReplyAsync(MemberDispatchOffer first, ByteString payload)
        {
            var output = await ReadPublisherOutputAsync(first, payload);
            var before = ToSenderCount;
            Assert.False(await Table.ForwardFrameAsync(Publisher, output.Frame.Clone(), default).WaitAsync(Deadline));
            Assert.False(await ForwardOutputAsync(Guid.NewGuid(), output));
            Assert.Equal(before, ToSenderCount);

            Assert.True(await ForwardOutputAsync(Epoch, output));
            Assert.Equal(new GatewayToNodeMessage { Frame = output.Frame }, await _toSender.ReadAsync());
            Assert.False(await ForwardOutputAsync(Epoch, output));
            Assert.Equal(before + 1, ToSenderCount);
        }

        public Task<bool> ForwardOutputAsync(Guid epoch, MemberOutput output) =>
            Table.ForwardMemberOutputAsync(Publisher, epoch, output.Clone(), default).WaitAsync(Deadline);

        public Task<bool> RenewAsync(Guid epoch, MemberLeaseCheck check) =>
            Table.RenewPublisherLeaseAsync(Publisher, epoch, check.Clone(), default).WaitAsync(Deadline);

        public WriteBlock HoldConsumerWriter() => _toSender.HoldNextWrite();
        public Task<GatewayToNodeMessage> ReadConsumerAsync() => _toSender.ReadAsync();

        public async Task ExpectPublisherCloseAsync(SessionId session)
        {
            var close = (await FromPublisher.ReadAsync()).CloseSession;
            Assert.Equal(new CloseSession { SessionId = session.Value, Reason = "member-closed" }, close);
            var before = _toSender.WrittenCount;
            await HandlePublisherCloseAsync(close, default).WaitAsync(Deadline);
            await AssertClosedAsync(session);
            Assert.Equal(before + 1, _toSender.WrittenCount);
            Assert.Equal(close, (await _toSender.ReadAsync()).CloseSession);
        }

        public async Task AssertClosedAsync(SessionId session)
        {
            Assert.Equal(SessionCloseReason.Completed, Assert.Single(_sessions[session.Value].Closes));
            Assert.Null(await Table.GetRouteAsync(session, default));
        }

        private Task HandlePublisherCloseAsync(CloseSession close, CancellationToken cancellationToken) =>
            NodeGatewayService.HandleCloseSessionAsync(close, new() { NodeId = Publisher }, Table,
                id => _sessions[id], NullLogger<NodeGatewayService>.Instance, cancellationToken);

        public (ConnectionId, NodeId, Guid, ulong) LastClaim(SessionId session) => _sessions[session.Value].Claims.Last();
        public void Withdraw(SessionId session) => Assert.True(_withdrawn.TryAdd(session, 0));
        public Task<RecordingProcess> NextLaunchAsync() => _launches.Reader.ReadAsync().AsTask().WaitAsync(Deadline);

        public void AssertEffects(int launches, int writes)
        {
            Assert.Equal(launches, Processes.Count);
            Assert.Equal(writes, Processes.Sum(p => p.WriteCount));
        }

        public Task<Func<bool>?> CheckPublisherDispatchAsync(SessionId id, ConnectionId connection, SpaceId space,
            McpServerId server, NodeId publisher, Guid profileId, string definitionDigest, CancellationToken ct)
        {
            AuthorityChecks.Enqueue((id, connection, space, server, publisher, profileId, definitionDigest));
            return Task.FromResult<Func<bool>?>(_withdrawn.ContainsKey(id) ? null : () => !_withdrawn.ContainsKey(id));
        }

        public Task<SessionRouteInfo?> ResolveAsync(SessionId sessionId, CancellationToken cancellationToken) =>
            Task.FromResult<SessionRouteInfo?>(null);

        public Task SendMemberDispatchCheckAsync(MemberDispatchCheck check, CancellationToken cancellationToken) =>
            FromPublisher.WriteAsync(new() { MemberDispatchCheck = check }, cancellationToken);

        public Task SendMemberLeaseCheckAsync(MemberLeaseCheck check, CancellationToken cancellationToken) =>
            FromPublisher.WriteAsync(new() { MemberLeaseCheck = check }, cancellationToken);

        // Observe the two independent notices without assuming their order.
        public Task SendMemberPublisherStoppedAsync(MemberPublisherStopped stopped, CancellationToken cancellationToken) =>
            StopReceipts.WriteAsync(new() { MemberPublisherStopped = stopped }, cancellationToken);

        public Task SendMemberOutputAsync(MemberOutput output, Action beforeWrite, CancellationToken cancellationToken)
        {
            beforeWrite();
            return FromPublisher.WriteAsync(new() { MemberOutput = output }, cancellationToken);
        }

        public Task SendFrameAsync(string sessionId, ReadOnlyMemory<byte> ciphertext, ulong sequenceNumber,
            string direction, CancellationToken cancellationToken = default) =>
            FromPublisher.WriteAsync(new()
            {
                Frame = new()
                {
                    SessionId = sessionId,
                    Ciphertext = ByteString.CopyFrom(ciphertext.Span),
                    SequenceNumber = sequenceNumber,
                    Direction = direction
                }
            }, cancellationToken);

        public Task SendCloseSessionAsync(string sessionId, string reason, CancellationToken cancellationToken = default) =>
            FromPublisher.WriteAsync(new() { CloseSession = new() { SessionId = sessionId, Reason = reason } }, cancellationToken);

        public Task SendE2eKeyAnswerAsync(E2eKeyAnswer answer, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task SendE2eFrameAsync(string sessionId, ReadOnlyMemory<byte> wirePayload, ulong sequenceNumber,
            string direction, FrameMetadata meta, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async ValueTask DisposeAsync()
        {
            await _bridge.DisposeAsync();
            await Table.DisposeAsync();
        }
    }

    private sealed class Wire<T>(MessageParser<T> parser) : IServerStreamWriter<T> where T : class, IMessage<T>
    {
        private readonly Channel<byte[]> _messages = Channel.CreateUnbounded<byte[]>();
        private int _writtenCount;
        private WriteBlock? _nextWrite;
        public int WrittenCount => Volatile.Read(ref _writtenCount);
        public WriteOptions? WriteOptions { get; set; }

        public WriteBlock HoldNextWrite()
        {
            var block = new WriteBlock();
            Assert.Null(Interlocked.CompareExchange(ref _nextWrite, block, null));
            return block;
        }

        public Task WriteAsync(T message) => WriteAsync(message, default);

        public async Task WriteAsync(T message, CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _nextWrite, null) is { } block)
                await block.WaitForReleaseAsync(cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _writtenCount);
            Assert.True(_messages.Writer.TryWrite(message.ToByteArray()));
        }

        public async Task<T> ReadAsync()
        {
            using var timeout = new CancellationTokenSource(Deadline);
            return parser.ParseFrom(await _messages.Reader.ReadAsync(timeout.Token));
        }
    }

    private sealed class WriteBlock : IDisposable
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task.WaitAsync(Deadline);

        public Task WaitForReleaseAsync(CancellationToken cancellationToken)
        {
            _entered.TrySetResult();
            return _release.Task.WaitAsync(cancellationToken);
        }

        public void Dispose() => _release.TrySetResult();
    }

    private sealed class RecordingProcess(McpServerSpec spec) : IMcpServerProcess
    {
        private readonly Channel<byte[]> _output = Channel.CreateUnbounded<byte[]>();
        private readonly Channel<ByteString> _input = Channel.CreateUnbounded<ByteString>();
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _writeCount;
        public McpServerSpec Spec { get; } = spec;
        public int WriteCount => Volatile.Read(ref _writeCount);
        public Task Disposed => _disposed.Task;
        public ChannelReader<byte[]> StdoutChunks => _output.Reader;

        public Task<ByteString> NextInputAsync() => _input.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        public void Emit(ByteString bytes) => Assert.True(_output.Writer.TryWrite(bytes.ToByteArray()));
        public void CompleteOutput() => Assert.True(_output.Writer.TryComplete());

        public Task WriteStdinAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _writeCount);
            return _input.Writer.WriteAsync(ByteString.CopyFrom(bytes.Span), cancellationToken).AsTask();
        }

        public ValueTask DisposeAsync()
        {
            _output.Writer.TryComplete();
            _input.Writer.TryComplete();
            _disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingSession : IPublisherSessionGrain, ISessionGrain
    {
        private readonly HashSet<ulong> _sequences = [];
        public ConcurrentQueue<(ConnectionId, NodeId, Guid, ulong)> Claims { get; } = new();

        public Task MarkEncryptedAsync() => throw new NotSupportedException();

        public Task<bool> ClaimPublisherFrameAsync(ConnectionId connection, NodeId publisher, Guid epoch, ulong sequence)
        {
            Claims.Enqueue((connection, publisher, epoch, sequence));
            lock (_sequences)
                return Task.FromResult(_sequences.Add(sequence));
        }

        public Task<bool> HasPublisherClaimAsync(ConnectionId connection, NodeId publisher, Guid epoch) =>
            Task.FromResult(Closes.IsEmpty && Claims.Any(claim =>
                claim.Item1 == connection && claim.Item2 == publisher && claim.Item3 == epoch));

        public Task<bool?> IsMemberPublisherAsync(ConnectionId connection, NodeId publisher) => throw new NotSupportedException();

        public Task<RelaySession> OpenAsync(GrantId grantId, ConsumerId agentClientId, McpServerId mcpServerId,
            NodeId clientNodeId, NodeId publisherNodeId, GatewayId homeGatewayId, SpaceId spaceId,
            ConnectionId agentConnectionId = default) => throw new NotSupportedException();

        public Task RecordBytesAsync(long clientToServer, long serverToClient) => Task.CompletedTask;
        public ConcurrentQueue<SessionCloseReason> Closes { get; } = new();
        public Task CloseAsync(SessionCloseReason reason)
        {
            Closes.Enqueue(reason);
            return Task.CompletedTask;
        }
        public Task RevokeAsync() => throw new NotSupportedException();
        public Task<RelaySession> GetAsync() => throw new NotSupportedException();
    }

    private sealed class NoopToolCallSink : IMcpToolCallSink
    {
        public void Record(in ToolCallEvent toolCall) { }
    }
}
