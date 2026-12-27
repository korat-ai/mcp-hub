using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Korat.Cli.Connector;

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
        await using var run = new Run(patience: TimeSpan.FromSeconds(1));
        run.Refuse(new ConnectorException("Not \"allowed\"", final));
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
        await run.SayAsync("""{"jsonrpc":"2.0","id":2,"method":"ping"}""");
        Assert.Contains("\"id\":2", await second.HearAsync());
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
        private volatile ConnectorException? _refusal;

        public Run(TimeSpan? patience = null)
        {
            _heard = new StreamReader(_toApp.Reader.AsStream());
            _running = Task.Run(() => new Connector.Connector(
                _ =>
                {
                    if (_refusal is { } refusal) throw refusal;
                    var server = new Server();
                    _servers.Writer.TryWrite(server);
                    return Task.FromResult<IServerSession>(server);
                }, _toConnector.Reader.AsStream(), _toApp.Writer.AsStream(), TextWriter.Synchronized(_log))
            { Patience = patience ?? TimeSpan.FromSeconds(20) }.RunAsync(_stop.Token));
        }

        public string Log => _log.ToString();
        public void Refuse(ConnectorException? refusal) => _refusal = refusal;
        public Task<Server> NextServerAsync() => _servers.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        public async Task SayAsync(string line) => await _toConnector.Writer.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
        public async Task<string> HearAsync() => (await _heard.ReadLineAsync().WaitAsync(Deadline))!;
        public async Task CloseAppAsync() => await _toConnector.Writer.CompleteAsync();
        public Task<int> ExitAsync() => _running.WaitAsync(Deadline);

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
