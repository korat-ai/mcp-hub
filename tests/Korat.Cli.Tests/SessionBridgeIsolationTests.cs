using System.ComponentModel;
using System.Threading.Channels;
using Google.Protobuf;
using Korat.Cli.Commands;
using Korat.Cli.Mcp;
using Korat.Relay.V1;

namespace Korat.Cli.Tests;

/// <summary>
/// One dispatch loop serves every session of a runtime, in both <c>korat service run</c> and
/// <c>korat up</c>. Whatever one MCP server does, the message that follows must still be handled.
/// </summary>
public sealed class SessionBridgeIsolationTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static readonly ByteString Request = ByteString.CopyFromUtf8("{\"id\":1}\n");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_server_that_cannot_start_ends_only_its_own_session(bool serviceMode)
    {
        await using var bridge = new Fixture(serviceMode);
        bridge.Launch["broken"] = () => throw new Win32Exception(2, "No such file or directory");

        await bridge.FrameAsync("a", "broken");
        Assert.Equal("a", await bridge.NextClosedAsync());

        await bridge.FrameAsync("b", "healthy");
        Assert.Equal(Request, await bridge.Server("healthy").NextInputAsync());
        Assert.Equal(1, bridge.Sessions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_server_that_does_not_read_its_input_does_not_hold_up_the_others(bool serviceMode)
    {
        await using var bridge = new Fixture(serviceMode);
        bridge.Launch["stuck"] = () => new Server { Write = _ => Task.Delay(Timeout.Infinite) };

        await bridge.FrameAsync("a", "stuck");
        await bridge.FrameAsync("a", "stuck");
        await bridge.FrameAsync("b", "healthy");
        Assert.Equal(Request, await bridge.Server("healthy").NextInputAsync());
    }

    [Fact]
    public async Task Input_queued_for_a_stuck_server_is_bounded()
    {
        await using var bridge = new Fixture();
        bridge.Launch["stuck"] = () => new Server { Write = _ => Task.Delay(Timeout.Infinite) };
        var largest = ByteString.CopyFrom(new byte[16 * 1024 * 1024]);

        await bridge.FrameAsync("a", "stuck", largest);
        await bridge.FrameAsync("a", "stuck", largest);
        Assert.Equal(1, bridge.Sessions);
        await bridge.FrameAsync("a", "stuck", largest);

        Assert.Equal("a", await bridge.NextClosedAsync());
        Assert.Equal(0, bridge.Sessions);
        await bridge.FrameAsync("b", "healthy");
        Assert.Equal(Request, await bridge.Server("healthy").NextInputAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_server_that_is_slow_to_stop_does_not_hold_up_the_others(bool serviceMode)
    {
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var bridge = new Fixture(serviceMode);
        bridge.Launch["slow"] = () => new Server { Stop = () => stopped.Task };
        await bridge.FrameAsync("a", "slow");

        await bridge.CloseAsync("a");
        await bridge.FrameAsync("b", "healthy");
        Assert.Equal(Request, await bridge.Server("healthy").NextInputAsync());

        // Leaving the loop does not mean forgetting the process: a full stop still waits for it.
        var shutdown = bridge.Bridge.ShutdownAllAsync();
        await bridge.Server("healthy").Stopped.WaitAsync(Deadline);
        Assert.False(shutdown.IsCompleted);
        stopped.SetResult();
        await shutdown.WaitAsync(Deadline);
    }

    [Fact]
    public async Task A_request_that_arrived_before_the_close_still_reaches_the_server()
    {
        var firstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var bridge = new Fixture();
        bridge.Launch["slow"] = () => new Server { Write = _ => firstWrite.Task };
        var last = ByteString.CopyFromUtf8("{\"id\":2}\n");

        await bridge.FrameAsync("a", "slow");
        await bridge.FrameAsync("a", "slow", last);
        await bridge.CloseAsync("a");
        var server = bridge.Server("slow");
        Assert.Equal(Request, await server.NextInputAsync());
        Assert.False(server.Stopped.IsCompleted);
        firstWrite.SetResult();

        Assert.Equal(last, await server.NextInputAsync());
        await server.Stopped.WaitAsync(Deadline);
    }

    [Fact]
    public async Task A_server_that_exits_ends_its_session_after_its_last_output()
    {
        await using var bridge = new Fixture();
        await bridge.FrameAsync("a", "healthy");
        var server = bridge.Server("healthy");

        server.Output.TryWrite("bye"u8.ToArray());
        server.Output.Complete();

        Assert.Equal("a", await bridge.NextClosedAsync());
        Assert.Equal(["bye"], bridge.Sent);
        await server.Stopped.WaitAsync(Deadline);
        Assert.Equal(0, bridge.Sessions);
    }

    [Fact]
    public async Task A_server_that_exits_before_its_launch_returns_is_still_cleaned_up()
    {
        await using var bridge = new Fixture();
        bridge.Launch["gone"] = () =>
        {
            var server = new Server();
            server.Output.Complete();
            return server;
        };

        await bridge.FrameAsync("a", "gone");

        Assert.Equal("a", await bridge.NextClosedAsync());
        await bridge.Server("gone").Stopped.WaitAsync(Deadline);
    }

    [Fact]
    public async Task Output_of_a_session_that_is_ending_is_not_sent()
    {
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var bridge = new Fixture();
        bridge.Launch["slow"] = () => new Server { Stop = () => stopped.Task };
        await bridge.FrameAsync("a", "slow");
        await bridge.CloseAsync("a");

        var server = bridge.Server("slow");
        server.Output.TryWrite("late"u8.ToArray());
        server.Output.Complete();
        stopped.SetResult();
        await server.Drained.WaitAsync(Deadline);

        Assert.Empty(bridge.Sent);
    }

    private sealed class Fixture : ISessionBridgeGateway, IAsyncDisposable
    {
        private readonly bool _serviceMode;
        private readonly Channel<string> _closed = Channel.CreateUnbounded<string>();
        private readonly Dictionary<string, Server> _servers = [];
        private readonly List<string> _sent = [];

        public Fixture(bool serviceMode = true)
        {
            _serviceMode = serviceMode;
            var names = new[] { "broken", "gone", "healthy", "slow", "stuck" };
            Bridge = new SessionBridge(this,
                names.ToDictionary(name => name, name => new McpServerSpec(name, name, "")),
                launch: spec => _servers[spec.DisplayName] =
                    Launch.TryGetValue(spec.DisplayName, out var launch) ? launch() : new Server());
        }

        public SessionBridge Bridge { get; }
        public Dictionary<string, Func<Server>> Launch { get; } = [];
        public int Sessions => Bridge.ActiveSessionCount;
        public string[] Sent { get { lock (_sent) return [.. _sent]; } }

        public Server Server(string name) => _servers[name];
        public Task<string> NextClosedAsync() => _closed.Reader.ReadAsync().AsTask().WaitAsync(Deadline);

        public Task FrameAsync(string session, string server, ByteString? bytes = null) => DispatchAsync(new()
        {
            Frame = new() { SessionId = session, McpServerId = server, Ciphertext = bytes ?? Request }
        });

        public Task CloseAsync(string session) => DispatchAsync(new() { CloseSession = new() { SessionId = session } });

        private Task DispatchAsync(GatewayToNodeMessage message) => (_serviceMode
            ? ServiceCommand.DispatchMessageAsync(null!, Bridge, null!, new LocalIdentity(), message, default)
            : UpCommand.DispatchMessageAsync(Bridge, new LocalIdentity(), message, default)).WaitAsync(Deadline);

        public Task SendCloseSessionAsync(string sessionId, string reason, CancellationToken ct = default)
        {
            _closed.Writer.TryWrite(sessionId);
            return Task.CompletedTask;
        }

        public Task SendFrameAsync(string sessionId, ReadOnlyMemory<byte> ciphertext, ulong sequenceNumber,
            string direction, CancellationToken cancellationToken = default)
        {
            lock (_sent) _sent.Add(ByteString.CopyFrom(ciphertext.Span).ToStringUtf8());
            return Task.CompletedTask;
        }

        public Task SendE2eKeyAnswerAsync(string sessionId, uint version, string curve, byte[] pubKey,
            byte[] confirmTag, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SendE2eFrameAsync(string sessionId, ReadOnlyMemory<byte> wirePayload, ulong sequenceNumber,
            string direction, FrameMetadata meta, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async ValueTask DisposeAsync() => await Bridge.DisposeAsync().AsTask().WaitAsync(Deadline * 2);
    }

    private sealed class Server : IMcpServerProcess
    {
        private readonly Channel<byte[]> _output = Channel.CreateUnbounded<byte[]>();
        private readonly Channel<ByteString> _input = Channel.CreateUnbounded<ByteString>();
        private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Func<ByteString, Task> Write { get; init; } = _ => Task.CompletedTask;
        public Func<Task> Stop { get; init; } = () => Task.CompletedTask;
        public ChannelWriter<byte[]> Output => _output.Writer;
        public ChannelReader<byte[]> StdoutChunks => _output.Reader;
        public Task Drained => _output.Reader.Completion;
        public Task Stopped => _stopped.Task;

        public Task<ByteString> NextInputAsync() => _input.Reader.ReadAsync().AsTask().WaitAsync(Deadline);

        public Task WriteStdinAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        {
            if (_stopped.Task.IsCompleted) throw new InvalidOperationException("stopped");
            var input = ByteString.CopyFrom(bytes.Span);
            _input.Writer.TryWrite(input);
            return Write(input);
        }

        public async ValueTask DisposeAsync()
        {
            await Stop();
            _output.Writer.TryComplete();
            _stopped.TrySetResult();
        }
    }
}
