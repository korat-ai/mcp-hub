using System.Net.Security;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using Grpc.Core;
using Grpc.Net.Client;
using Korat.Cli.Commands;
using Korat.Cli.Gateway;
using Korat.Cli.Mcp;
using Korat.Protocol;
using Korat.Relay.V1;

const string spaceId = "synthetic-space";
const string nodeId = "0123456789abcdef0123456789abcdef";
const string displayName = "Synthetic Runbooks [reference-benchmark]";
if (args.Length != 4 || !Uri.TryCreate(args[0], UriKind.Absolute, out var endpoint)
    || endpoint.Scheme != "https" || endpoint.Host != "127.0.0.1")
    return 1;

using var pinnedCertificate = X509Certificate2.CreateFromPem(File.ReadAllText(args[1]));
using var handler = new HttpClientHandler { UseProxy = false };
handler.ServerCertificateCustomValidationCallback = (request, certificate, _, errors) =>
    request.RequestUri?.Host == "127.0.0.1"
    && certificate is not null
    && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None
    && certificate.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256)
        == pinnedCertificate.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256);

using var channel = GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions { HttpHandler = handler });
using var call = new NodeGatewayService.NodeGatewayServiceClient(channel)
    .Connect(new CallOptions(headers: new Metadata { { "authorization", "Bearer synthetic-offline-bearer" } }));
await call.RequestStream.WriteAsync(new NodeToGatewayMessage
{
    Hello = new NodeHello
    {
        SpaceId = spaceId, NodeId = nodeId, NodeKind = "publisher",
        DisplayName = "Reference .NET publisher benchmark", Capabilities = { "e2e-v1" }
    }
});
if (!await call.ResponseStream.MoveNext() || call.ResponseStream.Current.Hello?.ResolvedSpaceId != spaceId)
    return 1;

// Inject the test-pinned channel into the real CLI connection. The production
// constructor builds its own public-trust channel, which would require a trust-store
// mutation for the benchmark's disposable certificate.
var constructor = typeof(NodeGatewayConnection).GetConstructor(
    BindingFlags.Instance | BindingFlags.NonPublic, null,
    [typeof(GrpcChannel), typeof(AsyncDuplexStreamingCall<NodeToGatewayMessage, GatewayToNodeMessage>),
      typeof(LocalIdentity), typeof(string), typeof(GatewayHello), typeof(GatewayTimeouts)], null)
    ?? throw new InvalidOperationException("Reference connection constructor changed.");
var identity = new LocalIdentity { NodeId = nodeId, SpaceId = spaceId };
await using var gateway = (NodeGatewayConnection)constructor.Invoke(
    [channel, call, identity, displayName, call.ResponseStream.Current.Hello, GatewayTimeouts.Default]);
await gateway.SendSyncMcpServersAsync(nodeId,
    [new ServerDesc { DisplayName = displayName, Transport = "stdio", Command = "rust-stdio-v1:reference-benchmark", EncryptedOnly = true }]);
var ack = (await gateway.IncomingMessages.ReadAsync()).PublishMcpServerAck;
if (ack?.DisplayName != displayName)
    return 1;
await gateway.SendHeartbeatAsync();
// A key of its own, so that the measurement does not touch the one in ~/.korat.
using var publisherKey = E2ePublisherIdentity.Create();
await using var bridge = new SessionBridge(
    gateway,
    new Dictionary<string, McpServerSpec> { [ack.McpServerId] = new(displayName, args[2], $"\"{args[3]}\"", EncryptedOnly: true) },
    identity: publisherKey);
await foreach (var message in gateway.IncomingMessages.ReadAllAsync())
{
    switch (message.PayloadCase)
    {
        case GatewayToNodeMessage.PayloadOneofCase.E2EKeyOffer:
            var offer = message.E2EKeyOffer;
            _ = Task.Run(() => bridge.HandleE2eKeyOfferAsync(offer, offer.AgentClientId, nodeId, CancellationToken.None));
            break;
        case GatewayToNodeMessage.PayloadOneofCase.E2EKeyConfirm:
            bridge.HandleE2eKeyConfirm(message.E2EKeyConfirm);
            break;
        case GatewayToNodeMessage.PayloadOneofCase.Frame:
            var frame = message.Frame;
            await bridge.OnFrameReceivedAsync(frame.SessionId, frame.McpServerId, frame.Ciphertext.Memory,
                frame.Enc, frame.Meta, frame.SequenceNumber, CancellationToken.None);
            break;
        case GatewayToNodeMessage.PayloadOneofCase.CloseSession:
            await bridge.CloseSessionAsync(message.CloseSession.SessionId);
            break;
        default:
            throw new InvalidOperationException("Unexpected synthetic gateway message.");
    }
}
return 0;
