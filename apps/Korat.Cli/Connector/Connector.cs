using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Korat.Cli.Util;

namespace Korat.Cli.Connector;

/// <summary>
/// The MCP server that an app starts on this computer. It carries JSON-RPC lines between the
/// app's stdio and a server session elsewhere.
///
/// A computer that sleeps loses its connection, and an app does not start a stdio server again on
/// its own. So a lost session is opened anew: the connector repeats the app's <c>initialize</c> to
/// the new server process and hides the answer. A request that was under way gets an error and is
/// never sent twice, because it may have run. What the old process remembered, such as resource
/// subscriptions, is gone.
/// </summary>
internal sealed class Connector(
    Func<CancellationToken, Task<IServerSession>> open, Stream input, Stream output, TextWriter log)
{
    /// <summary>How long requests wait for a session before they get an error.</summary>
    internal TimeSpan Patience { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>The pauses between two attempts to open a session.</summary>
    internal ReconnectBackoff Pauses { get; init; } = new();

    /// <summary>How long a new server process may take for the repeated <c>initialize</c>.</summary>
    private static readonly TimeSpan InitializeTimeout = TimeSpan.FromSeconds(60);

    /// <summary>An app that has just started this program sends its first request at once.</summary>
    private static readonly TimeSpan FirstRequestTimeout = TimeSpan.FromSeconds(2);

    private readonly Channel<byte[]> _fromApp = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(64) { SingleReader = true, SingleWriter = true });

    // Requests without an answer: the key of the ID, and the ID as the app wrote it. The two
    // directions run at the same time.
    private readonly Dictionary<string, string> _askedByApp = [];
    private readonly HashSet<string> _askedByServer = [];
    private readonly Lock _asked = new();

    // An error for the app can meet a message of the server that is just being opened.
    private readonly SemaphoreSlim _writing = new(1, 1);

    // The app's opening of the MCP session, to repeat to a new server process.
    private (string Key, byte[] Line)? _initialize;
    private byte[]? _initialized;
    private string? _protocolVersion;

    /// <summary>Runs until the app closes its end. Returns the exit code.</summary>
    public async Task<int> RunAsync(CancellationToken stop)
    {
        try
        {
            return await RunUntilClosedAsync(stop);
        }
        catch (AppGoneException)
        {
            return 0;
        }
    }

    private async Task<int> RunUntilClosedAsync(CancellationToken stop)
    {
        // On its own thread: a console is read without asynchrony.
        _ = Task.Run(() => ReadAppAsync(stop), CancellationToken.None);
        var without = Stopwatch.StartNew();
        var connected = false;
        var reason = string.Empty;
        while (true)
        {
            try
            {
                // The first time the app waits for the outcome: it says what the owner has to do.
                var opened = connected
                    ? await OpenAnsweringAsync(reason, Patience - without.Elapsed, stop)
                    : await OpenAsync(stop);
                if (opened is not var (session, lines)) return 0;
                await using var _ = session;
                if (connected) Log("Connected again.");
                connected = true;
                without.Reset();
                Pauses.OnConnected();
                await CarryAsync(session, lines, stop);
                return 0;
            }
            catch (ConnectorException ex)
            {
                without.Start();
                reason = ex.Message;
                Log(ex.Message);
                await FailAsync(ex.Message);
                if (ex.Final || (!connected && without.Elapsed > Patience))
                {
                    await AnswerAsync(ex.Message, FirstRequestTimeout, onlyOne: true, stop);
                    return 1;
                }

                using var pause = CancellationTokenSource.CreateLinkedTokenSource(stop);
                pause.CancelAfter(Pauses.OnDisconnect());
                var appIsThere = await AnswerLaterAsync(ex.Message, Patience - without.Elapsed, pause.Token);
                stop.ThrowIfCancellationRequested();
                if (!appIsThere) return connected ? 0 : 1;
            }
        }
    }

    private async Task<(IServerSession Session, LineReader Lines)?> OpenAsync(CancellationToken ct)
    {
        var session = await open(ct);
        try
        {
            var lines = new LineReader(session);
            await ResumeAsync(session, lines, ct);
            return (session, lines);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Opens a session, which can take minutes, and fails the app's requests meanwhile when
    /// <paramref name="patience"/> is over. Null: the app closed its end.
    /// </summary>
    private async Task<(IServerSession Session, LineReader Lines)?> OpenAnsweringAsync(
        string reason, TimeSpan patience, CancellationToken stop)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stop);
        using var over = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var opening = OpenAsync(attempt.Token);
        var answering = AnswerLaterAsync(reason, patience, over.Token);
        var appIsThere = false;
        try
        {
            await Task.WhenAny(opening, answering);
            over.Cancel();
            // Only then may the session read the app's messages.
            appIsThere = await answering;
        }
        finally
        {
            if (!appIsThere)
            {
                attempt.Cancel();
                await ((Task)opening).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (opening is { IsCompletedSuccessfully: true, Result: var (session, _) }) await session.DisposeAsync();
            }
        }
        return appIsThere ? await opening : null;
    }

    // ── With a session ────────────────────────────────────────────────────────

    /// <summary>Returns when the app has closed its end.</summary>
    private async Task CarryAsync(IServerSession session, LineReader lines, CancellationToken stop)
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var toServer = ToServerAsync(session, over.Token);
        var toApp = ToAppAsync(lines, over.Token);
        var first = await Task.WhenAny(toServer, toApp);
        over.Cancel();
        await Task.WhenAll(toServer, toApp).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await first;
    }

    private async Task ToServerAsync(IServerSession session, CancellationToken ct)
    {
        while (await _fromApp.Reader.WaitToReadAsync(ct))
            while (_fromApp.Reader.TryRead(out var line))
                if (NoteFromApp(line))
                    await session.SendAsync(line, ct);
    }

    private async Task ToAppAsync(LineReader lines, CancellationToken ct)
    {
        while (true)
        {
            var line = await lines.NextAsync(ct);
            NoteFromServer(line);
            await WriteAsync(line, ct);
        }
    }

    private async Task ResumeAsync(IServerSession session, LineReader lines, CancellationToken stop)
    {
        lock (_asked) _askedByServer.Clear();
        if (_initialize is not { } initialize || _protocolVersion is not { } version) return;

        await session.SendAsync(initialize.Line, stop);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(InitializeTimeout);
        try
        {
            while (true)
            {
                var line = await lines.NextAsync(timeout.Token);
                if (Parse(line) is not [{ IsResponse: true } answer] || answer.Key != initialize.Key)
                {
                    NoteFromServer(line);
                    await WriteAsync(line, stop);
                    continue;
                }
                // The app keeps using what the first answer promised.
                if (answer.ProtocolVersion != version)
                    throw new ConnectorException("The server was replaced by one that speaks another version of MCP. Connect the app again.", final: true);
                break;
            }
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            throw new ConnectorException("The new server process did not answer.");
        }
        if (_initialized is not null) await session.SendAsync(_initialized, stop);
    }

    // ── Without a session ─────────────────────────────────────────────────────

    /// <summary>
    /// Leaves the app's messages in the queue, and answers requests with an error once
    /// <paramref name="patience"/> is over. False: the app closed its end.
    /// </summary>
    private async Task<bool> AnswerLaterAsync(string reason, TimeSpan patience, CancellationToken over) =>
        (patience <= TimeSpan.Zero || await WaitAsync(patience, over))
        && await AnswerAsync(reason, Timeout.InfiniteTimeSpan, onlyOne: false, over);

    /// <summary>Waits, and leaves the app's messages in the queue. False: the app closed its end.</summary>
    private async Task<bool> WaitAsync(TimeSpan time, CancellationToken stop)
    {
        var closed = _fromApp.Reader.Completion;
        return await Task.WhenAny(closed, Task.Delay(time, stop)) != closed;
    }

    /// <summary>Answers requests with an error for some time. False: the app closed its end.</summary>
    private async Task<bool> AnswerAsync(string reason, TimeSpan time, bool onlyOne, CancellationToken stop)
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(stop);
        over.CancelAfter(time);
        try
        {
            while (await _fromApp.Reader.WaitToReadAsync(over.Token))
                while (_fromApp.Reader.TryRead(out var line))
                    if (NoteFromApp(line) && await FailAsync(reason) && onlyOne && _fromApp.Reader.Count == 0)
                        return true;
            return false;
        }
        catch (OperationCanceledException)
        {
            return true;
        }
    }

    /// <summary>Tells the app that its open requests will get no answer. False: there were none.</summary>
    private async Task<bool> FailAsync(string reason)
    {
        string[] ids;
        lock (_asked)
        {
            ids = [.. _askedByApp.Values];
            _askedByApp.Clear();
        }
        var message = JsonEncodedText.Encode(reason);
        foreach (var id in ids)
            await WriteAsync(Encoding.UTF8.GetBytes(
                $$$"""{"jsonrpc":"2.0","id":{{{id}}},"error":{"code":-32000,"message":"{{{message}}}"}}""" + "\n"), default);
        return ids.Length > 0;
    }

    // ── Messages ──────────────────────────────────────────────────────────────

    /// <summary>False: the message answers a server process that is gone, so nobody waits for it.</summary>
    private bool NoteFromApp(byte[] line)
    {
        var deliver = true;
        lock (_asked)
        {
            foreach (var message in Parse(line))
            {
                if (message.IsRequest)
                {
                    _askedByApp[message.Key!] = message.Id!;
                    if (message.Method == "initialize")
                        (_initialize, _initialized, _protocolVersion) = ((message.Key!, line), null, null);
                }
                else if (message.IsResponse)
                    deliver = _askedByServer.Remove(message.Key!);
                else if (message.Method == "notifications/initialized")
                    _initialized = line;
            }
        }
        return deliver;
    }

    private void NoteFromServer(byte[] line)
    {
        lock (_asked)
        {
            foreach (var message in Parse(line))
            {
                if (message.IsRequest)
                    _askedByServer.Add(message.Key!);
                else if (message.IsResponse && _askedByApp.Remove(message.Key!) && message.Key == _initialize?.Key)
                    _protocolVersion ??= message.ProtocolVersion;
            }
        }
    }

    /// <param name="Id">The ID as it is written in the message.</param>
    /// <param name="Key">The ID in one spelling, because the other end may write a string differently.</param>
    /// <param name="ProtocolVersion">From the answer to <c>initialize</c>.</param>
    private sealed record Message(string? Method, string? Id, string? Key, string? ProtocolVersion)
    {
        public bool IsRequest => Method is not null && Id is not null;
        public bool IsResponse => Method is null && Id is not null;
    }

    /// <summary>The messages of a line. Older versions of MCP allow several in one array.</summary>
    private static Message[] Parse(byte[] line)
    {
        try
        {
            using var json = JsonDocument.Parse(line);
            return json.RootElement.ValueKind == JsonValueKind.Array
                ? [.. json.RootElement.EnumerateArray().Select(Read)]
                : [Read(json.RootElement)];
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return []; // for the other end to refuse
        }

        static Message Read(JsonElement message)
        {
            JsonElement? id = message.TryGetProperty("id", out var i) && i.ValueKind is JsonValueKind.String or JsonValueKind.Number ? i : null;
            return new(
                Text(message, "method"),
                id?.GetRawText(),
                id is { ValueKind: JsonValueKind.String } text ? "\"" + text.GetString() : id?.GetRawText(),
                message.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
                    ? Text(result, "protocolVersion") : null);
        }

        static string? Text(JsonElement from, string name) =>
            from.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    // ── stdio ─────────────────────────────────────────────────────────────────

    private async Task ReadAppAsync(CancellationToken stop)
    {
        try
        {
            using var reader = new StreamReader(input, new UTF8Encoding(false),
                detectEncodingFromByteOrderMarks: false, bufferSize: 64 * 1024);
            while (await reader.ReadLineAsync(stop) is { } line)
                if (line.Length > 0)
                    await _fromApp.Writer.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), stop);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // The app is gone, or this program is ending.
        }
        _fromApp.Writer.TryComplete();
    }

    private async Task WriteAsync(byte[] line, CancellationToken ct)
    {
        await _writing.WaitAsync(ct);
        try
        {
            await output.WriteAsync(line, ct);
            await output.FlushAsync(ct); // the app waits for whole lines
        }
        catch (IOException)
        {
            throw new AppGoneException();
        }
        finally
        {
            _writing.Release();
        }
    }

    /// <summary>The app no longer reads.</summary>
    private sealed class AppGoneException : Exception;

    private void Log(string text) => log.WriteLine($"korat: {text}");

    /// <summary>Joins the server's output into lines. A lost session leaves no half line with the app.</summary>
    private sealed class LineReader(IServerSession session)
    {
        private readonly Queue<byte[]> _lines = new();
        private readonly MemoryStream _unfinished = new();

        public async Task<byte[]> NextAsync(CancellationToken ct)
        {
            while (true)
            {
                if (_lines.TryDequeue(out var line)) return line;
                Split(await session.ReceiveAsync(ct));
            }
        }

        private void Split(ReadOnlySpan<byte> output)
        {
            for (int end; (end = output.IndexOf((byte)'\n')) >= 0; output = output[(end + 1)..])
            {
                _unfinished.Write(output[..(end + 1)]);
                _lines.Enqueue(_unfinished.ToArray());
                _unfinished.SetLength(0);
            }
            _unfinished.Write(output);
        }
    }
}
