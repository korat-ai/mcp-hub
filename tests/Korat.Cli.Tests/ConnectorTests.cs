using System.Collections.Concurrent;
using System.Diagnostics;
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
        Assert.EndsWith("Not \"allowed\"", error.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal(1, await run.ExitAsync());
        Assert.Contains("Not \"allowed\"", run.Log);
    }

    [Fact]
    public async Task During_a_long_outage_requests_fail_at_once_and_later_ones_work()
    {
        await using var run = new Run(patience: TimeSpan.FromMilliseconds(300));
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
        await using var run = new Run(patience: TimeSpan.FromMilliseconds(500), earlierFailures: 2);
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
        await using var run = new Run(patience: TimeSpan.FromMilliseconds(500), refusal: new("offline"), earlierFailures: 2);
        await run.SayAsync(Initialize);
        Assert.Contains("\"id\":0,\"error\"", await run.HearAsync());
        Assert.Equal(1, run.Attempts);

        run.Refuse(null);
        await run.StartMcpAsync(await run.NextServerAsync());
    }

    [Theory]
    [InlineData(false)] // the request waits already when the hub returns
    [InlineData(true)] // the hub has been away for so long that nobody waits any more
    public async Task A_request_ends_the_pause(bool late)
    {
        await using var run = new Run(earlierFailures: 5, pauseWhenAsked: TimeSpan.FromMilliseconds(100));
        var first = await run.NextServerAsync();
        await run.StartMcpAsync(first);
        run.Refuse(new ConnectorException("the owner has to allow it"));
        first.End("offline");
        await run.LoggedAsync("offline");
        if (late)
        {
            run.PatienceEnds();
            await run.SayAsync("""{"jsonrpc":"2.0","id":1,"method":"ping"}""");
            Assert.Contains("the owner has to allow it", await run.HearAsync());
        }
        else
        {
            await run.SayAsync("""{"jsonrpc":"2.0","id":2,"method":"ping"}""");
            await run.LoggedAsync("the owner has to allow it");
        }

        run.Refuse(null);
        if (late) await run.SayAsync("""{"jsonrpc":"2.0","id":2,"method":"ping"}""");

        var second = await run.NextServerAsync();
        await run.ResumeAsync(second);
        Assert.Contains("\"id\":2", await second.HearAsync());
    }

    /// <summary>The time of a request begins when it comes, also when the attempt has been going on for longer.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)] // then the next attempt is for it
    public async Task A_request_that_comes_during_a_long_attempt_has_its_own_time(bool attemptSucceeds)
    {
        await using var run = new Run(pauseWhenAsked: TimeSpan.FromSeconds(1));
        var first = await run.NextServerAsync();
        await run.StartMcpAsync(first);
        if (!attemptSucceeds) run.Refuse(new ConnectorException("the owner has to allow it"));
        var hub = new TaskCompletionSource();
        run.Hold(hub.Task);
        first.End("offline");
        await run.AttemptedAsync(2);
        run.PatienceEnds();
        await run.SayAsync("""{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        await Task.Delay(TimeSpan.FromMilliseconds(200)); // until the connector has it
        hub.SetResult();
        if (!attemptSucceeds)
        {
            await run.LoggedAsync("the owner has to allow it");
            run.Refuse(null);
        }

        var second = await run.NextServerAsync();
        await run.ResumeAsync(second);
        Assert.Contains("\"id\":1", await second.HearAsync());
        second.Say("""{"jsonrpc":"2.0","id":1,"result":{}}""");
        Assert.Contains("\"id\":1,\"result\"", await run.HearAsync()); // and no error before
    }

    /// <summary>
    /// The app does not read the error of the first request. Meanwhile the time of the second one ends,
    /// and the new server answers before the time of the third one does.
    /// </summary>
    [Fact]
    public async Task An_app_that_is_slow_to_read_holds_up_neither_the_next_session_nor_the_clock()
    {
        await using var run = new Run(patience: TimeSpan.FromSeconds(6), appReadsAtOnce: false);
        var first = await run.NextServerAsync();
        await run.StartMcpAsync(first);
        first.End("offline");
        var second = await run.NextServerAsync();
        Assert.Equal(Initialize, await second.HearAsync());
        var read = new TaskCompletionSource();
        run.HoldLog(read.Task); // as on Linux while a line for the app is being written
        // Together, so their time also ends together.
        await run.SayAsync("""
            {"jsonrpc":"2.0","id":1,"method":"ping"}
            {"jsonrpc":"2.0","id":2,"method":"ping"}
            """);
        await run.UnreadAsync();
        // The time of the third one begins only now, so a slow computer does not use it up.
        await run.SayAsync("""{"jsonrpc":"2.0","id":3,"method":"ping"}""");
        await Task.Delay(TimeSpan.FromSeconds(1));
        const string note = """{"jsonrpc":"2.0","method":"notifications/message","params":{"level":"info","data":"ready"}}""";
        second.Say(note);
        second.Say(InitializeAnswer);

        // All this before the app reads anything.
        Assert.Equal(Initialized, await second.HearAsync());
        Assert.Contains("\"id\":3", await second.HearAsync());
        second.Say("""{"jsonrpc":"2.0","id":3,"result":{}}""");
        read.SetResult();

        Assert.Contains("\"id\":1,\"error\"", await run.HearAsync());
        Assert.Contains("\"id\":2,\"error\"", await run.HearAsync());
        Assert.Equal(note, await run.HearAsync());
        Assert.Contains("\"id\":3,\"result\"", await run.HearAsync());
        await run.SayAsync("""{"jsonrpc":"2.0","id":4,"method":"ping"}""");
        Assert.Contains("\"id\":4", await second.HearAsync());
    }

    /// <summary>
    /// The new server has answered, but it takes long over one message. The time of the requests behind that
    /// one still counts, also when they come only then.
    /// </summary>
    [Theory]
    [InlineData("notifications/initialized", false)]
    [InlineData("notifications/initialized", true)]
    [InlineData("tools/call", false)]
    [InlineData("tools/call", true)]
    public async Task The_time_of_requests_counts_until_the_new_server_has_what_was_in_line(string held, bool inTime)
    {
        await using var run = new Run(patience: inTime ? null : TimeSpan.FromSeconds(2));
        var first = await run.NextServerAsync();
        await run.StartMcpAsync(first);
        first.End("offline");
        var second = await run.NextServerAsync();
        Assert.Equal(Initialize, await second.HearAsync());
        var taken = new TaskCompletionSource();
        second.Hold(taken.Task, held);
        if (held == "tools/call") await run.SayAsync("""{"jsonrpc":"2.0","id":6,"method":"tools/call"}""");
        await run.SayAsync("""{"jsonrpc":"2.0","id":7,"method":"ping"}""");
        second.Say(InitializeAnswer);
        Assert.Equal(Initialized, await second.HearAsync());
        if (held == "tools/call") Assert.Contains("\"id\":6", await second.HearAsync());
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        await run.SayAsync("""{"jsonrpc":"2.0","id":8,"method":"ping"}""");
        if (inTime)
            await Task.Delay(TimeSpan.FromMilliseconds(300));
        else
            foreach (var id in new[] { 7, 8 }) Assert.Contains($"\"id\":{id},\"error\"", await run.HearAsync());

        taken.SetResult();
        if (inTime)
            foreach (var id in new[] { 7, 8 }) Assert.Contains($"\"id\":{id}", await second.HearAsync());
        await run.SayAsync("""{"jsonrpc":"2.0","id":9,"method":"ping"}""");
        Assert.Contains("\"id\":9", await second.HearAsync());
        // The one that was under way has no limit.
        var last = held == "tools/call" ? 6 : 9;
        second.Say($$$"""{"jsonrpc":"2.0","id":{{{last}}},"result":{}}""");
        Assert.Contains($"\"id\":{last},\"result\"", await run.HearAsync());
    }

    /// <summary>
    /// The session was lost before the app had said that it is ready. It says so while the new server takes
    /// long over an earlier request.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_new_server_hears_that_the_app_is_ready_even_if_it_says_so_during_the_handover(bool inTime)
    {
        await using var run = new Run(patience: inTime ? null : TimeSpan.FromSeconds(2));
        var first = await run.NextServerAsync();
        await run.SayAsync(Initialize);
        await first.HearAsync();
        first.Say(InitializeAnswer);
        await run.HearAsync();
        first.End("offline");
        var second = await run.NextServerAsync();
        Assert.Equal(Initialize, await second.HearAsync());
        var taken = new TaskCompletionSource();
        second.Hold(taken.Task, "ping");
        await run.SayAsync("""{"jsonrpc":"2.0","id":6,"method":"ping"}""");
        second.Say(InitializeAnswer);
        Assert.Contains("\"id\":6", await second.HearAsync());
        await run.SayAsync(Initialized);
        await run.SayAsync("""{"jsonrpc":"2.0","id":7,"method":"tools/list"}""");
        if (inTime)
            await Task.Delay(TimeSpan.FromMilliseconds(300));
        else
            Assert.Contains("\"id\":7,\"error\"", await run.HearAsync());

        taken.SetResult();
        Assert.Equal(Initialized, await second.HearAsync());
        if (inTime) Assert.Contains("\"id\":7", await second.HearAsync());
        await run.SayAsync("""{"jsonrpc":"2.0","id":9,"method":"tools/list"}""");
        Assert.Contains("\"id\":9", await second.HearAsync());
    }

    [Fact]
    public async Task An_app_that_sends_and_does_not_read_is_held_up()
    {
        const int count = 400;
        await using var run = new Run(patience: TimeSpan.Zero, appReadsAtOnce: false);
        var first = await run.NextServerAsync();
        run.Hold(new TaskCompletionSource().Task);
        await run.StartMcpAsync(first, end: "offline");
        var saying = Task.Run(async () =>
        {
            for (var i = 1; i <= count; i++)
                await run.SayAsync($$$"""{"jsonrpc":"2.0","id":{{{i}}},"method":"ping","params":{"text":"{{{new string('x', 10_000)}}}"}}""");
        });
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.False(saying.IsCompleted);

        for (var i = 1; i <= count; i++) Assert.Contains($"\"id\":{i},\"error\"", await run.HearAsync());
        await saying;
    }

    [Fact]
    public async Task An_error_that_nobody_reads_does_not_prevent_a_stop()
    {
        await using var run = new Run(patience: TimeSpan.Zero, appReadsAtOnce: false);
        await run.StartMcpAsync(await run.NextServerAsync(), end: "offline");
        await run.SayAsync("""{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        run.Stop();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(run.ExitAsync);
    }

    [Fact]
    public async Task The_new_server_hears_what_opens_the_session_even_if_it_came_while_there_was_none()
    {
        await using var run = new Run(patience: TimeSpan.FromMilliseconds(200));
        var first = await run.NextServerAsync();
        await run.SayAsync(Initialize);
        await first.HearAsync();
        first.Say(InitializeAnswer);
        await run.HearAsync();
        var hub = new TaskCompletionSource();
        run.Hold(hub.Task);
        first.End("offline");
        await run.LoggedAsync("offline"); // from now on, nothing is sent to the first server
        await run.SayAsync(Initialized);
        await run.SayAsync("""{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        Assert.Contains("\"id\":1,\"error\"", await run.HearAsync());
        hub.SetResult();

        var second = await run.NextServerAsync();
        Assert.Equal(Initialize, await second.HearAsync());
        second.Say(InitializeAnswer);
        Assert.Equal(Initialized, await second.HearAsync());
    }

    /// <summary>
    /// Older versions of MCP allow several messages in one array. The new server gets the one that opens
    /// the session again, but not the request that came with it.
    /// </summary>
    [Theory]
    [InlineData("its time was up")]
    [InlineData("its time was up when the hub was back")]
    [InlineData("it was under way")]
    [InlineData("it was answered")]
    public async Task A_request_is_not_repeated_because_it_came_together_with_the_opening(string before)
    {
        const string batch = $$"""[{{Initialized}},{"jsonrpc":"2.0","id":7,"method":"ping"}]""";
        var slow = before == "its time was up when the hub was back";
        var patience = TimeSpan.FromSeconds(slow ? 2 : 1);
        var hub = new TaskCompletionSource();
        var clock = slow ? new ManualClock(Deadline) : null;
        var pauses = clock is null ? null : new ReconnectBackoff(() =>
        {
            // OnConnected runs after the second initialize answer, before the waiting lines are sent.
            if (hub.Task.IsCompleted) clock.Elapse(patience);
            return clock.GetUtcNow();
        });
        var input = slow ? new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1)) : null;
        await using var run = new Run(patience, appReadsAtOnce: !slow, input: input, clock: clock, pauses: pauses,
            pauseWhenAsked: slow ? TimeSpan.Zero : null);
        var first = await run.NextServerAsync();
        await run.SayAsync(Initialize).WaitAsync(Deadline);
        await first.HearAsync();
        first.Say(InitializeAnswer);
        await run.HearAsync();
        run.Hold(hub.Task);
        if (before is "it was under way" or "it was answered")
        {
            await run.SayAsync(batch);
            Assert.Equal(batch, await first.HearAsync());
        }
        if (before == "it was answered")
        {
            first.Say("""[{"jsonrpc":"2.0","id":7,"result":{}}]""");
            Assert.Contains("\"id\":7,\"result\"", await run.HearAsync());
        }
        first.End("offline");
        await run.LoggedAsync("offline");
        if (slow)
        {
            await run.SayAsync("""{"jsonrpc":"2.0","id":1,"method":"ping"}""").WaitAsync(Deadline);
            // With the clock stopped, only this request can end the reconnect pause.
            await run.AttemptedAsync(2);
            clock!.Elapse(patience);
        }
        if (before.StartsWith("its time was up")) await run.SayAsync(batch).WaitAsync(Deadline);
        if (slow)
        {
            // The input pipe accepts this empty line only on the read after the batch was timestamped.
            await run.SayAsync("").WaitAsync(Deadline);
            await run.UnreadAsync(); // leave the first error in the output pipe throughout reopening
        }
        else if (before != "it was answered") Assert.Contains("\"id\":7,\"error\"", await run.HearAsync());

        hub.SetResult();
        var second = await run.NextServerAsync();
        Assert.Equal(Initialize, await second.HearAsync());
        second.Say(InitializeAnswer);
        Assert.Equal(Initialized, await second.HearAsync());
        if (slow)
        {
            Assert.Contains("\"id\":1,\"error\"", await run.HearAsync());
            Assert.Contains("\"id\":7,\"error\"", await run.HearAsync());
        }

        const string next = """{"jsonrpc":"2.0","id":8,"method":"ping"}""";
        await run.SayAsync(next).WaitAsync(Deadline);
        Assert.Equal(next, await second.HearAsync());
        second.Say("""{"jsonrpc":"2.0","id":8,"result":{}}""");
        Assert.Contains("\"id\":8,\"result\"", await run.HearAsync());
    }

    [Fact]
    public async Task A_request_goes_on_without_an_answer_for_the_old_server_process_that_came_with_it()
    {
        await using var run = new Run();
        var first = await run.NextServerAsync();
        await run.StartMcpAsync(first);
        first.Say("""{"jsonrpc":"2.0","id":7,"method":"sampling/createMessage"}""");
        await run.HearAsync();
        first.End("gone");
        var second = await run.NextServerAsync();
        await run.ResumeAsync(second);

        await run.SayAsync("""[{"jsonrpc":"2.0","id":3,"method":"ping"},{"jsonrpc":"2.0","id":7,"result":{"secret":true}}]""");
        Assert.Equal("""[{"jsonrpc":"2.0","id":3,"method":"ping"}]""", await second.HearAsync());
    }

    [Fact]
    public async Task Pauses_grow_and_a_waiting_request_shortens_the_long_ones()
    {
        await using var quiet = new Run(refusal: new("offline"));
        await using var asked = new Run(refusal: new("offline"));
        for (var id = 1; id <= 10; id++) await asked.SayAsync($$"""{"jsonrpc":"2.0","id":{{id}},"method":"ping"}""");
        await Task.WhenAll(quiet.AttemptedAsync(4), asked.AttemptedAsync(5));

        // Each pause lasts at least as long as here. An upper limit is only for the one that would be 8 seconds.
        Assert.All(quiet.Gaps.Zip([1, 2, 4]), pause => Assert.True(pause.First.TotalSeconds >= pause.Second, $"{pause}"));
        Assert.All(asked.Gaps.Zip([1, 2, 3, 3]), pause => Assert.True(pause.First.TotalSeconds >= pause.Second, $"{pause}"));
        Assert.InRange(asked.Gaps[3].TotalSeconds, 3, 7);
    }

    [Fact]
    public async Task Many_requests_cause_few_attempts()
    {
        var shortest = TimeSpan.FromMilliseconds(300);
        await using var run = new Run(patience: TimeSpan.FromSeconds(1), earlierFailures: 5, pauseWhenAsked: shortest);
        var first = await run.NextServerAsync();
        await run.StartMcpAsync(first);
        run.Refuse(new ConnectorException("no network"));
        first.End("offline");
        await run.LoggedAsync("offline");
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        var (attempts, time) = (run.Attempts, Stopwatch.StartNew());

        for (var id = 1; id <= 10; id++) await run.SayAsync($$"""{"jsonrpc":"2.0","id":{{id}},"method":"ping"}""");
        for (var id = 1; id <= 10; id++) Assert.Contains("no network", await run.HearAsync());
        for (var id = 11; id <= 15; id++) // each only after the answer to the one before
        {
            await run.SayAsync($$"""{"jsonrpc":"2.0","id":{{id}},"method":"ping"}""");
            Assert.Contains("no network", await run.HearAsync());
        }

        Assert.InRange(run.Attempts - attempts, 5, (int)(1 + time.Elapsed / shortest));
    }

    /// <summary>The first attempt fails at once, the second one takes long.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Before_the_first_session_a_slow_attempt_does_not_keep_requests_waiting_either(bool inTime)
    {
        await using var run = new Run(patience: inTime ? null : TimeSpan.FromMilliseconds(500), refusal: new("offline"),
            earlierFailures: 2, pauseWhenAsked: TimeSpan.FromMilliseconds(100));
        await run.LoggedAsync("offline");
        var hub = new TaskCompletionSource();
        run.Hold(hub.Task);
        await run.SayAsync(Initialize);
        await run.AttemptedAsync(2);
        if (!inTime)
        {
            Assert.Contains("\"id\":0,\"error\"", await run.HearAsync());
            await run.SayAsync("""{"jsonrpc":"2.0","id":1,"method":"ping"}""");
            Assert.Contains("\"id\":1,\"error\"", await run.HearAsync());
        }

        run.Refuse(null);
        hub.SetResult();

        // What got an error is never sent, and what waited is sent once.
        var server = await run.NextServerAsync();
        var next = inTime ? Initialize : Initialize.Replace("\"id\":0", "\"id\":2");
        if (!inTime) await run.SayAsync(next);
        Assert.Equal(next, await server.HearAsync());
        await run.SayAsync("""{"jsonrpc":"2.0","id":3,"method":"ping"}""");
        Assert.Contains("\"id\":3", await server.HearAsync());
    }

    [Fact]
    public async Task The_first_attempt_may_take_long_because_its_outcome_says_what_the_owner_has_to_do()
    {
        var hub = new TaskCompletionSource();
        await using var run = new Run(patience: TimeSpan.FromMilliseconds(100), hold: hub.Task);
        await run.SayAsync(Initialize);
        await Task.Delay(TimeSpan.FromSeconds(1));
        hub.SetResult();

        var server = await run.NextServerAsync();
        Assert.Equal(Initialize, await server.HearAsync());
        server.Say(InitializeAnswer);
        Assert.Equal(InitializeAnswer, await run.HearAsync());
    }

    [Fact]
    public async Task A_stop_during_a_pause_starts_no_new_attempt()
    {
        await using var run = new Run(refusal: new("offline"), earlierFailures: 2);
        await run.LoggedAsync("offline");
        run.Stop();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(run.ExitAsync);
        Assert.Equal(1, run.Attempts);
    }

    [Fact]
    public async Task A_new_session_that_is_slow_to_open_does_not_keep_requests_waiting()
    {
        await using var run = new Run(patience: TimeSpan.FromMilliseconds(300));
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_app_that_closes_after_a_request_still_gets_the_reason(bool final)
    {
        var hub = new TaskCompletionSource();
        await using var run = new Run(patience: TimeSpan.FromMilliseconds(500), refusal: new("Not allowed", final),
            pauseWhenAsked: TimeSpan.FromMilliseconds(100), hold: hub.Task);
        await run.SayAsync(Initialize);
        await run.CloseAppAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(200)); // the first attempt is not given up
        hub.SetResult();

        Assert.Contains("Not allowed", await run.HearAsync());
        Assert.Equal(1, await run.ExitAsync());
    }

    [Fact]
    public async Task An_app_that_closes_during_a_later_attempt_still_learns_that_none_succeeded()
    {
        await using var run = new Run(patience: TimeSpan.FromMilliseconds(500), refusal: new("Not allowed"),
            pauseWhenAsked: TimeSpan.FromMilliseconds(100));
        await run.LoggedAsync("Not allowed");
        run.Hold(new TaskCompletionSource().Task); // the next attempt does not end
        await run.SayAsync(Initialize);
        await run.AttemptedAsync(2);
        await run.CloseAppAsync();

        Assert.Contains("Not allowed", await run.HearAsync());
        Assert.Equal(1, await run.ExitAsync());
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task An_app_that_no_longer_reads_gets_the_same_exit_code_as_one_that_has_closed(bool hadSession, int code)
    {
        await using var run = new Run(patience: TimeSpan.FromMilliseconds(200), refusal: hadSession ? null : new("Not allowed"));
        if (hadSession) await run.StartMcpAsync(await run.NextServerAsync(), end: "offline");
        else await run.LoggedAsync("Not allowed");
        run.Hold(new TaskCompletionSource().Task);
        await run.StopReadingAsync();
        await run.SayAsync("""{"jsonrpc":"2.0","id":1,"method":"ping"}""");

        Assert.Equal(code, await run.ExitAsync());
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
        private static readonly TimeSpan DefaultPatience = TimeSpan.FromSeconds(20);
        private readonly AdvancedClock _time = new();
        private readonly Pipe _toConnector;
        private readonly Pipe _toApp;
        private readonly StreamReader _heard;
        private readonly HeldWriter _log = new();
        private readonly Channel<Server> _servers = Channel.CreateUnbounded<Server>();
        private readonly CancellationTokenSource _stop = new();
        private readonly Task<int> _running;
        private readonly ConcurrentQueue<TimeSpan> _attempts = new();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private volatile ConnectorException? _refusal;
        private volatile Task _hold;

        /// <param name="refusal">What the first attempt gets. It starts here, so a later <see cref="Refuse"/> can miss it.</param>
        /// <param name="earlierFailures">Make the pauses longer: after two the next takes 4 seconds, after five 30.</param>
        /// <param name="pauseWhenAsked">How soon a request may bring about the next attempt.</param>
        /// <param name="hold">Holds up the attempts, as <see cref="Hold"/> does.</param>
        /// <param name="appReadsAtOnce">Otherwise a line is written only when the app has read the one before.</param>
        public Run(TimeSpan? patience = null, ConnectorException? refusal = null, int earlierFailures = 0,
            TimeSpan? pauseWhenAsked = null, Task? hold = null, bool appReadsAtOnce = true,
            Pipe? input = null, TimeProvider? clock = null, ReconnectBackoff? pauses = null)
        {
            _toConnector = input ?? new();
            _toApp = appReadsAtOnce ? new() : new(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
            _hold = hold ?? Task.CompletedTask;
            pauses ??= new ReconnectBackoff();
            for (var i = 0; i < earlierFailures; i++) pauses.OnDisconnect();
            _refusal = refusal;
            _heard = new StreamReader(_toApp.Reader.AsStream());
            _running = Task.Run(() => new Connector.Connector(
                async ct =>
                {
                    _attempts.Enqueue(_clock.Elapsed);
                    ct.ThrowIfCancellationRequested();
                    await _hold.WaitAsync(ct);
                    if (_refusal is { } refusal) throw refusal;
                    var server = new Server();
                    _servers.Writer.TryWrite(server);
                    return server;
                }, _toConnector.Reader.AsStream(), _toApp.Writer.AsStream(), TextWriter.Synchronized(_log))
            {
                Patience = patience ?? DefaultPatience,
                Clock = clock ?? _time,
                Pauses = pauses,
                PauseWhenAsked = pauseWhenAsked ?? TimeSpan.FromSeconds(3),
            }.RunAsync(_stop.Token));
        }

        public string Log => _log.ToString();
        /// <summary>How often the connector tried to open a session.</summary>
        public int Attempts => _attempts.Count;
        /// <summary>The times between the beginnings of two attempts.</summary>
        public TimeSpan[] Gaps => [.. _attempts.Zip(_attempts.Skip(1), (one, next) => next - one)];
        public void Refuse(ConnectorException? refusal) => _refusal = refusal;
        public void Hold(Task until) => _hold = until;
        public void HoldLog(Task until) => _log.Until = until;
        public Task<Server> NextServerAsync() => _servers.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        public async Task SayAsync(string line) => await _toConnector.Writer.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
        public async Task<string> HearAsync() => (await _heard.ReadLineAsync().WaitAsync(Deadline))!;

        /// <summary>Waits until there is a line for the app, and leaves it unread.</summary>
        public async Task UnreadAsync()
        {
            var line = await _toApp.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
            _toApp.Reader.AdvanceTo(line.Buffer.Start, line.Buffer.Start);
        }

        public async Task CloseAppAsync() => await _toConnector.Writer.CompleteAsync();
        /// <summary>The next line for the app cannot be written.</summary>
        public async Task StopReadingAsync() => await _toApp.Reader.CompleteAsync(new IOException("The app no longer reads."));
        public void Stop() => _stop.Cancel();
        /// <summary>
        /// The default patience passes at once. A request that comes afterwards has all of it, so a slow computer does not use it up.
        /// </summary>
        public void PatienceEnds() => _time.Advance(DefaultPatience);
        public Task<int> ExitAsync() => _running.WaitAsync(Deadline);

        public async Task LoggedAsync(string text)
        {
            using var deadline = new CancellationTokenSource(Deadline);
            while (!Log.Contains(text)) await Task.Delay(5, deadline.Token);
        }

        public async Task AttemptedAsync(int times)
        {
            using var deadline = new CancellationTokenSource(Deadline);
            while (Attempts < times) await Task.Delay(5, deadline.Token);
        }

        /// <summary>A new server process hears the opening of the MCP session again.</summary>
        public async Task ResumeAsync(Server server)
        {
            Assert.Equal(Initialize, await server.HearAsync());
            server.Say(InitializeAnswer);
            Assert.Equal(Initialized, await server.HearAsync());
        }

        /// <param name="end">The session is lost afterwards, and the connector has noticed.</param>
        public async Task StartMcpAsync(Server server, string? end = null)
        {
            await SayAsync(Initialize);
            await server.HearAsync();
            server.Say(InitializeAnswer);
            Assert.Equal(InitializeAnswer, await HearAsync());
            await SayAsync(Initialized);
            await server.HearAsync();
            if (end is null) return;
            server.End(end);
            await LoggedAsync(end);
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            await ((Task)_running).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _stop.Dispose();
        }
    }

    /// <summary>The real time, and what a test has added to it.</summary>
    private sealed class AdvancedClock : TimeProvider
    {
        private long _added;
        public override long GetTimestamp() => base.GetTimestamp() + Interlocked.Read(ref _added);
        public void Advance(TimeSpan time) => Interlocked.Add(ref _added, (long)(time.TotalSeconds * TimestampFrequency));
    }

    private sealed class HeldWriter : StringWriter
    {
        public volatile Task Until = Task.CompletedTask;

        public override void WriteLine(string? value)
        {
            Until.Wait(Deadline);
            base.WriteLine(value);
        }
    }

    private sealed class Server : IServerSession
    {
        private readonly Channel<string> _heard = Channel.CreateUnbounded<string>();
        private readonly Channel<byte[]> _said = Channel.CreateUnbounded<byte[]>();

        private (Task Until, string What) _hold = (Task.CompletedTask, "");

        public bool Disposed { get; private set; }
        /// <summary>It hears messages with this text, but the connector has not sent them before that.</summary>
        public void Hold(Task until, string what) => _hold = (until, what);
        public void Say(byte[] bytes) => _said.Writer.TryWrite(bytes);
        public void Say(string line) => Say(Encoding.UTF8.GetBytes(line + "\n"));
        public void End(string reason) => _said.Writer.TryComplete(new ConnectorException(reason));
        public Task<string> HearAsync() => _heard.Reader.ReadAsync().AsTask().WaitAsync(Deadline);

        public Task SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            var text = Encoding.UTF8.GetString(bytes.Span);
            Assert.EndsWith("\n", text);
            _heard.Writer.TryWrite(text[..^1]);
            return text.Contains(_hold.What) ? _hold.Until.WaitAsync(ct) : Task.CompletedTask;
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
