using System.Collections.Concurrent;
using System.Text;
using Google.Protobuf;
using Korat.Protocol;
using Korat.Relay.V1;
using Sent = Korat.Relay.V1.NodeToGatewayMessage.PayloadOneofCase;

namespace Korat.Cli.Tests;

/// <summary>
/// The other computer, behind a <see cref="FakeHub"/>. It speaks the protocol honestly; a test
/// plays the hub that interferes through <see cref="Relay"/>.
/// </summary>
internal sealed class EncryptedPublisher : IDisposable
{
    public const string ConsumerId = "cagg_app";
    private const string Node = "publisher-node";
    private readonly ConcurrentDictionary<string, string> _servers = new();
    private readonly ConcurrentDictionary<string, (byte[] Transcript, E2eHandshake.DerivedKeys Keys)> _handshakes = new();
    private readonly ConcurrentDictionary<string, E2eSessionCipher> _ciphers = new();

    public E2ePublisherIdentity Key { get; set; } = E2ePublisherIdentity.Create();

    /// <summary>What the server writes for a piece of input. The default is an echo.</summary>
    public Func<string, IEnumerable<string>> Server { get; set; } = input => [input];

    /// <summary>What the hub does with the messages for the app. The default passes them on.</summary>
    public Func<IReadOnlyList<GatewayToNodeMessage>, IEnumerable<GatewayToNodeMessage>> Relay { get; set; } = m => m;

    /// <summary>Everything that went through the hub, in both directions.</summary>
    public ConcurrentQueue<byte[]> SeenByHub { get; } = new();

    /// <summary>What the server received, decrypted.</summary>
    public ConcurrentQueue<string> Input { get; } = new();

    public ConcurrentQueue<RequestSession> Requests { get; } = new();

    /// <summary>Frames that left the app, readable or not.</summary>
    public int FramesFromApp;

    public IEnumerable<GatewayToNodeMessage>? Answer(NodeToGatewayMessage message)
    {
        SeenByHub.Enqueue(message.ToByteArray());
        GatewayToNodeMessage[] answers = [.. Reply(message)];
        if (message.PayloadCase == Sent.Heartbeat) return null;
        answers = [.. Relay(answers)];
        foreach (var answer in answers) SeenByHub.Enqueue(answer.ToByteArray());
        return answers;
    }

    private IEnumerable<GatewayToNodeMessage> Reply(NodeToGatewayMessage message)
    {
        switch (message.PayloadCase)
        {
            case Sent.Hello:
                yield return new() { Hello = new() { ResolvedSpaceId = "space", ConsumerId = ConsumerId } };
                break;
            case Sent.RequestSession:
                Requests.Enqueue(message.RequestSession);
                var session = Guid.NewGuid().ToString("N");
                _servers[session] = message.RequestSession.ServerName;
                yield return new() { SessionOpened = new() { RequestId = message.RequestSession.RequestId, SessionId = session } };
                break;
            case Sent.E2EKeyOffer:
                yield return new() { E2EKeyAnswer = Agree(message.E2EKeyOffer) };
                break;
            case Sent.E2EKeyConfirm:
                var confirm = message.E2EKeyConfirm;
                var (transcript, keys) = _handshakes[confirm.SessionId];
                E2eHandshake.VerifyConfirm(keys.KConf, E2eHandshake.AgentConfirmLabel, transcript, confirm.ConfirmTag.ToByteArray());
                _ciphers[confirm.SessionId] = new E2eSessionCipher(keys.KPayload, confirm.SessionId);
                break;
            case Sent.Frame:
                Interlocked.Increment(ref FramesFromApp);
                var frame = message.Frame;
                Assert.Equal(1u, frame.Enc);
                var cipher = _ciphers[frame.SessionId];
                var input = Encoding.UTF8.GetString(cipher.Open(frame.Ciphertext.Span,
                    E2eSessionCipher.DirClientToServer, frame.SequenceNumber, frame.Meta.ToByteArray()));
                Input.Enqueue(input);
                foreach (var output in Server(input))
                {
                    var bytes = Encoding.UTF8.GetBytes(output);
                    var meta = FrameMetadataFactory.FromPlaintext(bytes, "server_to_client", (ulong)bytes.Length);
                    var wire = cipher.Seal(bytes, E2eSessionCipher.DirServerToClient, meta.ToByteArray(), out var sequence);
                    yield return new()
                    {
                        Frame = new()
                        {
                            SessionId = frame.SessionId, Direction = "server_to_client", Enc = 1,
                            SequenceNumber = sequence, Ciphertext = ByteString.CopyFrom(wire), Meta = meta,
                        }
                    };
                }
                break;
        }
    }

    private E2eKeyAnswer Agree(E2eKeyOffer offer)
    {
        using var handshake = E2eHandshake.CreateEphemeral();
        var publicKey = handshake.ExportSpki();
        var transcript = E2eHandshake.BuildTranscriptHash(offer.SessionId, ConsumerId, Node,
            offer.Salt.ToByteArray(), offer.PubKey.ToByteArray(), publicKey);
        var keys = handshake.Derive(offer.PubKey.ToByteArray(), offer.Salt.ToByteArray(), transcript);
        _handshakes[offer.SessionId] = (transcript, keys);
        var server = _servers[offer.SessionId];
        return new()
        {
            SessionId = offer.SessionId, Version = 1, Curve = "p256", PublisherNodeId = Node, ServerName = server,
            PubKey = ByteString.CopyFrom(publicKey),
            ConfirmTag = ByteString.CopyFrom(E2eHandshake.ComputeConfirm(keys.KConf, E2eHandshake.PublisherConfirmLabel, transcript)),
            IdentityKey = ByteString.CopyFrom(Key.PublicKey),
            IdentitySignature = ByteString.CopyFrom(Key.Sign(transcript, server)),
        };
    }

    /// <summary>Signs an answer again, as a server's computer with another key or name would.</summary>
    public static void SignAs(E2eKeyAnswer answer, E2ePublisherIdentity key, byte[] transcript, string server)
    {
        answer.ServerName = server;
        answer.IdentityKey = ByteString.CopyFrom(key.PublicKey);
        answer.IdentitySignature = ByteString.CopyFrom(key.Sign(transcript, server));
    }

    public byte[] TranscriptOf(string session) => _handshakes[session].Transcript;

    public void Dispose()
    {
        foreach (var (_, keys) in _handshakes.Values) keys.Dispose();
        foreach (var cipher in _ciphers.Values) cipher.Dispose();
        Key.Dispose();
    }
}
