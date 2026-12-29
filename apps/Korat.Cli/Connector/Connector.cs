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
///
/// Without a session, a request brings the next attempt forward and waits for it, but not longer than
/// <see cref="Patience"/>. When the session was lost just now, it also outlasts attempts that fail.
/// </summary>
internal sealed class Connector(
    Func<CancellationToken, Task<IServerSession>> open, Stream input, Stream output, TextWriter log)
{
    /// <summary>How long requests wait for a session before they get an error.</summary>
    internal TimeSpan Patience { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>The pauses between two attempts to open a session while no request is waiting.</summary>
    internal ReconnectBackoff Pauses { get; init; } = new();

    /// <summary>The longest pause while a request is waiting. <see cref="Pauses"/> starts with shorter ones.</summary>
    internal TimeSpan PauseWhenAsked { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>How long a new server process may take for the repeated <c>initialize</c>.</summary>
    private static readonly TimeSpan InitializeTimeout = TimeSpan.FromSeconds(60);

    /// <summary>An app that has just started this program sends its first request at once.</summary>
    private static readonly TimeSpan FirstRequestTimeout = TimeSpan.FromSeconds(2);

    private readonly Channel<(byte[] Line, TimeSpan Came)> _fromApp = Channel.CreateBounded<(byte[], TimeSpan)>(
        new BoundedChannelOptions(64) { SingleReader = true, SingleWriter = true });

    // What was taken out of it without a session. It is for the next one, unless its time is up before.
    private readonly Queue<(byte[] Line, bool Asks, TimeSpan Came)> _waiting = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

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
        var connected = false;
        TimeSpan? lost = null;
        var reason = string.Empty;
        while (true)
        {
            var began = _clock.Elapsed;
            try
            {
                // The first attempt has no limit: its outcome says what the owner has to do.
                var opened = lost is null ? await OpenAsync(stop) : await OpenAnsweringAsync(reason, stop);
                if (opened is not var (session, lines)) return 0;
                await using var _ = session;
                // Decided once, at this moment: an app that does not read its errors can have held up the clock.
                TakeFromApp();
                var tooLate = lost is null ? [] : TakeBack(_clock.Elapsed - Patience);
                if (connected) Log("Connected again.");
                (connected, lost) = (true, null);
                Pauses.OnConnected();
                await CarryAsync(session, lines, tooLate, reason, stop);
                return 0;
            }
            catch (ConnectorException ex)
            {
                lost ??= connected ? _clock.Elapsed : TimeSpan.Zero;
                reason = ex.Message;
                Log(ex.Message);
                await AnswerWaitingAsync(ex.Message, TimeSpan.MinValue); // only what the lost session had
                var late = _clock.Elapsed - lost > Patience;
                if (ex.Final || (late && !connected))
                {
                    await AnswerLastAsync(ex.Message, stop);
                    return 1;
                }
                // What came during the attempt gets another one: the owner may have allowed it meanwhile.
                if (late) await AnswerWaitingAsync(ex.Message, began);

                var appIsThere = await PauseAsync(ex.Message, stop);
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
    /// Opens a session, which can take minutes, and meanwhile fails the app's requests that have waited
    /// long enough. Null: the app closed its end.
    /// </summary>
    private async Task<(IServerSession Session, LineReader Lines)?> OpenAnsweringAsync(
        string reason, CancellationToken stop)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stop);
        using var over = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var opening = OpenAsync(attempt.Token);
        var answering = AnswerMeanwhileAsync($"Still connecting. The last attempt failed: {reason}", over.Token);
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
    /// <param name="tooLate">Requests that are not sent any more. Nobody waits until the app has read that.</param>
    private async Task CarryAsync(
        IServerSession session, LineReader lines, string[] tooLate, string reason, CancellationToken stop)
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var toServer = ToServerAsync(session, over.Token);
        var toApp = ToAppAsync(lines, tooLate, reason, over.Token);
        var first = await Task.WhenAny(toServer, toApp);
        over.Cancel();
        await Task.WhenAll(toServer, toApp).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await first;
    }

    private async Task ToServerAsync(IServerSession session, CancellationToken ct)
    {
        // Not before: until now, the app can have sent it without a session, and its time can be up.
        if (_protocolVersion is not null && _initialized is { } initialized) await session.SendAsync(initialized, ct);
        while (_waiting.TryDequeue(out var sent))
            await PassOnAsync(sent.Line);
        while (await _fromApp.Reader.WaitToReadAsync(ct))
            while (_fromApp.Reader.TryRead(out var sent))
                await PassOnAsync(sent.Line);

        async Task PassOnAsync(byte[] line)
        {
            if (NoteFromApp(line) is { } current) await session.SendAsync(current, ct);
        }
    }

    private async Task ToAppAsync(LineReader lines, string[] tooLate, string reason, CancellationToken ct)
    {
        await RefuseAsync(tooLate, reason);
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
    }

    // ── Without a session ─────────────────────────────────────────────────────

    private bool RequestWaits => _waiting.Any(sent => sent.Asks);

    /// <summary>When the time of the first waiting message is up.</summary>
    private TimeSpan? NextEnd => _waiting.TryPeek(out var first) ? first.Came + Patience : null;

    /// <summary>
    /// Waits until the next attempt is due. A request brings it forward. False: the app closed its end.
    /// </summary>
    private async Task<bool> PauseAsync(string reason, CancellationToken stop)
    {
        var start = _clock.Elapsed;
        var pause = Pauses.OnDisconnect();
        var whenAsked = pause < PauseWhenAsked ? pause : PauseWhenAsked;
        while (!stop.IsCancellationRequested)
        {
            await AnswerWaitingAsync(reason, _clock.Elapsed - Patience);
            var due = start + (RequestWaits ? whenAsked : pause);
            if (_clock.Elapsed >= due) break;
            if (!await ListenAsync(NextEnd < due ? NextEnd : due, stop)) return false;
        }
        return true;
    }

    /// <summary>Answers requests that have waited long enough. False: the app closed its end.</summary>
    private async Task<bool> AnswerMeanwhileAsync(string reason, CancellationToken over)
    {
        while (!over.IsCancellationRequested)
        {
            await AnswerWaitingAsync(reason, _clock.Elapsed - Patience);
            if (!await ListenAsync(NextEnd, over)) return false;
        }
        return true;
    }

    /// <summary>Before the end: an app that has just started this program sends its first request at once.</summary>
    private async Task AnswerLastAsync(string reason, CancellationToken stop)
    {
        var end = _clock.Elapsed + FirstRequestTimeout;
        while (!await AnswerWaitingAsync(reason, _clock.Elapsed) && _clock.Elapsed < end && await ListenAsync(end, stop))
            stop.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Takes what the app sends, until it is a request or the time has come. False: the app closed its end,
    /// and has not left a request behind.
    /// </summary>
    private async Task<bool> ListenAsync(TimeSpan? until, CancellationToken stop)
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(stop);
        if (until - _clock.Elapsed is { } time) over.CancelAfter(time > TimeSpan.Zero ? time : TimeSpan.Zero);
        try
        {
            do
            {
                if (await _fromApp.Reader.WaitToReadAsync(over.Token)) continue;
                if (!RequestWaits) return false;
                await Task.Delay(Timeout.InfiniteTimeSpan, over.Token);
            }
            while (!TakeFromApp());
        }
        catch (OperationCanceledException) { }
        return true;
    }

    /// <summary>Takes everything that has come. False: there is no request in it.</summary>
    private bool TakeFromApp()
    {
        var asked = false;
        while (_fromApp.Reader.TryRead(out var sent))
        {
            var asks = Array.Exists(Parse(sent.Line), message => message.IsRequest);
            _waiting.Enqueue((sent.Line, asks, sent.Came));
            asked |= asks;
        }
        return asked;
    }

    /// <summary>
    /// Takes out what has been waiting since <paramref name="then"/> or longer, so it is never sent.
    /// Returns the IDs of all open requests, which now need an error.
    /// </summary>
    private string[] TakeBack(TimeSpan then)
    {
        while (_waiting.TryPeek(out var sent) && sent.Came <= then)
            NoteFromApp(_waiting.Dequeue().Line);
        lock (_asked)
        {
            string[] ids = [.. _askedByApp.Values];
            _askedByApp.Clear();
            return ids;
        }
    }

    /// <summary>Fails requests as <see cref="TakeBack"/> describes. False: there were none.</summary>
    private Task<bool> AnswerWaitingAsync(string reason, TimeSpan then) => RefuseAsync(TakeBack(then), reason);

    /// <summary>Tells the app that these requests will get no answer. False: there were none.</summary>
    private async Task<bool> RefuseAsync(string[] ids, string reason)
    {
        var message = JsonEncodedText.Encode(reason);
        foreach (var id in ids)
            await WriteAsync(Encoding.UTF8.GetBytes(
                $$$"""{"jsonrpc":"2.0","id":{{{id}}},"error":{"code":-32000,"message":"{{{message}}}"}}""" + "\n"), default);
        return ids.Length > 0;
    }

    // ── Messages ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Returns what the server is to get: all of it except answers for a server process that is gone,
    /// because nobody waits for them. Null: nothing.
    /// </summary>
    private byte[]? NoteFromApp(byte[] line)
    {
        var messages = Parse(line);
        lock (_asked)
        {
            var current = Array.FindAll(messages, Note);
            if (current.Length == messages.Length) return line;
            if (current.Length == 0) return null;
            var texts = current.Select(message => Encoding.UTF8.GetString(message.Line).TrimEnd());
            return Encoding.UTF8.GetBytes($"[{string.Join(',', texts)}]\n");
        }

        bool Note(Message message)
        {
            if (message.IsResponse) return _askedByServer.Remove(message.Key!);
            if (message.IsRequest)
            {
                _askedByApp[message.Key!] = message.Id!;
                if (message.Method == "initialize")
                    (_initialize, _initialized, _protocolVersion) = ((message.Key!, message.Line), null, null);
            }
            else if (message.Method == "notifications/initialized")
                _initialized = message.Line;
            return true;
        }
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
    /// <param name="Line">The message alone, also when it came together with others.</param>
    private sealed record Message(string? Method, string? Id, string? Key, string? ProtocolVersion, byte[] Line)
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
                ? [.. json.RootElement.EnumerateArray().Select(message => Read(message, Encoding.UTF8.GetBytes(message.GetRawText() + "\n")))]
                : [Read(json.RootElement, line)];
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return []; // for the other end to refuse
        }

        static Message Read(JsonElement message, byte[] line)
        {
            JsonElement? id = message.TryGetProperty("id", out var i) && i.ValueKind is JsonValueKind.String or JsonValueKind.Number ? i : null;
            return new(
                Text(message, "method"),
                id?.GetRawText(),
                id is { ValueKind: JsonValueKind.String } text ? "\"" + text.GetString() : id?.GetRawText(),
                message.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
                    ? Text(result, "protocolVersion") : null,
                line);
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
                    await _fromApp.Writer.WriteAsync((Encoding.UTF8.GetBytes(line + "\n"), _clock.Elapsed), stop);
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
