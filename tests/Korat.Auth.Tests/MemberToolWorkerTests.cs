using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Mcp.Http;
using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using static Korat.Cloud.Gateways.HttpMcpProxyGrain;

namespace Korat.Auth.Tests;

public sealed class MemberToolWorkerTests
{
    private readonly MemberToolWorkers _registry = new();
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UnixEpoch);
    private readonly Guid _activation = Guid.NewGuid();
    private readonly Guid _version = Guid.NewGuid();

    private static ConsumerExecution Execution(string session) =>
        new(new SessionId(session), new ConnectionId("client"), new TaskCompletionSource().Task);

    private MemberHttpExecutionBinding Pin(ConsumerExecution execution) =>
        new(execution.SessionId.Value, execution.ExecutionId, execution.ConnectionId.Value, "handle",
            Guid.NewGuid(), Guid.NewGuid(), "consumer", _activation, _version, "grant", "space",
            "server", McpServerTransports.HttpCloud, Guid.NewGuid(), "digest");

    private MemberToolWorkers.Worker Open(string session, string grant = "grant",
        Guid? activation = null, Guid? version = null, bool recorded = true)
    {
        var worker = new MemberToolWorkers.Worker(_registry);
        var execution = Execution(session);
        worker.Bind(Pin(execution) with { GrantId = grant, ActivationId = activation ?? _activation,
            ActivationVersion = version ?? _version }, execution, "server");
        if (recorded) worker.RecordStream(worker.BeginStream());
        return worker;
    }

    private MemberToolWorkerStamp Read(MemberToolWorkers.Worker worker, string session) =>
        Assert.IsType<MemberToolWorkerStamp>(worker.Read(session, "client", _activation, "grant", new(_clock)));

    [Fact]
    public void Requires_original_execution_exact_scope_and_live_notification_window()
    {
        var worker = new MemberToolWorkers.Worker(_registry);
        var execution = Execution("a");
        var pin = Pin(execution);
        var window = new NotificationWindow(_clock);
        MemberToolWorkerStamp? Lookup() => worker.Read("a", "client", _activation, "grant", window);

        worker.RecordStream(worker.BeginStream());
        Assert.Null(Lookup());
        worker.Bind(pin, Execution("a"), "server");
        worker.Bind(pin, execution, "other");
        worker.Bind(pin with { ActivationVersion = Guid.Empty }, execution, "server");
        Assert.Null(Lookup());
        worker.CloseStream();
        worker.Bind(pin, execution, "server");
        var other = Execution("b");
        worker.Bind(Pin(other), other, "server");
        Assert.Null(Lookup());
        var stream = worker.BeginStream();
        Assert.Null(Lookup());
        worker.RecordStream(stream);
        var stamp = Read(worker, "a");
        Assert.Equal(execution.ExecutionId, stamp.ExecutionId);
        Assert.Equal(stream, stamp.StreamId);
        Assert.Equal(_version, stamp.ActivationVersion);
        Assert.NotEqual(Guid.Empty, stamp.ChangeVersion);
        Assert.Null(worker.Read("b", "client", _activation, "grant", window));
        Assert.Null(worker.Read("a", "other", _activation, "grant", window));
        Assert.Null(worker.Read("a", "client", Guid.NewGuid(), "grant", window));
        Assert.Null(worker.Read("a", "client", _activation, "other", window));
        Assert.Null(worker.Read("a", "client", _activation, "grant", null));
        _clock.Advance(MemberDispatchProtocol.Lifetime);
        Assert.Null(Lookup());
    }

    [Fact]
    public void WitnessRequiresExactBindingAndLiveWorker()
    {
        var worker = Open("a");
        var original = Read(worker, "a");
        var evidence = new MemberToolDispatchStamp("server", "a", "client", "consumer", _activation,
            "grant", "read_runbook", original);
        var window = new NotificationWindow(_clock);
        bool Matches(MemberToolDispatchStamp candidate) => worker.Matches(candidate, window);
        Assert.True(Matches(evidence));
        Assert.False(Matches(evidence with { ServerId = "other" }));
        Assert.False(Matches(evidence with { SessionId = "b" }));
        Assert.False(Matches(evidence with { ConnectionId = "other" }));
        Assert.False(Matches(evidence with { ConsumerId = "other" }));
        Assert.False(Matches(evidence with { ActivationId = Guid.NewGuid() }));
        Assert.False(Matches(evidence with { GrantId = "other" }));
        Assert.False(Matches(evidence with { Worker = original with { ExecutionId = Guid.NewGuid() } }));
        Assert.False(Matches(evidence with { Worker = original with { StreamId = Guid.NewGuid() } }));
        Assert.False(Matches(evidence with { Worker = original with { ChangeVersion = Guid.NewGuid() } }));
        Assert.False(Matches(evidence with { Worker = original with { ActivationVersion = Guid.NewGuid() } }));
        Assert.False(worker.Matches(evidence, null));

        var call = HttpMcpMessage.Request(9, "tools/call", new { name = "read_runbook" });
        Assert.True(MemberToolWorkers.IsSelectedCall(call, evidence));
        Assert.False(MemberToolWorkers.IsSelectedCall(call, evidence with { ToolName = "another_tool" }));
        Assert.False(MemberToolWorkers.IsSelectedCall(HttpMcpMessage.Request(9, "initialize"), evidence));
        Assert.False(MemberToolWorkers.IsSelectedCall(HttpMcpMessage.Request(9, "tools/call", new { name = 23 }), evidence));
        Assert.False(MemberToolWorkers.IsSelectedCall(HttpMcpMessage.Parse(
            """{"jsonrpc":"2.0","method":"tools/call","params":{"name":"read_runbook"}}"""), evidence));
        Assert.False(MemberToolWorkers.IsSelectedCall(HttpMcpMessage.Parse(
            """{"id":9,"jsonrpc":"1.0","method":"tools/call","params":{"name":"read_runbook"}}"""), evidence));
        Assert.False(MemberToolWorkers.IsSelectedCall(HttpMcpMessage.Parse(
            """{"id":{},"jsonrpc":"2.0","method":"tools/call","params":{"name":"read_runbook"}}"""), evidence));

        Open("c", grant: "unrelated").ReceiveChange(HttpMethod.Get);
        Assert.True(Matches(evidence));
        Open("b").ReceiveChange(HttpMethod.Get);
        Assert.False(Matches(evidence));

        var fresh = evidence with { Worker = Read(worker, "a") };
        Assert.True(Matches(fresh));
        worker.RecordStream(worker.BeginStream());
        Assert.False(Matches(fresh));
        fresh = fresh with { Worker = Read(worker, "a") };
        _clock.Advance(MemberDispatchProtocol.Lifetime);
        Assert.False(Matches(fresh));
        worker.Stop();
        Assert.False(Open("a").Matches(fresh, new(_clock)));
    }

    [Fact]
    public async Task WitnessedPostsIsolateChangesBetweenGrants()
    {
        var first = Open("a");
        var sibling = Open("b");
        var other = Open("c", grant: "independent");
        var window = new NotificationWindow(_clock);
        var permission = new TaskCompletionSource<Func<bool>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var local = new HttpDispatchTests.RecordingTransport();
        var independent = new HttpDispatchTests.RecordingTransport();
        using var primary = HttpDispatchTests.CreateClient(local, _ => permission.Task);
        using var neighbor = HttpDispatchTests.CreateClient(independent, _ => permission.Task);

        Task<HttpMcpMessage> Start(HttpMcpClient client, MemberToolWorkers.Worker worker, string session, string grant)
        {
            var stamp = Assert.IsType<MemberToolWorkerStamp>(worker.Read(session, "client", _activation, grant, window));
            var evidence = new MemberToolDispatchStamp("server", session, "client", "consumer", _activation,
                grant, "get_runbook", stamp);
            var request = HttpMcpMessage.Request(session, "tools/call", new { name = evidence.ToolName });
            return client.SendWitnessedAsync(request, null, 4096,
                worker.ObserveDispatch(() => worker.Matches(evidence, window)), default);
        }

        var stale = Start(primary, first, "a", "grant");
        var unaffected = Start(neighbor, other, "c", "independent");
        Assert.Empty(local.Attempts);
        Assert.Empty(independent.Attempts);
        sibling.ReceiveChange(HttpMethod.Get);
        permission.SetResult(() => true);
        await Assert.ThrowsAsync<HttpMcpToolChangedException>(() => stale.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("c", (await unaffected.WaitAsync(TimeSpan.FromSeconds(5))).Id!.GetValue<string>());
        Assert.Empty(local.Attempts);
        Assert.Equal(["tools/call"], independent.Attempts);
    }

    [Fact]
    public void Close_is_immediate_and_a_late_record_cannot_certify_a_retry()
    {
        var worker = Open("a");
        var before = Read(worker, "a");
        Assert.Equal(before.StreamId, worker.CloseStream());
        Assert.Null(worker.Read("a", "client", _activation, "grant", new(_clock)));
        var replacement = worker.BeginStream();
        worker.RecordStream(before.StreamId);
        Assert.Null(worker.Read("a", "client", _activation, "grant", new(_clock)));
        worker.RecordStream(replacement);
        Assert.NotEqual(before.StreamId, replacement);
        Assert.Equal(before with { StreamId = replacement }, Read(worker, "a"));
    }

    [Fact]
    public void Get_invalidates_siblings_before_delivery() => AssertReceipt(post: false);

    [Fact]
    public void Post_invalidates_siblings_before_delivery() => AssertReceipt(post: true);

    [Fact]
    public async Task Cancelled_post_still_reports_a_recognized_change_before_delivery()
    {
        var first = Open("a");
        var sibling = Open("b");
        var before = Read(first, "a");
        var cancelled = new CancellationToken(true);
        var delivered = false;
        var change = HttpMcpMessage.Parse("""{"jsonrpc":"2.0","method":"notifications/tools/list_changed"}""");
        // Exercise only the local callback boundary. No request or stream is opened.
        using var client = new HttpMcpClient(new HttpClient(), "https://example.invalid/",
            (notification, source, ofLoop, ct) =>
            {
                Assert.False(ofLoop);
                Assert.Equal(change.Method, notification.Method);
                Assert.Equal(HttpMethod.Post, source);
                sibling.ReceiveChange(source);
                ct.ThrowIfCancellationRequested();
                delivered = true;
                return Task.CompletedTask;
            }, _ => throw new InvalidOperationException());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.ObserveNotificationAsync(change, HttpMethod.Post, 1024, cancelled));
        Assert.NotEqual(before.ChangeVersion, Read(first, "a").ChangeVersion);
        using var ordinary = new HttpMcpClient(new HttpClient(), "https://example.invalid/",
            (_, _) => { delivered = true; return Task.CompletedTask; });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ordinary.ObserveNotificationAsync(change, HttpMethod.Post, 1024, cancelled));
        Assert.False(delivered);
    }

    private void AssertReceipt(bool post)
    {
        var first = Open("a");
        var sibling = Open("b");
        var old = Read(first, "a");
        var other = Read(sibling, "b");
        Assert.Equal(old.ChangeVersion, other.ChangeVersion);
        var receipt = sibling.ReceiveChange(post ? HttpMethod.Post : HttpMethod.Get);
        Assert.Equal(other.StreamId, receipt.Stream);
        Assert.Equal(post ? ToolChangeOrigin.PostResponse : ToolChangeOrigin.RecordedGet, receipt.Origin);
        var updated = Read(first, "a");
        Assert.NotEqual(old.ChangeVersion, updated.ChangeVersion);
        Assert.Equal(updated.ChangeVersion, Read(sibling, "b").ChangeVersion);
        sibling.Stop();
        Assert.Equal(updated, Read(first, "a"));
    }

    [Fact]
    public void Post_only_and_unrecorded_get_invalidate_exact_grant_without_proving_their_own_stream()
    {
        var first = Open("a");
        var old = Read(first, "a");
        Open("b", grant: "other").ReceiveChange(HttpMethod.Get);
        Open("c", activation: Guid.NewGuid()).ReceiveChange(HttpMethod.Post);
        Open("d", version: Guid.NewGuid()).ReceiveChange(HttpMethod.Get);
        Assert.Equal(old, Read(first, "a"));

        var peer = Open("e", recorded: false);
        Assert.Null(peer.ReceiveChange(HttpMethod.Post).Stream);
        var updated = Read(first, "a");
        Assert.NotEqual(old.ChangeVersion, updated.ChangeVersion);
        peer.BeginStream();
        Assert.Equal(ToolChangeOrigin.UnrecordedGet, peer.ReceiveChange(HttpMethod.Get).Origin);
        Assert.NotEqual(updated.ChangeVersion, Read(first, "a").ChangeVersion);
        Assert.Null(peer.Read("e", "client", _activation, "grant", new(_clock)));
    }

    [Fact]
    public void Last_stop_releases_the_version_and_detached_work_cannot_affect_reused_session()
    {
        var first = Open("a");
        var old = Read(first, "a");
        first.Stop();
        var replacement = Open("a");
        var current = Read(replacement, "a");
        Assert.NotEqual(old.ExecutionId, current.ExecutionId);
        Assert.NotEqual(old.ChangeVersion, current.ChangeVersion);
        var late = Execution("a");
        first.Bind(Pin(late), late, "server");
        first.RecordStream(first.BeginStream());
        first.ReceiveChange(HttpMethod.Post);
        first.Stop();
        Assert.Null(first.Read("a", "client", _activation, "grant", new(_clock)));
        Assert.Equal(current, Read(replacement, "a"));
    }
}
