using System.Threading.Channels;
using Google.Protobuf;
using Korat.Cli.Gateway;
using Korat.Cli.Mcp;
using Korat.Protocol;
using Korat.Relay.V1;

namespace Korat.Cli.Tests;

/// <summary>
/// What a publisher runtime does with the messages of a relay it does not trust: the relay picks
/// the server IDs, and it can drop, repeat and replace every message of the handshake.
/// </summary>
public sealed class SessionBridgeEncryptionTests
{
    private const string Session = "0123456789abcdef0123456789abcdef";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task The_answer_is_signed_for_the_server_that_then_starts()
    {
        await using var runtime = new Runtime();
        using var consumer = new Consumer();
        var answer = await runtime.OfferAsync(consumer, "files");

        Assert.Equal("files", answer.ServerName);
        Assert.Equal(runtime.Key.PublicKey, answer.IdentityKey.ToByteArray());
        Assert.True(E2ePublisherIdentity.Verify(runtime.Key.PublicKey, answer.IdentitySignature.ToByteArray(),
            consumer.Transcript(answer), "files"));

        // The relay now names another server in the frame.
        runtime.Bridge.HandleE2eKeyConfirm(consumer.Confirm(answer));
        await runtime.SendAsync("shell", consumer.Seal("hello"), encrypted: true);

        Assert.Equal(("files", "hello"), await runtime.NextInputAsync());
        Assert.Equal(["files"], runtime.Started);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_session_that_asked_for_encryption_never_continues_in_the_open(bool wrongConfirm)
    {
        await using var runtime = new Runtime();
        using var consumer = new Consumer();
        var answer = await runtime.OfferAsync(consumer, "files");

        if (wrongConfirm)
        {
            var confirm = consumer.Confirm(answer);
            confirm.ConfirmTag = ByteString.CopyFrom(new byte[32]);
            runtime.Bridge.HandleE2eKeyConfirm(confirm);
        }
        await runtime.SendAsync("files", "hello"u8.ToArray(), encrypted: false);

        Assert.Equal(wrongConfirm ? "encryption-failed" : "encryption-mismatch", await runtime.NextCloseAsync());
        Assert.Empty(runtime.Started);
    }

    [Fact]
    public async Task A_session_that_started_in_the_open_cannot_turn_encrypted()
    {
        await using var runtime = new Runtime();
        using var consumer = new Consumer();
        await runtime.SendAsync("files", "hello"u8.ToArray(), encrypted: false);
        await runtime.NextInputAsync();

        _ = runtime.Bridge.HandleE2eKeyOfferAsync(consumer.Offer("files"), Consumer.Id, Consumer.Publisher, default);

        await runtime.NextCloseAsync();
        Assert.False(runtime.Answered);
    }

    [Fact]
    public async Task An_encrypted_only_server_never_starts_for_a_plaintext_session()
    {
        await using var runtime = new Runtime(encryptedOnly: true);
        await runtime.SendAsync("files", "hello"u8.ToArray(), encrypted: false);

        Assert.Equal("encryption-required", await runtime.NextCloseAsync());
        Assert.Empty(runtime.Started);
    }

    [Fact]
    public async Task A_server_that_becomes_encrypted_only_drops_its_plaintext_session()
    {
        await using var runtime = new Runtime();
        await runtime.SendAsync("files", "hello"u8.ToArray(), encrypted: false);
        await runtime.NextInputAsync();

        // The setting of another server changes nothing here.
        runtime.Bridge.UpdateRoutingMap(Runtime.Servers(name => name == "shell"));
        await runtime.SendAsync("files", "still open"u8.ToArray(), encrypted: false);
        Assert.Equal(("files", "still open"), await runtime.NextInputAsync());

        runtime.Bridge.UpdateRoutingMap(Runtime.Servers(name => name == "files"));
        await runtime.NextCloseAsync();
    }

    [Fact]
    public async Task A_server_that_becomes_encrypted_only_keeps_its_encrypted_session()
    {
        await using var runtime = new Runtime();
        using var consumer = new Consumer();
        var answer = await runtime.OfferAsync(consumer, "files");
        runtime.Bridge.UpdateRoutingMap(Runtime.Servers(_ => true));
        runtime.Bridge.HandleE2eKeyConfirm(consumer.Confirm(answer));

        await runtime.SendAsync("files", consumer.Seal("hello"), encrypted: true);
        Assert.Equal(("files", "hello"), await runtime.NextInputAsync());
    }

    [Fact]
    public async Task An_offer_for_an_unknown_server_is_refused()
    {
        await using var runtime = new Runtime();
        using var consumer = new Consumer();
        await runtime.Bridge.HandleE2eKeyOfferAsync(consumer.Offer("missing"), Consumer.Id, Consumer.Publisher, default);

        Assert.Equal("unexpected-key-offer", await runtime.NextCloseAsync());
        Assert.False(runtime.Answered);
    }

    [Fact]
    public async Task The_publisher_key_is_created_once_and_never_replaced_silently()
    {
        var home = Directory.CreateTempSubdirectory("korat-key-").FullName;
        try
        {
            var directory = Path.Combine(home, ".korat");
            Assert.Null(PublisherIdentityStore.Load(directory));

            var fingerprints = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            {
                using var key = PublisherIdentityStore.LoadOrCreate(directory);
                return key.Fingerprint;
            })));
            Assert.Single(fingerprints.Distinct());
            var path = PublisherIdentityStore.FilePath(directory);
            Assert.Equal([path, path + ".lock"], Directory.GetFiles(directory).Order(StringComparer.Ordinal));
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));

            File.WriteAllText(path, "damaged");
            Assert.Contains(path, Assert.Throws<InvalidOperationException>(
                () => PublisherIdentityStore.LoadOrCreate(directory)).Message);
            Assert.Equal("damaged", File.ReadAllText(path));
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    /// <summary>`korat up`, the service and `korat status` can all look for the key while one of them creates it.</summary>
    [Fact]
    public async Task Programs_that_start_together_find_the_key_while_it_is_being_created()
    {
        var home = Directory.CreateTempSubdirectory("korat-key-").FullName;
        // Also ends the readers when no program could create the key. The test then shows why.
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            for (var round = 0; round < 50; round++)
            {
                var directory = Path.Combine(home, $"{round}");
                Directory.CreateDirectory(directory);
                using var together = new Barrier(8);
                // All of them have ended after this, so nothing reads in the folder any more.
                var fingerprints = await Task.WhenAll(Enumerable.Range(0, 8).Select(program => Task.Factory.StartNew(() =>
                {
                    try
                    {
                        together.SignalAndWait(stop.Token);
                        return program % 2 == 0 ? Create(directory) : Read(directory, stop.Token);
                    }
                    catch
                    {
                        stop.Cancel();
                        throw;
                    }
                }, stop.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
                Assert.Single(fingerprints.Distinct());
            }
        }
        finally { Directory.Delete(home, recursive: true); }

        static string Create(string directory)
        {
            using var own = PublisherIdentityStore.LoadOrCreate(directory);
            return own.Fingerprint;
        }

        static string Read(string directory, CancellationToken stop)
        {
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                using var seen = PublisherIdentityStore.Load(directory);
                if (seen is not null) return seen.Fingerprint;
            }
        }
    }

    /// <summary>Whoever has the key open for itself also has the turn, or has just had it.</summary>
    [Fact]
    public async Task A_publisher_key_that_cannot_be_read_for_a_moment_is_read_after_that()
    {
        var home = Directory.CreateTempSubdirectory("korat-key-").FullName;
        try
        {
            using var created = PublisherIdentityStore.LoadOrCreate(home);
            var path = PublisherIdentityStore.FilePath(home);
            var content = File.ReadAllText(path);

            Task<string> second;
            using (new FileStream(path + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    second = Task.Run(() =>
                    {
                        using var key = PublisherIdentityStore.LoadOrCreate(home);
                        return key.Fingerprint;
                    });
                    await Task.WhenAny(second, Task.Delay(300));
                    Assert.False(second.IsCompleted, second.Exception?.ToString());
                }
            }

            Assert.Equal(created.Fingerprint, await second.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(content, File.ReadAllText(path));
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_publisher_key_that_stays_unreadable_stops_the_program(bool turnComes)
    {
        var home = Directory.CreateTempSubdirectory("korat-key-").FullName;
        try
        {
            PublisherIdentityStore.LoadOrCreate(home).Dispose();
            var path = PublisherIdentityStore.FilePath(home);
            var content = File.ReadAllText(path);

            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            using (turnComes ? null : new FileStream(path + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.StartsWith($"Cannot read the publisher key {path}: ",
                    Assert.Throws<InvalidOperationException>(() => PublisherIdentityStore.LoadOrCreate(home)).Message);

            Assert.Equal(content, File.ReadAllText(path));
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    private sealed class Consumer : IDisposable
    {
        public const string Id = "cagg_consumer";
        public const string Publisher = "publisher-node";
        private readonly E2eHandshake _handshake = E2eHandshake.CreateEphemeral();
        private readonly byte[] _salt = E2eHandshake.GenerateSalt();
        private E2eSessionCipher? _cipher;

        public E2eKeyOffer Offer(string server) => new()
        {
            SessionId = Session, Version = 1, Curve = "p256", McpServerId = server, AgentClientId = Id,
            PubKey = ByteString.CopyFrom(_handshake.ExportSpki()), Salt = ByteString.CopyFrom(_salt),
        };

        public byte[] Transcript(E2eKeyAnswer answer) => E2eHandshake.BuildTranscriptHash(
            Session, Id, Publisher, _salt, _handshake.ExportSpki(), answer.PubKey.ToByteArray());

        public E2eKeyConfirm Confirm(E2eKeyAnswer answer)
        {
            using var keys = _handshake.Derive(answer.PubKey.ToByteArray(), _salt, Transcript(answer));
            _cipher = new E2eSessionCipher(keys.KPayload, Session);
            return new()
            {
                SessionId = Session,
                ConfirmTag = ByteString.CopyFrom(
                    E2eHandshake.ComputeConfirm(keys.KConf, E2eHandshake.AgentConfirmLabel, Transcript(answer))),
            };
        }

        public byte[] Seal(string text) =>
            _cipher!.Seal(System.Text.Encoding.UTF8.GetBytes(text), E2eSessionCipher.DirClientToServer);

        public void Dispose()
        {
            _handshake.Dispose();
            _cipher?.Dispose();
        }
    }

    private sealed class Runtime : ISessionBridgeGateway, IAsyncDisposable
    {
        private readonly Channel<(string, string)> _input = Channel.CreateUnbounded<(string, string)>();
        private readonly Channel<string> _closed = Channel.CreateUnbounded<string>();
        private readonly TaskCompletionSource<E2eKeyAnswer> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<string> _started = [];

        public static Dictionary<string, McpServerSpec> Servers(Func<string, bool> encryptedOnly) =>
            new[] { "files", "shell" }.ToDictionary(name => name,
                name => new McpServerSpec(name, name, "", EncryptedOnly: encryptedOnly(name)));

        public Runtime(bool encryptedOnly = false) => Bridge = new SessionBridge(this, Servers(_ => encryptedOnly),
            launch: spec =>
            {
                _started.Add(spec.DisplayName);
                return new Server(text => _input.Writer.TryWrite((spec.DisplayName, text)));
            },
            identity: Key);

        public E2ePublisherIdentity Key { get; } = E2ePublisherIdentity.Create();
        public SessionBridge Bridge { get; }
        public IReadOnlyList<string> Started => _started;
        public bool Answered => _answer.Task.IsCompleted;

        public async Task<E2eKeyAnswer> OfferAsync(Consumer consumer, string server)
        {
            _ = Bridge.HandleE2eKeyOfferAsync(consumer.Offer(server), Consumer.Id, Consumer.Publisher, default);
            return await _answer.Task.WaitAsync(Deadline);
        }

        public Task SendAsync(string server, byte[] bytes, bool encrypted) =>
            Bridge.OnFrameReceivedAsync(Session, server, bytes, encrypted ? 1u : 0u, null, 0, default);

        public Task<(string Server, string Text)> NextInputAsync() => _input.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        public Task<string> NextCloseAsync() => _closed.Reader.ReadAsync().AsTask().WaitAsync(Deadline);

        public Task SendE2eKeyAnswerAsync(E2eKeyAnswer answer, CancellationToken cancellationToken = default)
        {
            _answer.TrySetResult(answer);
            return Task.CompletedTask;
        }

        public Task SendCloseSessionAsync(string sessionId, string reason, CancellationToken cancellationToken = default)
        {
            _closed.Writer.TryWrite(reason);
            return Task.CompletedTask;
        }

        public Task SendFrameAsync(string sessionId, ReadOnlyMemory<byte> ciphertext, ulong sequenceNumber,
            string direction, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SendE2eFrameAsync(string sessionId, ReadOnlyMemory<byte> wirePayload, ulong sequenceNumber,
            string direction, FrameMetadata meta, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async ValueTask DisposeAsync()
        {
            await Bridge.DisposeAsync().AsTask().WaitAsync(Deadline);
            Key.Dispose();
        }
    }

    private sealed class Server(Action<string> received) : IMcpServerProcess
    {
        private readonly Channel<byte[]> _output = Channel.CreateUnbounded<byte[]>();
        public ChannelReader<byte[]> StdoutChunks => _output.Reader;

        public Task WriteStdinAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        {
            received(System.Text.Encoding.UTF8.GetString(bytes.Span));
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _output.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
