using System.Security.Cryptography;
using Google.Protobuf;
using Grpc.Core;
using Korat.Cli.Auth;
using Korat.Cli.Commands;
using Korat.Cli.Gateway;
using Korat.Protocol;
using Korat.Relay.V1;
using Received = Korat.Relay.V1.GatewayToNodeMessage.PayloadOneofCase;

namespace Korat.Cli.Connector;

/// <summary>One running copy of the MCP server, as the connector sees it.</summary>
internal interface IServerSession : IAsyncDisposable
{
    Task SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct);

    /// <summary>The next piece of the server's output.</summary>
    /// <exception cref="ConnectorException">The session has ended.</exception>
    Task<byte[]> ReceiveAsync(CancellationToken ct);
}

/// <summary>The answer to a request for a session: open, or waiting for the owner of the Space.</summary>
internal readonly record struct Admission(string? SessionId, string? AccessRequestId);

/// <summary>
/// A session whose content only the two ends can read. The hub is treated as an opponent: a
/// session opens only after the publisher has signed the key exchange with the key that this app
/// trusts, for the server that it asked for. There is no unencrypted session to fall back to.
/// See protocol/CRYPTO.md §2.
/// </summary>
internal sealed class EncryptedSession : IServerSession
{
    private const string Direction = E2eSessionCipher.DirectionClientToServer;
    private const string Curve = "p256";
    private const int MaxFrameBytes = 4 * 1024 * 1024;

    // The hub may first wake the publisher's computer.
    private static readonly TimeSpan AdmissionTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);

    private readonly NodeGatewayConnection _hub;
    private readonly string _sessionId;
    private readonly E2eSessionCipher _cipher;
    private readonly CancellationTokenSource _ended = new();
    private readonly Task _heartbeats;

    private EncryptedSession(NodeGatewayConnection hub, string sessionId, E2eSessionCipher cipher, string publisherKey)
    {
        _hub = hub;
        _sessionId = sessionId;
        _cipher = cipher;
        PublisherKey = publisherKey;
        _heartbeats = SendHeartbeatsAsync(_ended.Token);
    }

    /// <summary>The fingerprint of the key that signed this session.</summary>
    public string PublisherKey { get; }

    // ── Opening ───────────────────────────────────────────────────────────────

    /// <summary>Connects as the app. A token that the hub refuses is renewed once.</summary>
    public static async Task<NodeGatewayConnection> ConnectAsync(string app, AppSignIn signIn, CancellationToken ct)
    {
        var profile = await signIn.GetAsync(app, rejected: null, ct);
        try
        {
            return await ConnectAsync(app, profile, ct);
        }
        catch (GatewayRefusedException)
        {
            profile = await signIn.GetAsync(app, rejected: profile.AccessToken, ct);
        }

        try
        {
            return await ConnectAsync(app, profile, ct);
        }
        catch (GatewayRefusedException ex) when (ex.Reason == "Missing NodeId")
        {
            // An app has no node id, and the hub fills it in for an app that it recognises. A hub from
            // before `korat connect` recognises none, a newer one turns down a bad token the same way.
            // The token is new here, so say what fits both.
            throw new ConnectorException(
                $"The hub at {profile.HubUrl} does not recognise '{app}', even with a renewed sign-in. " +
                "A hub that is too old for `korat connect` answers like this: check its version and upgrade it. " +
                "If it is up to date, run `korat connect` with --setup again.");
        }
        catch (GatewayRefusedException ex)
        {
            throw new ConnectorException($"The hub does not let '{app}' in: {ConnectorException.Quote(ex.Reason)}");
        }
    }

    private static async Task<NodeGatewayConnection> ConnectAsync(string app, AppProfile profile, CancellationToken ct)
    {
        var identity = new LocalIdentity { CloudUrl = profile.HubUrl, CloudGrpcUrl = profile.GatewayUrl };
        var credentials = new CliCredentials(profile.AccessToken, "", profile.ExpiresAt, profile.HubUrl);
        try
        {
            return await NodeGatewayConnection.ConnectAsync(identity, app, ct, credentials, nodeKind: "agent");
        }
        catch (Exception ex) when (IsConnectionLoss(ex))
        {
            ct.ThrowIfCancellationRequested(); // gRPC reports this program's own stop as a failed call
            throw new ConnectorException($"Cannot reach the hub at {profile.GatewayUrl}: {Describe(ex)}");
        }
    }

    /// <param name="waitingFor">The access request from an earlier answer, while the owner has not decided.</param>
    public static async Task<Admission> RequestAsync(
        NodeGatewayConnection hub, string server, string? waitingFor, CancellationToken ct)
    {
        var requestId = Guid.NewGuid().ToString("N");
        await SendAsync(() => hub.SendAppSessionRequestAsync(requestId, server, waitingFor, ct), ct);
        using var timeout = Within(AdmissionTimeout, ct);
        while (true)
        {
            var message = await ReadAsync(hub, "The hub did not answer the request for a session.", timeout, ct);
            switch (message.PayloadCase)
            {
                case Received.SessionOpened when message.SessionOpened.RequestId == requestId:
                    return new(message.SessionOpened.SessionId, null);
                case Received.AccessPending when message.AccessPending.RequestId == requestId:
                    return new(null, message.AccessPending.AccessRequestId);
                case Received.AccessDenied when message.AccessDenied.RequestId == requestId:
                    throw new ConnectorException($"The hub opened no session with '{server}': {ConnectorException.Quote(message.AccessDenied.Reason)}");
            }
        }
    }

    /// <summary>
    /// Agrees on a key with the publisher. The session owns <paramref name="hub"/> from here on.
    /// </summary>
    /// <param name="trustedKey">The fingerprint to expect. Null accepts any key, for a first contact.</param>
    public static async Task<EncryptedSession> EncryptAsync(
        NodeGatewayConnection hub, string sessionId, string server, string? trustedKey, CancellationToken ct)
    {
        using var handshake = E2eHandshake.CreateEphemeral();
        var publicKey = handshake.ExportSpki();
        var salt = E2eHandshake.GenerateSalt();
        await SendAsync(() => hub.SendE2eKeyOfferAsync(sessionId, version: 1, Curve, publicKey, salt, ct), ct);
        var answer = await ReadAnswerAsync(hub, sessionId, server, ct);

        if (answer.Version != 1 || answer.Curve != Curve)
            throw new ConnectorException($"The computer that runs '{server}' uses an unknown kind of encryption. Upgrade korat on this one.", final: true);
        if (answer.IdentityKey.IsEmpty)
            throw new ConnectorException($"The computer that runs '{server}' did not say who it is. Upgrade korat there.", final: true);

        var publisherKey = answer.PubKey.ToByteArray();
        var identity = answer.IdentityKey.ToByteArray();
        var transcript = E2eHandshake.BuildTranscriptHash(
            sessionId, hub.GatewayHello.ConsumerId, answer.PublisherNodeId, salt, publicKey, publisherKey);
        if (!E2ePublisherIdentity.Verify(identity, answer.IdentitySignature.ToByteArray(), transcript, answer.ServerName))
            throw Tampered("the signature on the key exchange is wrong");
        if (answer.ServerName != server)
            throw Tampered($"it connects to '{ConnectorException.Quote(answer.ServerName)}' instead of '{server}'");
        var fingerprint = E2ePublisherIdentity.FingerprintOf(identity);
        if (trustedKey is not null && fingerprint != trustedKey)
            throw new ConnectorException(
                $"""
                 The key of the computer that runs '{server}' is not the one this app trusts.
                   Trusted:  {trustedKey}
                   Received: {fingerprint}
                 Either korat was set up again on that computer, or somebody in between pretends to be it.
                 Run `korat status` on that computer. Only if it shows the received key, trust it here with
                 the options --setup --publisher-key {fingerprint}
                 """, final: true);

        try
        {
            using var keys = handshake.Derive(publisherKey, salt, transcript);
            E2eHandshake.VerifyConfirm(keys.KConf, E2eHandshake.PublisherConfirmLabel, transcript, answer.ConfirmTag.ToByteArray());
            var confirm = E2eHandshake.ComputeConfirm(keys.KConf, E2eHandshake.AgentConfirmLabel, transcript);
            await SendAsync(() => hub.SendE2eKeyConfirmAsync(sessionId, confirm, ct), ct);
            return new EncryptedSession(hub, sessionId, new E2eSessionCipher(keys.KPayload, sessionId), fingerprint);
        }
        catch (CryptographicException)
        {
            throw Tampered("the key exchange does not add up");
        }
    }

    private static async Task<E2eKeyAnswer> ReadAnswerAsync(
        NodeGatewayConnection hub, string sessionId, string server, CancellationToken ct)
    {
        using var timeout = Within(HandshakeTimeout, ct);
        while (true)
        {
            var message = await ReadAsync(hub, $"The computer that runs '{server}' did not answer the key exchange.", timeout, ct);
            switch (message.PayloadCase)
            {
                case Received.E2EKeyAnswer when message.E2EKeyAnswer.SessionId == sessionId:
                    return message.E2EKeyAnswer;
                case Received.E2ENotSupported when message.E2ENotSupported.SessionId == sessionId:
                    throw new ConnectorException(
                        $"'{server}' cannot be used with end-to-end encryption: {ConnectorException.Quote(message.E2ENotSupported.Reason)}");
                case Received.CloseSession when message.CloseSession.SessionId == sessionId:
                    throw Closed(message.CloseSession);
            }
        }
    }

    // ── Using ─────────────────────────────────────────────────────────────────

    public async Task SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        // The hub limits one message, and the publisher joins the pieces again.
        for (var rest = bytes; !rest.IsEmpty;)
        {
            var piece = rest[..Math.Min(rest.Length, MaxFrameBytes)];
            rest = rest[piece.Length..];
            var meta = FrameMetadataFactory.FromPlaintext(piece.Span, Direction, (ulong)piece.Length);
            var sealedPiece = _cipher.Seal(piece.Span, E2eSessionCipher.DirClientToServer, meta.ToByteArray(), out var sequence);
            await SendAsync(() => _hub.SendE2eFrameAsync(_sessionId, sealedPiece, sequence, Direction, meta, ct), ct);
        }
    }

    public async Task<byte[]> ReceiveAsync(CancellationToken ct)
    {
        while (true)
        {
            var message = await ReadAsync(_hub, "", ct, ct);
            switch (message.PayloadCase)
            {
                case Received.Frame when message.Frame.SessionId == _sessionId:
                    var frame = message.Frame;
                    if (frame.Enc != 1)
                        throw Tampered("it sent an unencrypted message");
                    try
                    {
                        return _cipher.Open(frame.Ciphertext.Span, E2eSessionCipher.DirServerToClient,
                            frame.SequenceNumber, frame.Meta?.ToByteArray() ?? []);
                    }
                    catch (CryptographicException)
                    {
                        throw Tampered("a message was changed, repeated or left out");
                    }
                case Received.CloseSession when message.CloseSession.SessionId == _sessionId:
                    throw Closed(message.CloseSession);
            }
        }
    }

    private async Task SendHeartbeatsAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(HeartbeatInterval);
            while (await timer.WaitForNextTickAsync(ct))
                await _hub.SendHeartbeatAsync(ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsConnectionLoss(ex))
        {
            // Without this, a hub that stopped answering would leave the reader waiting forever.
            _hub.Abandon();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _ended.Cancel();
        await _heartbeats;
        try
        {
            await _hub.SendCloseSessionAsync(_sessionId, "consumer-disconnected").WaitAsync(CloseTimeout);
        }
        catch (Exception ex) when (IsConnectionLoss(ex) || ex is TimeoutException)
        {
            // The hub ends the session itself when the connection is gone.
        }
        await _hub.DisposeAsync();
        _cipher.Dispose();
        _ended.Dispose();
    }

    // ── The connection ────────────────────────────────────────────────────────

    private static CancellationTokenSource Within(TimeSpan time, CancellationToken ct)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(time);
        return timeout;
    }

    private static Task<GatewayToNodeMessage> ReadAsync(
        NodeGatewayConnection hub, string late, CancellationTokenSource timeout, CancellationToken ct) =>
        ReadAsync(hub, late, timeout.Token, ct);

    private static async Task<GatewayToNodeMessage> ReadAsync(
        NodeGatewayConnection hub, string late, CancellationToken timeout, CancellationToken ct)
    {
        try
        {
            return await hub.IncomingMessages.ReadAsync(timeout);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ConnectorException(late);
        }
        catch (Exception ex) when (IsConnectionLoss(ex))
        {
            ct.ThrowIfCancellationRequested();
            throw Lost(ex);
        }
    }

    private static async Task SendAsync(Func<Task> send, CancellationToken ct)
    {
        try
        {
            await send();
        }
        catch (Exception ex) when (IsConnectionLoss(ex))
        {
            ct.ThrowIfCancellationRequested();
            throw Lost(ex);
        }
    }

    private static bool IsConnectionLoss(Exception ex) =>
        ex is RpcException or GatewayDisconnectedException or HttpRequestException or IOException
            or System.Threading.Channels.ChannelClosedException or OperationCanceledException or ObjectDisposedException
            // gRPC reports a write to a call that has just ended this way.
            or InvalidOperationException;

    private static ConnectorException Lost(Exception ex) => new($"The connection to the hub was lost: {Describe(ex)}");

    private static string Describe(Exception ex) => (ex as RpcException ?? ex.InnerException as RpcException) is { } rpc
        ? ConnectorException.Quote(rpc.Status.Detail)
        : ex.Message;

    private static ConnectorException Closed(CloseSession close) =>
        new($"The session was closed: {ConnectorException.Quote(close.Reason)}.");

    /// <summary>Not final: a new session is checked from the start, and an attacker gains nothing by it.</summary>
    private static ConnectorException Tampered(string how) => new(
        $"Something between this computer and the server interferes with the encryption: {how}. The session was closed.");
}
