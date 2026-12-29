using System.Threading.Channels;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Korat.Cli.Auth;
using Korat.Cli.Commands;
using Korat.Cli.Mcp;
using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.Protocol;
using Korat.Relay.V1;

namespace Korat.Cli.Gateway;

/// <summary>Thrown when the gateway stream ends unexpectedly or returns an unexpected message.</summary>
public sealed class GatewayDisconnectedException : Exception
{
    public GatewayDisconnectedException(string message) : base(message) { }
    public GatewayDisconnectedException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// The gateway answered the hello with a denial. It also denies a good token while it cannot
/// check it, for example when the sign-in provider is down, so on its own this is not final.
/// </summary>
public sealed class GatewayRefusedException(string reason) : Exception(
    $"The gateway refused this runtime: {reason.TrimEnd('.')}. Run `korat login` if this continues.")
{
    public string Reason { get; } = reason;
}

/// <summary>How long the CLI waits before it treats the gateway as gone and reconnects.</summary>
/// <param name="Hello">Connecting and exchanging hellos.</param>
/// <param name="Heartbeat">
///   One heartbeat, from sending to ack. The ack queues behind every frame already on its way to
///   this runtime, so a tight limit would cut off a busy session on a slow link.
/// </param>
/// <param name="PingDelay">Silence on the connection before an HTTP/2 ping.</param>
/// <param name="PingTimeout">Silence after that ping before the connection is dropped.</param>
internal sealed record GatewayTimeouts(TimeSpan Hello, TimeSpan Heartbeat, TimeSpan PingDelay, TimeSpan PingTimeout)
{
    public static readonly GatewayTimeouts Default = new(
        Hello: TimeSpan.FromSeconds(30),
        // The cloud shows a runtime as offline after the same silence, so by then waiting
        // longer keeps nothing alive.
        Heartbeat: NodePresenceRules.StaleThreshold,
        PingDelay: TimeSpan.FromSeconds(30),
        PingTimeout: TimeSpan.FromSeconds(15));
}

/// <summary>
/// Long-lived gRPC stream to the cloud gateway with multiplexed read demux.
///
/// Owns a single background reader task that pulls messages off the response stream
/// and routes them to one of three channels:
///   - HeartbeatAcks → consumed by the heartbeat liveness check.
///   - SignInRenewed → consumed by <see cref="RenewSignInAsync"/>.
///   - Everything else (Frame, SessionOpened, AccessPending/Denied, …) → exposed
///     via <see cref="IncomingMessages"/> for the consumer (UpCommand / ConnectCommand).
///
/// Without demultiplexing, the heartbeat code path would race the frame-handling code
/// path on `MoveNext()` and one would steal the other's message.
/// </summary>
internal sealed class NodeGatewayConnection : IAsyncDisposable, Korat.Cli.Mcp.Aggregation.IGatewayConnection, Korat.Cli.Mcp.ISessionBridgeGateway
{
    private readonly GrpcChannel _channel;
    private readonly AsyncDuplexStreamingCall<NodeToGatewayMessage, GatewayToNodeMessage> _call;
    private readonly LocalIdentity _identity;
    private readonly string _displayName;
    private readonly GatewayTimeouts _timeouts;

    // The cloud relays payloads up to this policy limit. gRPC's own default is 4 MB, and one
    // message above it fails the whole stream, so leave room for the envelope as well.
    private const int MaxMessageBytes = (int)Korat.Domain.Entities.PayloadLimitPolicy.DefaultPerMessageBytes + 64 * 1024;

    private readonly Channel<GatewayToNodeMessage> _heartbeatAcks =
        Channel.CreateUnbounded<GatewayToNodeMessage>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Channel<GatewayToNodeMessage> _renewals =
        Channel.CreateUnbounded<GatewayToNodeMessage>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Channel<GatewayToNodeMessage> _incoming =
        Channel.CreateUnbounded<GatewayToNodeMessage>(new UnboundedChannelOptions { SingleReader = true });

    // gRPC request streams are not safe for concurrent writes. Serialize Send* calls.
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private readonly CancellationTokenSource _readLoopCts = new();
    private readonly Task _readLoopTask;
    private volatile bool _disposed;

    private NodeGatewayConnection(
        GrpcChannel channel,
        AsyncDuplexStreamingCall<NodeToGatewayMessage, GatewayToNodeMessage> call,
        LocalIdentity identity,
        string displayName,
        GatewayHello gatewayHello,
        GatewayTimeouts timeouts)
    {
        _channel = channel;
        _call = call;
        _identity = identity;
        _displayName = displayName;
        GatewayHello = gatewayHello;
        _timeouts = timeouts;

        _readLoopTask = Task.Run(ReadLoopAsync);
    }

    public GatewayHello GatewayHello { get; }
    public CancellationToken Disconnected => _readLoopCts.Token;
    public bool MemberDispatchEnabled { get; private init; }

    /// <summary>
    /// The gateway ended the stream because the credential that opened it was revoked or expired.
    /// </summary>
    public bool CredentialRejected { get; private set; }

    internal static bool SupportsMemberDispatch(LocalIdentity identity, string nodeKind)
        => nodeKind == "publisher" && identity.McpServers.Any(s =>
            s.MemberProfileId is not null && McpServerSpec.FromLocal(s).IsProvisioned(identity.McpServers));

    /// <summary>Stream of every non-HeartbeatAck message the cloud sends us.</summary>
    public ChannelReader<GatewayToNodeMessage> IncomingMessages => _incoming.Reader;

    public static async Task<NodeGatewayConnection> ConnectAsync(
        LocalIdentity identity,
        string displayName,
        CancellationToken cancellationToken = default,
        CliCredentials? cliCredentials = null,
        string? nodeIdOverride = null,
        string nodeKind = "publisher",
        string? agentIdHint = null,
        GatewayTimeouts? timeouts = null)
    {
        timeouts ??= GatewayTimeouts.Default;
        // A token must reach only the hub that it was issued for.
        if (cliCredentials is not null && !CloudOrigin.Same(cliCredentials.CloudUrl, identity.CloudUrl))
            throw new InvalidOperationException(
                $"this machine is signed in to {cliCredentials.CloudUrl}, but config.json names {identity.CloudUrl}. " +
                $"Run `korat login --cloud {identity.CloudUrl}` to use that hub.");
        // 006-cli-stdio-bridge: gRPC needs the HTTP/2-only port, which is separate
        // from the REST port in the dev cloud. Fall back to CloudUrl when GrpcUrl
        // is unset for backwards compatibility with pre-006 configs.
        var grpcUrl = string.IsNullOrWhiteSpace(identity.CloudGrpcUrl)
            ? identity.CloudUrl
            : identity.CloudGrpcUrl;
        var channel = GrpcChannel.ForAddress(grpcUrl, new GrpcChannelOptions
        {
            MaxReceiveMessageSize = MaxMessageBytes,
            MaxSendMessageSize = MaxMessageBytes,
            HttpHandler = new SocketsHttpHandler
            {
                EnableMultipleHttp2Connections = true,
                // A laptop that slept or a NAT that forgot the connection leaves a socket that
                // looks open. Pings end it, and the reconnect loop takes over.
                KeepAlivePingDelay = timeouts.PingDelay,
                KeepAlivePingTimeout = timeouts.PingTimeout,
            },
            DisposeHttpClient = true,
        });
        var client = new NodeGatewayService.NodeGatewayServiceClient(channel);

        // SP4: pass CliCredentials as call-level gRPC metadata (Authorization: Bearer)
        // so the server's Bearer branch in HandleHelloAsync authenticates the stream.
        // The per-node NodeAuthToken HMAC is not used from the CLI — the server skips
        // the HMAC check when BearerUserId is resolved. When no CliCredentials are
        // provided (e.g. UpCommand before first login), the HMAC is empty and the
        // server falls back to its own owner-token path if configured.
        CallOptions callOptions;
        if (cliCredentials is not null)
        {
            var headers = new Metadata
            {
                { "authorization", $"Bearer {cliCredentials.AccessToken}" }
            };
            callOptions = new CallOptions(headers: headers, cancellationToken: cancellationToken);
        }
        else
        {
            callOptions = new CallOptions(cancellationToken: cancellationToken);
        }

        // nodeAuthToken is always empty from the CLI — authentication goes through
        // Bearer (CliCredentials) and the server's own fallback if needed.
        var nodeAuthToken = string.Empty;

        // 017: agent connections override the NodeId so their stream is keyed
        // under a different routing-table entry than the publisher stream.
        // nodeKind is forwarded in NodeHello.NodeKind so the cloud can persist
        // the role (Publisher vs Agent) on the Node entity.
        var effectiveNodeId = nodeIdOverride ?? identity.NodeId;

        var call = client.Connect(callOptions);

        // 029: advertise "inference" capability when this node has at least one
        // inference point registered. The cloud checks HasCapabilityAsync("inference")
        // in InferenceDispatcher before dispatching any InferenceRequest.
        var hello = new NodeHello
        {
            SpaceId = identity.SpaceId,
            NodeId = effectiveNodeId,
            DisplayName = displayName,
            NodeAuthToken = nodeAuthToken,
            NodeKind = nodeKind,
            CliVersion = Korat.Cli.Util.CliVersion.Bare(),
            // Node host metadata (additive, node-visibility-doctor design 2026-07-02): lets the
            // cloud/console answer "where is this node running" — see HostMetadata for details.
            Hostname = Korat.Cli.Util.HostMetadata.Hostname,
            Os = Korat.Cli.Util.HostMetadata.Os,
            Arch = Korat.Cli.Util.HostMetadata.Arch,
            // PR-5 (agent-id-identity, additive): set ONLY by an "agent" node_kind
            // connection that knows its hosted agent's stable cloud AgentId (threaded from
            // ConnectCommand.ResolveOrCreateAgent's resolved/recorded identity). Empty for
            // publisher connections and for a mixed-version rollout (agentIdHint null) — the
            // cloud treats an empty agent_id as "cannot stamp attribution", never as an error.
        };
        if (identity.InferencePoints.Count > 0)
            hello.Capabilities.Add("inference");
        // 031: advertise E2E capability on all connections (publisher + agent).
        hello.Capabilities.Add("e2e-v1");
        var members = nodeIdOverride is null && SupportsMemberDispatch(identity, nodeKind);
        if (members)
            hello.Capabilities.Add(MemberDispatchProtocol.Capability);

        try
        {
            var gatewayHello = await ExchangeHelloAsync(call, hello, cancellationToken)
                .WaitAsync(timeouts.Hello, cancellationToken);
            return new NodeGatewayConnection(channel, call, identity, displayName, gatewayHello, timeouts)
            {
                MemberDispatchEnabled = members
            };
        }
        catch (Exception ex)
        {
            // Disposing the call also ends an exchange that is still waiting.
            call.Dispose();
            channel.Dispose();
            if (ex is TimeoutException)
                throw new GatewayDisconnectedException(
                    $"The gateway at {grpcUrl} did not answer within {timeouts.Hello.TotalSeconds:F0}s.", ex);
            throw;
        }
    }

    private static async Task<GatewayHello> ExchangeHelloAsync(
        AsyncDuplexStreamingCall<NodeToGatewayMessage, GatewayToNodeMessage> call,
        NodeHello hello,
        CancellationToken cancellationToken)
    {
        await call.RequestStream.WriteAsync(new NodeToGatewayMessage { Hello = hello });

        if (!await call.ResponseStream.MoveNext(cancellationToken))
            throw new InvalidOperationException("Cloud closed stream before GatewayHello.");

        if (call.ResponseStream.Current.PayloadCase == GatewayToNodeMessage.PayloadOneofCase.AccessDenied)
            throw new GatewayRefusedException(call.ResponseStream.Current.AccessDenied.Reason);

        if (call.ResponseStream.Current.PayloadCase != GatewayToNodeMessage.PayloadOneofCase.Hello)
            throw new InvalidOperationException($"Expected GatewayHello, got {call.ResponseStream.Current.PayloadCase}.");

        return call.ResponseStream.Current.Hello;
    }

    /// <summary>
    /// Sends a heartbeat and waits for the gateway's ack. Throws
    /// <see cref="GatewayDisconnectedException"/> when the stream dies first, or when no ack
    /// arrives within <see cref="GatewayTimeouts.Heartbeat"/>.
    /// </summary>
    public Task SendHeartbeatAsync(CancellationToken cancellationToken = default) =>
        AskAsync(new NodeToGatewayMessage
        {
            Heartbeat = new Heartbeat
            {
                NodeId = _identity.NodeId,
                SentAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }
        }, _heartbeatAcks, "heartbeat", cancellationToken);

    /// <summary>
    /// Hands the gateway a new token of the sign-in provider for this stream. False when the gateway
    /// could not verify it. Fails like <see cref="SendHeartbeatAsync"/>. When only the answer is
    /// missing, <see cref="Disconnected"/> is not cancelled, and the caller may ask again.
    /// </summary>
    public async Task<bool> RenewSignInAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid().ToString("N");
        var answer = await AskAsync(
            new NodeToGatewayMessage { RenewSignIn = new RenewSignIn { AccessToken = accessToken, RequestId = id } },
            _renewals, "sign-in renewal", cancellationToken, message => message.SignInRenewed.RequestId == id,
            RenewalLimit);
        return answer.SignInRenewed.Accepted;
    }

    /// <summary>
    /// The hub answers within 10 seconds. Asking again costs little, and waiting longer would leave too
    /// little time for it before the sign-in expires.
    /// </summary>
    private static readonly TimeSpan RenewalLimit = TimeSpan.FromSeconds(20);

    /// <param name="answersThis">Skips what came too late for an earlier question.</param>
    /// <param name="limit">When it is shorter than the usual one.</param>
    private async Task<GatewayToNodeMessage> AskAsync(NodeToGatewayMessage question,
        Channel<GatewayToNodeMessage> answers, string name, CancellationToken cancellationToken,
        Func<GatewayToNodeMessage, bool>? answersThis = null, TimeSpan? limit = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var wait = limit < _timeouts.Heartbeat ? limit.Value : _timeouts.Heartbeat;
        deadline.CancelAfter(wait);
        try
        {
            await WriteAsync(question, deadline.Token);
            while (true)
            {
                var answer = await answers.Reader.ReadAsync(deadline.Token);
                if (answersThis?.Invoke(answer) ?? true) return answer;
            }
        }
        catch (ChannelClosedException ex)
        {
            throw new GatewayDisconnectedException($"Gateway closed the stream during {name}.", ex);
        }
        catch (Exception ex) when (ex is OperationCanceledException or RpcException &&
            deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new GatewayDisconnectedException(
                $"The gateway did not answer a {name} within {wait.TotalSeconds:F0}s.", ex);
        }
    }

    /// <summary>
    /// Sends a RelayFrame on the gateway stream. The cloud will route it to the peer
    /// node of the named session (see <c>SessionRoutingTable.ForwardFrameAsync</c>).
    /// </summary>
    public async Task SendFrameAsync(
        string sessionId,
        ReadOnlyMemory<byte> ciphertext,
        ulong sequenceNumber,
        string direction,
        CancellationToken cancellationToken = default)
    {
        await WriteAsync(new NodeToGatewayMessage
        {
            Frame = new RelayFrame
            {
                SessionId = sessionId,
                SequenceNumber = sequenceNumber,
                Direction = direction,
                Ciphertext = ByteString.CopyFrom(ciphertext.Span)
            }
        }, cancellationToken);
    }

    /// <summary>
    /// 031: Sends an E2E-encrypted RelayFrame (enc=1) with cleartext metadata header.
    /// The cloud forwards frame opaque; the metadata is used only for telemetry.
    /// </summary>
    public async Task SendE2eFrameAsync(
        string sessionId,
        ReadOnlyMemory<byte> wirePayload,
        ulong sequenceNumber,
        string direction,
        FrameMetadata meta,
        CancellationToken cancellationToken = default)
    {
        await WriteAsync(new NodeToGatewayMessage
        {
            Frame = new RelayFrame
            {
                SessionId = sessionId,
                SequenceNumber = sequenceNumber,
                Direction = direction,
                Ciphertext = ByteString.CopyFrom(wirePayload.Span),
                Enc = 1,
                Meta = meta,
            }
        }, cancellationToken);
    }

    /// <summary>Sends a RequestSession message (used by ConnectCommand).</summary>
    public async Task SendRequestSessionAsync(
        string requestId,
        string agentClientId,
        string mcpServerId,
        CancellationToken cancellationToken = default)
    {
        await WriteAsync(new NodeToGatewayMessage
        {
            RequestSession = new RequestSession
            {
                RequestId = requestId,
                AgentClientId = agentClientId,
                McpServerId = mcpServerId
            }
        }, cancellationToken);
    }

    /// <summary>Asks for a session as the app that opened this stream with its own sign-in.</summary>
    /// <param name="waitingFor">The access request that the app was told to wait for, if any.</param>
    public Task SendAppSessionRequestAsync(
        string requestId, string serverName, string? waitingFor, CancellationToken cancellationToken = default)
        => WriteAsync(new NodeToGatewayMessage
        {
            RequestSession = new RequestSession
            {
                RequestId = requestId,
                ServerName = serverName,
                AccessRequestId = waitingFor ?? "",
            }
        }, cancellationToken);

    /// <summary>
    /// Sends a <see cref="PublishMcpServer"/> message and returns the request ID so the
    /// caller can correlate the <see cref="PublishMcpServerAck"/> from
    /// <see cref="IncomingMessages"/>.
    /// </summary>
    public async Task<string> SendPublishMcpServerAsync(
        string nodeId,
        string displayName,
        string command,
        IEnumerable<string> args,
        bool encryptedOnly,
        CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var msg = new PublishMcpServer
        {
            EncryptedOnly = encryptedOnly,
            RequestId = requestId,
            NodeId = nodeId,
            DisplayName = displayName,
            Command = command,
        };
        msg.Args.AddRange(args);

        await WriteAsync(new NodeToGatewayMessage { PublishMcpServer = msg }, cancellationToken);
        return requestId;
    }

    /// <summary>
    /// 021 (Layer 1): sends a <see cref="SyncMcpServers"/> message carrying the daemon's
    /// complete current server set. The cloud reconciles its state to match (upsert + soft-retire)
    /// and replies with one <see cref="PublishMcpServerAck"/> per server so the daemon can
    /// rebuild its routing map. The acks arrive through the normal inbound dispatch loop and
    /// are matched by DisplayName (RequestId is empty on sync acks).
    /// </summary>
    public async Task SendSyncMcpServersAsync(
        string nodeId,
        IEnumerable<ServerDesc> servers,
        CancellationToken cancellationToken = default)
    {
        var msg = new SyncMcpServers { NodeId = nodeId };
        msg.Servers.AddRange(servers);
        await WriteAsync(new NodeToGatewayMessage { SyncMcpServers = msg }, cancellationToken);
    }

    /// <summary>
    /// Sends an <see cref="UnpublishMcpServer"/> message to take a server offline.
    /// </summary>
    public async Task SendUnpublishMcpServerAsync(
        string nodeId,
        string mcpServerId,
        CancellationToken cancellationToken = default)
    {
        await WriteAsync(new NodeToGatewayMessage
        {
            UnpublishMcpServer = new UnpublishMcpServer
            {
                RequestId = Guid.NewGuid().ToString("N"),
                NodeId = nodeId,
                McpServerId = mcpServerId,
            }
        }, cancellationToken);
    }

    // ── 031: E2E key exchange (agent / publisher → cloud) ────────────────────────────────────────

    /// <summary>
    /// 031: Agent → cloud: send an E2eKeyOffer for the given session.
    /// </summary>
    public Task SendE2eKeyOfferAsync(
        string sessionId,
        uint version,
        string curve,
        byte[] pubKey,
        byte[] salt,
        CancellationToken cancellationToken = default)
        => WriteAsync(new NodeToGatewayMessage
        {
            E2EKeyOffer = new E2eKeyOffer
            {
                SessionId = sessionId,
                Version = version,
                Curve = curve,
                PubKey = ByteString.CopyFrom(pubKey),
                Salt = ByteString.CopyFrom(salt),
            }
        }, cancellationToken);

    /// <summary>
    /// 031: Publisher → cloud: send an E2eKeyAnswer for the given session.
    /// </summary>
    public Task SendE2eKeyAnswerAsync(E2eKeyAnswer answer, CancellationToken cancellationToken = default)
        => WriteAsync(new NodeToGatewayMessage { E2EKeyAnswer = answer }, cancellationToken);

    /// <summary>
    /// 031: Agent → cloud: send E2eKeyConfirm to close the handshake.
    /// </summary>
    public Task SendE2eKeyConfirmAsync(
        string sessionId,
        byte[] confirmTag,
        CancellationToken cancellationToken = default)
        => WriteAsync(new NodeToGatewayMessage
        {
            E2EKeyConfirm = new E2eKeyConfirm
            {
                SessionId = sessionId,
                ConfirmTag = ByteString.CopyFrom(confirmTag),
            }
        }, cancellationToken);

    /// <summary>
    /// cli-m8: publisher/aggregator → cloud: notify the cloud to close the given session.
    /// Best-effort — callers should catch and swallow exceptions.
    /// </summary>
    public Task SendCloseSessionAsync(
        string sessionId,
        string reason,
        CancellationToken cancellationToken = default)
        => WriteAsync(new NodeToGatewayMessage
        {
            CloseSession = new CloseSession
            {
                SessionId = sessionId,
                Reason = reason,
            }
        }, cancellationToken);

    public Task SendMemberDispatchCheckAsync(MemberDispatchCheck check, CancellationToken cancellationToken)
        => MemberDispatchEnabled
            ? WriteAsync(new NodeToGatewayMessage { MemberDispatchCheck = check }, cancellationToken)
            : throw new InvalidOperationException("Member dispatch is disabled.");

    public Task SendMemberLeaseCheckAsync(MemberLeaseCheck check, CancellationToken cancellationToken)
        => MemberDispatchEnabled
            ? WriteAsync(new NodeToGatewayMessage { MemberLeaseCheck = check }, cancellationToken)
            : throw new InvalidOperationException("Member dispatch is disabled.");

    public Task SendMemberOutputAsync(MemberOutput output, Action beforeWrite, CancellationToken cancellationToken)
        => MemberDispatchEnabled
            ? WriteAsync(new NodeToGatewayMessage { MemberOutput = output }, cancellationToken, beforeWrite)
            : throw new InvalidOperationException("Member dispatch is disabled.");

    public Task SendMemberPublisherStoppedAsync(MemberPublisherStopped stopped, CancellationToken cancellationToken)
        => MemberDispatchEnabled
            ? WriteAsync(new NodeToGatewayMessage { MemberPublisherStopped = stopped }, cancellationToken)
            : throw new InvalidOperationException("Member dispatch is disabled.");

    private async Task WriteAsync(NodeToGatewayMessage message, CancellationToken cancellationToken,
        Action? beforeWrite = null)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            // Cancelling an in-flight gRPC write can abort the entire duplex call.
            // Abandon only the waiting member. Once submitted, the stream owns
            // the write lock until the write finishes, even if the session ends.
            cancellationToken.ThrowIfCancellationRequested();
            if (message.PayloadCase == NodeToGatewayMessage.PayloadOneofCase.MemberOutput)
            {
                ArgumentNullException.ThrowIfNull(beforeWrite);
                beforeWrite();
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (message.PayloadCase == NodeToGatewayMessage.PayloadOneofCase.MemberPublisherStopped)
                Disconnected.ThrowIfCancellationRequested();
            if (message.PayloadCase is NodeToGatewayMessage.PayloadOneofCase.MemberDispatchCheck
                or NodeToGatewayMessage.PayloadOneofCase.MemberLeaseCheck
                or NodeToGatewayMessage.PayloadOneofCase.MemberOutput
                or NodeToGatewayMessage.PayloadOneofCase.MemberPublisherStopped
                or NodeToGatewayMessage.PayloadOneofCase.CloseSession)
                await _call.RequestStream.WriteAsync(message);
            else
                await _call.RequestStream.WriteAsync(message, cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Ends the stream from this side, for a caller that found it dead. Readers see it close.</summary>
    public void Abandon()
    {
        try { _readLoopCts.Cancel(); } catch (ObjectDisposedException) { /* already closed */ }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (await _call.ResponseStream.MoveNext(_readLoopCts.Token))
            {
                var msg = _call.ResponseStream.Current;
                var channel = msg.PayloadCase switch
                {
                    GatewayToNodeMessage.PayloadOneofCase.HeartbeatAck => _heartbeatAcks,
                    GatewayToNodeMessage.PayloadOneofCase.SignInRenewed => _renewals,
                    _ => _incoming,
                };
                await channel.Writer.WriteAsync(msg, _readLoopCts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            // Stream died for any other reason — surface as ChannelClosedException
            // to anyone waiting on a read.
            CredentialRejected = ex is RpcException { StatusCode: StatusCode.Unauthenticated };
            _readLoopCts.Cancel();
            _heartbeatAcks.Writer.TryComplete(ex);
            _renewals.Writer.TryComplete(ex);
            _incoming.Writer.TryComplete(ex);
            return;
        }

        _readLoopCts.Cancel();
        _heartbeatAcks.Writer.TryComplete();
        _renewals.Writer.TryComplete();
        _incoming.Writer.TryComplete();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        try { _readLoopCts.Cancel(); } catch { /* best-effort */ }

        try
        {
            await _call.RequestStream.CompleteAsync();
        }
        catch
        {
            // Best-effort cleanup — the stream may already be torn down.
        }

        try { await _readLoopTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { /* best-effort */ }

        _call.Dispose();
        _channel.Dispose();
        _readLoopCts.Dispose();
        _writeLock.Dispose();
    }
}
