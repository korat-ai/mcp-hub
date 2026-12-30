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

    /// <summary>For the time that has passed. What it waits for still takes real time.</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>How long a new server process may take for the repeated <c>initialize</c>.</summary>
    private static readonly TimeSpan InitializeTimeout = TimeSpan.FromSeconds(60);

    /// <summary>With so many lines that the app has not read, nothing more is taken from it or a new server.</summary>
    private const int MostUnread = 64;

    /// <summary>An app that has just started this program sends its first request at once.</summary>
    private static readonly TimeSpan FirstRequestTimeout = TimeSpan.FromSeconds(2);

    private readonly Channel<(byte[] Line, TimeSpan Came)> _fromApp = Channel.CreateBounded<(byte[], TimeSpan)>(
        new BoundedChannelOptions(64) { SingleReader = true, SingleWriter = true });

    // What was taken out of it without a session. It is for the next one, unless its time is up before.
    private readonly Queue<(byte[] Line, bool Asks, TimeSpan Came)> _waiting = new();
    private long _started;

    // Requests without an answer: the key of the ID, and the ID as the app wrote it. The two
    // directions run at the same time.
    private readonly Dictionary<string, string> _askedByApp = [];
    private readonly HashSet<string> _askedByServer = [];
    private readonly Lock _asked = new();

    // Lines for the app are written one after another, and this is the end of the last one. An app that
    // does not read them holds up only that, and not a request that is in time for the next session.
    private Task _written = Task.CompletedTask;
    private int _unread;
    private Task _logged = Task.CompletedTask;
    private readonly Lock _writing = new();
    private readonly CancellationTokenSource _appGone = new();

    // The app's opening of the MCP session, to repeat to a new server process.
    private (string Key, byte[] Line)? _initialize;
    private byte[]? _initialized;
    private string? _protocolVersion;
    private bool _connected; // at least once

    private TimeSpan Elapsed => Clock.GetElapsedTime(_started);

    /// <summary>Runs until the app closes its end. Returns the exit code.</summary>
    public async Task<int> RunAsync(CancellationToken stop)
    {
        _started = Clock.GetTimestamp();
        using var over = CancellationTokenSource.CreateLinkedTokenSource(stop, _appGone.Token);
        try
        {
            var code = await RunUntilClosedAsync(over.Token);
            await Task.WhenAll(_written, _logged).WaitAsync(stop);
            return code;
        }
        catch (Exception ex) when (_appGone.IsCancellationRequested && ex is IOException or OperationCanceledException)
        {
            stop.ThrowIfCancellationRequested();
            return Closed;
        }
    }

    /// <summary>The exit code when the app closes its end while there is no session, or no longer reads.</summary>
    private int Closed => _connected ? 0 : 1;

    private async Task<int> RunUntilClosedAsync(CancellationToken stop)
    {
        // On its own thread: a console is read without asynchrony.
        _ = Task.Run(() => ReadAppAsync(stop), CancellationToken.None);
        TimeSpan? lost = null;
        string? refusal = null; // what a request hears when its time is up
        while (true)
        {
            var began = Elapsed;
            try
            {
                // The first attempt has no limit: its outcome says what the owner has to do.
                var opened = refusal is null ? await OpenAsync(stop) : await OpenAnsweringAsync(refusal, stop);
                if (opened is not var (session, lines)) return Closed;
                await using var _ = session;
                if (_connected) Log("Connected again.");
                (_connected, lost) = (true, null);
                Pauses.OnConnected();
                await CarryAsync(session, lines, refusal, stop);
                return 0;
            }
            catch (ConnectorException ex)
            {
                lost ??= _connected ? Elapsed : TimeSpan.Zero;
                refusal = $"Still connecting. The last attempt failed: {ex.Message}";
                Log(ex.Message);
                RefuseSent(ex.Message);
                var late = Elapsed - lost > Patience;
                if (ex.Final || (late && !_connected))
                {
                    await AnswerLastAsync(ex.Message, stop);
                    return 1;
                }
                // What came during the attempt gets another one: the owner may have allowed it meanwhile.
                if (late) RefuseWaiting(ex.Message, began);

                var appIsThere = await PauseAsync(ex.Message, stop);
                stop.ThrowIfCancellationRequested();
                if (!appIsThere) return Closed;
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
        string refusal, CancellationToken stop)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var opening = OpenAsync(attempt.Token);
        var appIsThere = false;
        try
        {
            appIsThere = await AnswerDuringAsync(opening, refusal, stop);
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
    /// <param name="refusal">
    /// For requests whose time is up before everything from the time without a session is sent. Null: no limit.
    /// </param>
    private async Task CarryAsync(IServerSession session, LineReader lines, string? refusal, CancellationToken stop)
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var toServer = ToServerAsync(session, refusal, over.Token);
        var toApp = ToAppAsync(lines, over.Token);
        var first = await Task.WhenAny(toServer, toApp);
        over.Cancel();
        await Task.WhenAll(toServer, toApp).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await first;
    }

    private async Task ToServerAsync(IServerSession session, string? refusal, CancellationToken ct)
    {
        byte[]? opening = null;
        while (true)
        {
            TakeFromApp();
            if (refusal is not null) RefuseWaiting(refusal, Elapsed - Patience);
            // Only now: the app can have sent it without a session, and its time can be up.
            if (_protocolVersion is not null && _initialized is { } initialized && initialized != opening)
            {
                await SendAnsweringAsync(opening = initialized);
                continue;
            }
            if (!_waiting.TryDequeue(out var sent)) break;
            var current = NoteFromApp(sent.Line);
            opening = _initialized; // when it was in this line, and not in one that comes while this one is sent
            if (current is not null) await SendAnsweringAsync(current);
        }
        while (await _fromApp.Reader.WaitToReadAsync(ct))
            while (_fromApp.Reader.TryRead(out var sent))
                if (NoteFromApp(sent.Line) is { } current) await session.SendAsync(current, ct);

        // This can take long too, and the others are still in line.
        async Task SendAnsweringAsync(byte[] line)
        {
            var sending = session.SendAsync(line, ct);
            if (refusal is not null) await AnswerDuringAsync(sending, refusal, ct);
            await sending;
        }
    }

    private async Task ToAppAsync(LineReader lines, CancellationToken ct)
    {
        while (true)
        {
            var line = await lines.NextAsync(ct);
            NoteFromServer(line);
            await WriteAsync(line).WaitAsync(ct); // a server must not be faster than the app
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
                    _ = WriteAsync(line);
                    await RoomAsync(stop);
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
        var start = Elapsed;
        var pause = Pauses.OnDisconnect();
        var whenAsked = pause < PauseWhenAsked ? pause : PauseWhenAsked;
        while (!stop.IsCancellationRequested)
        {
            RefuseWaiting(reason, Elapsed - Patience);
            var due = start + (RequestWaits ? whenAsked : pause);
            if (Elapsed >= due) break;
            if (!await ListenAsync(NextEnd < due ? NextEnd : due, stop)) return false;
        }
        return true;
    }

    /// <summary>
    /// Fails requests that have waited long enough, until <paramref name="work"/> has ended. False: the
    /// app closed its end before.
    /// </summary>
    private async Task<bool> AnswerDuringAsync(Task work, string refusal, CancellationToken stop)
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var answering = AnswerAsync();
        await Task.WhenAny(work, answering);
        over.Cancel();
        return await answering; // only then may others read the app's messages

        async Task<bool> AnswerAsync()
        {
            while (!over.IsCancellationRequested)
            {
                RefuseWaiting(refusal, Elapsed - Patience);
                if (!await ListenAsync(NextEnd, over.Token)) return false;
            }
            return true;
        }
    }

    /// <summary>Before the end: an app that has just started this program sends its first request at once.</summary>
    private async Task AnswerLastAsync(string reason, CancellationToken stop)
    {
        var end = Elapsed + FirstRequestTimeout;
        while (!RefuseWaiting(reason, Elapsed) && Elapsed < end && await ListenAsync(end, stop))
            stop.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Takes the next that the app sends, unless the time comes before. False: the app closed its end,
    /// and has not left a request behind.
    /// </summary>
    private async Task<bool> ListenAsync(TimeSpan? until, CancellationToken stop)
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(stop);
        if (until - Elapsed is { } time) over.CancelAfter(time > TimeSpan.Zero ? time : TimeSpan.Zero);
        try
        {
            if (!await _fromApp.Reader.WaitToReadAsync(over.Token))
            {
                if (!RequestWaits) return false;
                await Task.Delay(Timeout.InfiniteTimeSpan, over.Token);
            }
            TakeFromApp();
        }
        catch (OperationCanceledException) { }
        return true;
    }

    private void TakeFromApp()
    {
        while (_fromApp.Reader.TryRead(out var sent))
            _waiting.Enqueue((sent.Line, Array.Exists(Parse(sent.Line), message => message.IsRequest), sent.Came));
    }

    /// <summary>
    /// Takes out what has been waiting since <paramref name="then"/> or longer, so it is never sent, and
    /// fails the requests in it. False: there were none.
    /// </summary>
    private bool RefuseWaiting(string reason, TimeSpan then)
    {
        var ids = new List<string>();
        while (_waiting.TryPeek(out var sent) && sent.Came <= then)
        {
            _waiting.Dequeue();
            NoteFromApp(sent.Line);
            lock (_asked)
                foreach (var message in Parse(sent.Line))
                    if (message.IsRequest && _askedByApp.Remove(message.Key!, out var id)) ids.Add(id);
        }
        Refuse(ids, reason);
        return ids.Count > 0;
    }

    /// <summary>Fails the requests that the lost session has not answered.</summary>
    private void RefuseSent(string reason)
    {
        string[] ids;
        lock (_asked)
        {
            ids = [.. _askedByApp.Values];
            _askedByApp.Clear();
        }
        Refuse(ids, reason);
    }

    /// <summary>Tells the app that these requests will get no answer.</summary>
    private void Refuse(IEnumerable<string> ids, string reason)
    {
        var message = JsonEncodedText.Encode(reason);
        foreach (var id in ids)
            _ = WriteAsync(Encoding.UTF8.GetBytes(
                $$$"""{"jsonrpc":"2.0","id":{{{id}}},"error":{"code":-32000,"message":"{{{message}}}"}}""" + "\n"));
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
            {
                if (line.Length > 0)
                    await _fromApp.Writer.WriteAsync((Encoding.UTF8.GetBytes(line + "\n"), Elapsed), stop);
                await RoomAsync(stop);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // The app is gone, or this program is ending.
        }
        _fromApp.Writer.TryComplete();
    }

    /// <summary>Ends when the line is written. It is written even if nobody waits for that.</summary>
    private Task WriteAsync(byte[] line)
    {
        Interlocked.Increment(ref _unread);
        lock (_writing) return _written = WriteAfterAsync(_written, line);
    }

    /// <summary>Waits for an app that has too much to read. Otherwise it would fill the memory.</summary>
    private Task RoomAsync(CancellationToken ct)
    {
        lock (_writing) return Volatile.Read(ref _unread) < MostUnread ? Task.CompletedTask : _written.WaitAsync(ct);
    }

    private async Task WriteAfterAsync(Task before, byte[] line)
    {
        await before.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            await output.WriteAsync(line);
            await output.FlushAsync(); // the app waits for whole lines
            Interlocked.Decrement(ref _unread);
        }
        catch (IOException)
        {
            _appGone.Cancel(); // it no longer reads
            throw;
        }
    }

    /// <summary>On Linux, .NET writes to stderr only when no line for stdout is being written. So nobody waits here either.</summary>
    private void Log(string text)
    {
        lock (_writing) _logged = LogAfterAsync(_logged, text);
    }

    private async Task LogAfterAsync(Task before, string text)
    {
        await before.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            log.WriteLine($"korat: {text}");
        }
        catch (IOException)
        {
            // Nobody reads it.
        }
    }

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
