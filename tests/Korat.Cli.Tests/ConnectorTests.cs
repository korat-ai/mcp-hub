using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Korat.Cli.Connector;
using Korat.Cli.Util;

namespace Korat.Cli.Tests;

/// <summary>
/// The connector between an app's stdio and server sessions that come and go. Encryption has its
/// own tests; here a session is a pair of queues.
/// </summary>
public sealed class ConnectorTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);
    private const string Initialize = """{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""";
    private const string InitializeAnswer = """{"jsonrpc":"2.0","id":0,"result":{"protocolVersion":"2025-06-18","capabilities":{}}}""";
    private const string Initialized = """{"jsonrpc":"2.0","method":"notifications/initialized"}""";

    [Fact]
    public async Task Lines_go_both_ways_however_the_output_is_cut()
    {
        await using var run = new Run();
        var server = await run.NextServerAsync();
        await run.SayAsync("""{"jsonrpc":"2.0","id":"ü","method":"ping"}""");
        Assert.Equal("""{"jsonrpc":"2.0","id":"ü","method":"ping"}""", await server.HearAsync());

        var output = Encoding.UTF8.GetBytes("{\"a\":\"ü\"}\n{\"b\":1}\n{\"c\"");
        foreach (var piece in output.Chunk(6)) server.Say(piece);
        server.Say(":2}\n"u8.ToArray());

        Assert.Equal(["{\"a\":\"ü\"}", "{\"b\":1}", "{\"c\":2}"], [await run.HearAsync(), await run.HearAsync(), await run.HearAsync()]);
    }

    [Fact]
    public async Task The_end_of_the_app_ends_the_session()
    {
        await using var run = new Run();
        var server = await run.NextServerAsync();
        await run.CloseAppAsync();

        Assert.Equal(0, await run.ExitAsync());
        Assert.True(server.Disposed);
    }

    [Fact]
    public async Task A_lost_session_is_opened_again_and_the_app_only_sees_its_request_fail()
    {
        await using var run = new Run();
        var first = await run.NextServerAsync();
        await run.StartMcpAsync(first);
        await run.SayAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/call"}""");
        await first.HearAsync();
        first.Say("{\"half\":"u8.ToArray());
        first.End("asleep");

        var error = JsonDocument.Parse(await run.HearAsync()).RootElement;
        Assert.Equal(1, error.GetProperty("id").GetInt32());
        Assert.Equal("asleep", error.GetProperty("error").GetProperty("message").GetString());

        // The new server process hears the opening again. Its answer is not shown to the app.
        var second = await run.NextServerAsync();
        Assert.Equal(Initialize, await second.HearAsync());
        second.Say(InitializeAnswer);
        Assert.Equal(Initialized, await second.HearAsync());

        await run.SayAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        Assert.Contains("\"id\":2", await second.HearAsync()); // and not the call that may have run
        second.Say("""{"jsonrpc":"2.0","id":2,"result":{}}""");
        Assert.Equal("""{"jsonrpc":"2.0","id":2,"result":{}}""", await run.HearAsync());
    }

    [Fact]
    public async Task An_answer_for_the_old_server_process_does_not_reach_the_new_one()
    {
        await using var run = new Run();
        var first = await run.NextServerAsync();
        await run.StartMcpAsync(first);
        first.Say("""{"jsonrpc":"2.0","id":7,"method":"sampling/createMessage"}""");
        await run.HearAsync();
        first.End("gone");
        var second = await run.NextServerAsync();
        await second.HearAsync();
        second.Say(InitializeAnswer);
        await second.HearAsync();

        await run.SayAsync("""{"jsonrpc":"2.0","id":7,"result":{"secret":true}}""");
        await run.SayAsync("""{"jsonrpc":"2.0","id":3,"method":"ping"}""");

        Assert.Contains("\"id\":3", await second.HearAsync());
    }

    [Fact]
    public async Task A_new_server_with_another_protocol_version_ends_the_connector()
    {
        await using var run = new Run();
        var first = await run.NextServerAsync();
        await run.StartMcpAsync(first);
        first.End("upgraded");
        var second = await run.NextServerAsync();
        await second.HearAsync();
        second.Say(InitializeAnswer.Replace("2025-06-18", "2024-11-05"));

        Assert.Equal(1, await run.ExitAsync());
        Assert.Contains("another version of MCP", run.Log);
    }

    [Theory]
    [InlineData(true)] // for example a wrong key
    [InlineData(false)] // for example no network, for longer than an app should wait
    public async Task Without_a_session_the_app_gets_the_reason_and_the_connector_ends(bool final)
    {
        await using var run = new Run(patience: TimeSpan.FromSeconds(1), refusal: new("Not \"allowed\"", final));
        await run.SayAsync(Initialize);

        var error = JsonDocument.Parse(await run.HearAsync()).RootElement;
        Assert.Equal(0, error.GetProperty("id").GetInt32());
        Assert.Equal("Not \"allowed\"", error.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal(1, await run.ExitAsync());
        Assert.Contains("Not \"allowed\"", run.Log);
    }

    [Fact]
    public async Task During_a_long_outage_requests_fail_at_once_and_later_ones_work()
    {
        await using var run = new Run(patience: TimeSpan.Zero);
        var first = await run.NextServerAsync();
        await run.StartMcpAsync(first);
        run.Refuse(new ConnectorException("offline"));
        first.End("offline");
        await run.SayAsync("""{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        Assert.Contains("offline", await run.HearAsync());

        run.Refuse(null);
        var second = await run.NextServerAsync();
        await second.HearAsync();
        second.Say(InitializeAnswer);
        await second.HearAsync();
        await run.LoggedAsync("Connected again.");
        await run.SayAsync("""{"jsonrpc":"2.0","id":2,"method":"ping"}""");
        Assert.Contains("\"id\":2", await second.HearAsync());
    }

    [Fact]
    public async Task A_pause_between_two_attempts_does_not_hold_up_the_error()
    {
        await using var run = new Run(patience: TimeSpan.FromMilliseconds(500), longPause: true);
        var first = await run.NextServerAsync();
        await run.StartMcpAsync(first);
        run.Refuse(new ConnectorException("offline"));
        first.End("offline");
        await run.SayAsync("""{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        Assert.Contains("\"id\":1,\"error\"", await run.HearAsync());
        await run.SayAsync("""{"jsonrpc":"2.0","id":2,"method":"ping"}""");
        Assert.Contains("\"id\":2,\"error\"", await run.HearAsync());
        Assert.Equal(1, run.Attempts);

        run.Refuse(null);
        var second = await run.NextServerAsync();
        await second.HearAsync();
        second.Say(InitializeAnswer);
        Assert.Equal(Initialized, await second.HearAsync());
        await run.LoggedAsync("Connected again.");
        await run.SayAsync("""{"jsonrpc":"2.0","id":3,"method":"ping"}""");
        Assert.Contains("\"id\":3", await second.HearAsync());
        second.Say("""{"jsonrpc":"2.0","id":3,"result":{}}""");
        Assert.Contains("\"id\":3,\"result\"", await run.HearAsync());
    }

    /// <summary>The attempts go on, but an app that still waits for its first answer hears by then why it has none.</summary>
    [Fact]
    public async Task A_pause_before_the_first_session_does_not_hold_up_the_error_either()
    {
        await using var run = new Run(patience: TimeSpan.FromMilliseconds(500), refusal: new("offline"), longPause: true);
        await run.SayAsync(Initialize);
        Assert.Contains("\"id\":0,\"error\"", await run.HearAsync());
        Assert.Equal(1, run.Attempts);

        run.Refuse(null);
        await run.StartMcpAsync(await run.NextServerAsync());
    }

    [Fact]
    public async Task A_stop_during_a_pause_starts_no_new_attempt()
    {
        await using var run = new Run(refusal: new("offline"), longPause: true);
        await run.LoggedAsync("offline");
        run.Stop();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(run.ExitAsync);
        Assert.Equal(1, run.Attempts);
    }

    [Fact]
    public async Task A_new_session_that_is_slow_to_open_does_not_keep_requests_waiting()
    {
        await using var run = new Run(patience: TimeSpan.Zero);
        var first = await run.NextServerAsync();
        await run.StartMcpAsync(first);
        var hub = new TaskCompletionSource();
        run.Hold(hub.Task);
        first.End("offline");

        // The hub takes its time, and then so does the new server process.
        await run.SayAsync("""{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        Assert.Contains("\"id\":1,\"error\"", await run.HearAsync());
        hub.SetResult();
        var second = await run.NextServerAsync();
        await second.HearAsync();
        await run.SayAsync("""{"jsonrpc":"2.0","id":2,"method":"ping"}""");
        Assert.Contains("\"id\":2,\"error\"", await run.HearAsync());

        second.Say(InitializeAnswer);
        Assert.Equal(Initialized, await second.HearAsync());
        await run.LoggedAsync("Connected again.");
        await run.SayAsync("""{"jsonrpc":"2.0","id":3,"method":"ping"}""");
        Assert.Contains("\"id\":3", await second.HearAsync());
        second.Say("""{"jsonrpc":"2.0","id":3,"result":{}}""");
        Assert.Contains("\"id\":3,\"result\"", await run.HearAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_app_that_closes_while_a_session_is_being_opened_is_not_kept(bool hubAnswered)
    {
        await using var run = new Run();
        var first = await run.NextServerAsync();
        await run.StartMcpAsync(first);
        if (!hubAnswered) run.Hold(new TaskCompletionSource().Task);
        first.End("offline");
        var second = hubAnswered ? await run.NextServerAsync() : null;
        await run.CloseAppAsync();

        Assert.Equal(0, await run.ExitAsync());
        Assert.True(first.Disposed);
        Assert.True(second?.Disposed ?? true);
    }

    [Fact]
    public async Task Text_that_is_not_json_is_left_to_the_two_ends()
    {
        await using var run = new Run();
        var server = await run.NextServerAsync();
        await run.SayAsync("[1, 2");
        Assert.Equal("[1, 2", await server.HearAsync());
        server.Say("""{"id":"\ud800"} oops""");
        Assert.Equal("""{"id":"\ud800"} oops""", await run.HearAsync());
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private sealed class Run : IAsyncDisposable
    {
        private readonly Pipe _toConnector = new();
        private readonly Pipe _toApp = new();
        private readonly StreamReader _heard;
        private readonly StringWriter _log = new();
        private readonly Channel<Server> _servers = Channel.CreateUnbounded<Server>();
        private readonly CancellationTokenSource _stop = new();
        private readonly Task<int> _running;
        private int _attempts;
        private volatile ConnectorException? _refusal;
        private volatile Task _hold = Task.CompletedTask;

        /// <param name="refusal">What the first attempt gets. It starts here, so a later <see cref="Refuse"/> can miss it.</param>
        /// <param name="longPause">The first pause takes four seconds instead of one.</param>
        public Run(TimeSpan? patience = null, ConnectorException? refusal = null, bool longPause = false)
        {
            var pauses = new ReconnectBackoff();
            if (longPause)
                while (pauses.OnDisconnect() < TimeSpan.FromSeconds(2)) { }
            _refusal = refusal;
            _heard = new StreamReader(_toApp.Reader.AsStream());
            _running = Task.Run(() => new Connector.Connector(
                async ct =>
                {
                    Interlocked.Increment(ref _attempts);
                    ct.ThrowIfCancellationRequested();
                    await _hold.WaitAsync(ct);
                    if (_refusal is { } refusal) throw refusal;
                    var server = new Server();
                    _servers.Writer.TryWrite(server);
                    return server;
                }, _toConnector.Reader.AsStream(), _toApp.Writer.AsStream(), TextWriter.Synchronized(_log))
            { Patience = patience ?? TimeSpan.FromSeconds(20), Pauses = pauses }.RunAsync(_stop.Token));
        }

        public string Log => _log.ToString();
        /// <summary>How often the connector tried to open a session.</summary>
        public int Attempts => Volatile.Read(ref _attempts);
        public void Refuse(ConnectorException? refusal) => _refusal = refusal;
        public void Hold(Task until) => _hold = until;
        public Task<Server> NextServerAsync() => _servers.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        public async Task SayAsync(string line) => await _toConnector.Writer.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
        public async Task<string> HearAsync() => (await _heard.ReadLineAsync().WaitAsync(Deadline))!;
        public async Task CloseAppAsync() => await _toConnector.Writer.CompleteAsync();
        public void Stop() => _stop.Cancel();
        public Task<int> ExitAsync() => _running.WaitAsync(Deadline);

        public async Task LoggedAsync(string text)
        {
            using var deadline = new CancellationTokenSource(Deadline);
            while (!Log.Contains(text)) await Task.Delay(5, deadline.Token);
        }

        public async Task StartMcpAsync(Server server)
        {
            await SayAsync(Initialize);
            await server.HearAsync();
            server.Say(InitializeAnswer);
            Assert.Equal(InitializeAnswer, await HearAsync());
            await SayAsync(Initialized);
            await server.HearAsync();
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            await ((Task)_running).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _stop.Dispose();
        }
    }

    private sealed class Server : IServerSession
    {
        private readonly Channel<string> _heard = Channel.CreateUnbounded<string>();
        private readonly Channel<byte[]> _said = Channel.CreateUnbounded<byte[]>();

        public bool Disposed { get; private set; }
        public void Say(byte[] bytes) => _said.Writer.TryWrite(bytes);
        public void Say(string line) => Say(Encoding.UTF8.GetBytes(line + "\n"));
        public void End(string reason) => _said.Writer.TryComplete(new ConnectorException(reason));
        public Task<string> HearAsync() => _heard.Reader.ReadAsync().AsTask().WaitAsync(Deadline);

        public Task SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            var text = Encoding.UTF8.GetString(bytes.Span);
            Assert.EndsWith("\n", text);
            _heard.Writer.TryWrite(text[..^1]);
            return Task.CompletedTask;
        }

        public async Task<byte[]> ReceiveAsync(CancellationToken ct)
        {
            try { return await _said.Reader.ReadAsync(ct); }
            catch (ChannelClosedException ex) { throw ex.InnerException!; }
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
