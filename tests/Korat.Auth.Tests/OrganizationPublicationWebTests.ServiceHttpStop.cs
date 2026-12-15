using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Relay.V1;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ServiceHttpStopWaitsForBothHeldPostAndLateNotificationRead(bool postFirst) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var employee = await OpenHttpDispatchSessionAsync(opening);
            var owner = await OpenOwnerHttpStopSessionAsync(opening);
            using var lateNotification = new LateStopNotificationStream();
            using var ownerStream = new IdleNotificationStream();
            using var replacementStream = new IdleNotificationStream();
            var postEntered = NewStopSignal();
            var postCancelled = NewStopSignal();
            var releasePost = NewStopSignal();
            var postReturned = NewStopSignal();
            var employeeClientDisposed = NewStopSignal();
            var postIds = new ConcurrentQueue<int>();

            async Task BeforePostAsync(int? id, CancellationToken ct)
            {
                if (id is { } requestId) postIds.Enqueue(requestId);
                if (id != 11) return;
                using var registration = ct.Register(() => postCancelled.TrySetResult());
                postEntered.TrySetResult();
                await releasePost.Task; // The request ignores cancellation and produces a response.
                postReturned.TrySetResult();
            }

            using var transport = new NotificationsHttpTransport(
                upstream => upstream switch
                {
                    "upstream-10" => lateNotification,
                    "upstream-20" => ownerStream,
                    "upstream-30" => replacementStream,
                    _ => throw new InvalidOperationException($"Unexpected upstream session {upstream}")
                },
                beforePostResponse: BeforePostAsync,
                clientDisposed: client => { if (client == 2) employeeClientDisposed.TrySetResult(); });
            // This scenario performs a second approval and full session setup
            // while both gates are held. The close and drain have separate limits.
            await WithNotificationProxyAsync(opening, opening.Authority, transport,
                new IdleNotificationClock(opening.Clock.Now), async probe =>
            {
                var ct = probe.Token;
                try
                {
                    await InitializeHttpStopSessionAsync(probe, owner, 20);
                    await ownerStream.WaitForReadAsync(ct);
                    await ReadHttpStopRunbookAsync(probe, owner, 21);

                    await InitializeHttpStopSessionAsync(probe, employee, 10);
                    await lateNotification.Entered.Task.WaitAsync(ct);
                    var reader = probe.NotificationCompletion(employee);
                    Assert.NotNull(reader);
                    var original = probe.Proxy.ObserveExecution(employee.Id, employee.AgentConnectionId);
                    Assert.NotNull(original);
                    Assert.NotEqual(Guid.Empty, original.ExecutionId);
                    Assert.Equal(employee.Id, original.SessionId);
                    Assert.Equal(employee.AgentConnectionId, original.ConnectionId);
                    Assert.Null(probe.Proxy.ObserveExecution(employee.Id, owner.AgentConnectionId));
                    Assert.Null(probe.Proxy.ObserveExecution(owner.Id, employee.AgentConnectionId));

                    probe.ReadRunbook(employee, 11);
                    await postEntered.Task.WaitAsync(ct);
                    probe.ReadRunbook(employee, 12);
                    await opening.Withdraw().WaitAsync(ct);
                    await Receiver(opening, employee.Id).CloseAsync(SessionCloseReason.Revoked).WaitAsync(ct);
                    // The owner cannot be made to wait for either held operation.
                    await probe.Proxy.CloseConsumerSessionAsync(employee.Id).WaitAsync(TimeSpan.FromSeconds(2), ct);
                    await probe.Proxy.CloseConsumerSessionAsync(employee.Id).WaitAsync(TimeSpan.FromSeconds(2), ct);

                    await postCancelled.Task.WaitAsync(ct);
                    await lateNotification.Cancelled.Task.WaitAsync(ct);
                    Assert.False(original.Stopped.IsCompleted);
                    Assert.False(reader.IsCompleted);
                    Assert.False(postReturned.Task.IsCompleted);

                    await ReadHttpStopRunbookAsync(probe, owner, 22);
                    var replacement = await OpenHttpDispatchSessionAsync(await opening.Reapprove()).WaitAsync(ct);
                    Assert.NotEqual(employee.Id, replacement.Id);
                    Assert.NotEqual(employee.AgentConnectionId, replacement.AgentConnectionId);
                    Assert.NotEqual(employee.GrantId, replacement.GrantId);
                    await InitializeHttpStopSessionAsync(probe, replacement, 30);
                    await replacementStream.WaitForReadAsync(ct);
                    var current = probe.Proxy.ObserveExecution(replacement.Id, replacement.AgentConnectionId);
                    Assert.NotNull(current);
                    Assert.NotEqual(original.ExecutionId, current.ExecutionId);
                    Assert.Null(probe.Proxy.ObserveExecution(employee.Id, replacement.AgentConnectionId));
                    await ReadHttpStopRunbookAsync(probe, replacement, 31);

                    if (postFirst)
                    {
                        releasePost.TrySetResult();
                        await employeeClientDisposed.Task.WaitAsync(ct);
                        Assert.True(postReturned.Task.IsCompletedSuccessfully);
                        // The GET read is still held after the POST returns.
                        Assert.False(original.Stopped.IsCompleted);
                        Assert.False(reader.IsCompleted);
                    }
                    else
                    {
                        lateNotification.Resume.TrySetResult();
                        await reader.WaitAsync(ct);
                        Assert.False(original.Stopped.IsCompleted);
                        Assert.False(postReturned.Task.IsCompleted);
                    }

                    releasePost.TrySetResult();
                    lateNotification.Resume.TrySetResult();
                    await original.Stopped.WaitAsync(TimeSpan.FromSeconds(15), ct);
                    Assert.True(postReturned.Task.IsCompletedSuccessfully);
                    Assert.True(reader.IsCompletedSuccessfully);
                    Assert.True(lateNotification.ReturnedEvent.Task.IsCompletedSuccessfully);
                    Assert.True(lateNotification.Disposed.Task.IsCompletedSuccessfully);
                    Assert.False(current.Stopped.IsCompleted);
                    await ReadHttpStopRunbookAsync(probe, owner, 23);
                    await ReadHttpStopRunbookAsync(probe, replacement, 32);
                    Assert.Equal(new[] { 20, 21, 10, 11, 22, 30, 31, 23, 32 }, postIds.ToArray());
                    probe.AssertEmpty();
                }
                finally
                {
                    releasePost.TrySetResult();
                    lateNotification.Resume.TrySetResult();
                }
            }, scenarioTimeout: TimeSpan.FromMinutes(1));
        });

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public Task ServiceHttpStopWaitsForHandoffAfterItsWaiterCancels(bool notification, bool local) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var employee = await OpenHttpDispatchSessionAsync(opening);
            var owner = await OpenOwnerHttpStopSessionAsync(opening);
            using var employeeStream = new IdleNotificationStream();
            using var ownerStream = new IdleNotificationStream();
            var employeeClientDisposed = NewStopSignal();
            using var transport = new NotificationsHttpTransport(
                upstream => upstream == "upstream-10" ? employeeStream : ownerStream,
                clientDisposed: client => { if (client == 2) employeeClientDisposed.TrySetResult(); });
            var handoffEntered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var handoffCancelled = NewStopSignal();
            var releaseHandoff = NewStopSignal();

            async Task HoldHandoffAsync(ConnectionId connection, GatewayToNodeMessage message, CancellationToken ct)
            {
                if (connection != employee.AgentConnectionId || message.Frame is not { } frame) return;
                var reply = JsonNode.Parse(frame.Ciphertext.ToByteArray());
                var hold = notification
                    ? reply?["method"]?.GetValue<string>() == "notifications/tools/list_changed"
                    : reply?["id"]?.GetValue<int>() == 11;
                if (!hold) return;
                using var registration = ct.Register(() => handoffCancelled.TrySetResult());
                handoffEntered.TrySetResult(ct);
                // The writer or backplane already owns the frame.
                await releaseHandoff.Task;
            }

            await WithNotificationProxyAsync(opening, opening.Authority, transport,
                new IdleNotificationClock(opening.Clock.Now), async probe =>
            {
                var ct = probe.Token;
                try
                {
                    await InitializeHttpStopSessionAsync(probe, owner, 20);
                    await ownerStream.WaitForReadAsync(ct);
                    await InitializeHttpStopSessionAsync(probe, employee, 10);
                    await employeeStream.WaitForReadAsync(ct);
                    var execution = probe.Proxy.ObserveExecution(employee.Id, employee.AgentConnectionId);
                    Assert.NotNull(execution);
                    var reader = probe.NotificationCompletion(employee);
                    Assert.NotNull(reader);

                    if (notification) Assert.True(employeeStream.SendChange());
                    else probe.ReadRunbook(employee, 11);
                    var handoffToken = await handoffEntered.Task.WaitAsync(ct);
                    Assert.False(handoffToken.IsCancellationRequested);
                    using var waiterCancellation = new CancellationTokenSource();
                    var waiter = execution.Stopped.WaitAsync(waiterCancellation.Token);

                    await opening.Withdraw().WaitAsync(ct);
                    await Receiver(opening, employee.Id).CloseAsync(SessionCloseReason.Revoked).WaitAsync(ct);
                    await probe.Proxy.CloseConsumerSessionAsync(employee.Id).WaitAsync(ct);
                    await handoffCancelled.Task.WaitAsync(ct);
                    waiterCancellation.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);

                    await employeeClientDisposed.Task.WaitAsync(ct);
                    await reader.WaitAsync(ct);
                    await employeeStream.Released.Task.WaitAsync(ct);
                    await ReadHttpStopRunbookAsync(probe, owner, 21);
                    probe.AssertEmpty();
                    Assert.False(execution.Stopped.IsCompleted);
                    releaseHandoff.TrySetResult();
                    await execution.Stopped.WaitAsync(ct);
                    var handedOff = await probe.ReadFrame(employee);
                    if (notification)
                        Assert.Equal("notifications/tools/list_changed", handedOff["method"]!.GetValue<string>());
                    else
                    {
                        Assert.Equal(11, handedOff["id"]!.GetValue<int>());
                        AssertRunbookResult(handedOff["result"]);
                    }
                    Assert.True(employeeStream.Released.Task.IsCompletedSuccessfully);
                    await ReadHttpStopRunbookAsync(probe, owner, 22);
                    probe.AssertEmpty();
                }
                finally { releaseHandoff.TrySetResult(); }
            }, beforePublish: HoldHandoffAsync, localConnection: local ? employee.AgentConnectionId : null);
        });

    private static TaskCompletionSource NewStopSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task<RelaySession> OpenOwnerHttpStopSessionAsync(ApprovedOpening opening)
    {
        var owner = await LegacyReceiverRequestAsync(opening, MintIntentHandle(), SessionId.New(), owner: true);
        return await ReceiveAsync(Receiver(opening, owner.Id, enabled: false), owner);
    }

    private static async Task InitializeHttpStopSessionAsync(NotificationProbe probe, RelaySession session, int id)
    {
        probe.Initialize(session, id);
        var init = await probe.ReadFrame(session);
        Assert.Equal(id, init["id"]!.GetValue<int>());
        Assert.True(init["result"]!["capabilities"]!["tools"]!["listChanged"]!.GetValue<bool>());
        probe.Initialized(session);
    }

    private static async Task ReadHttpStopRunbookAsync(NotificationProbe probe, RelaySession session, int id)
    {
        probe.ReadRunbook(session, id);
        var frame = await probe.ReadFrame(session);
        Assert.Equal(id, frame["id"]!.GetValue<int>());
        Assert.Null(frame["error"]);
        AssertRunbookResult(frame["result"]);
    }

    private sealed class LateStopNotificationStream : MemoryStream
    {
        public TaskCompletionSource Entered { get; } = NewStopSignal();
        public TaskCompletionSource Cancelled { get; } = NewStopSignal();
        public TaskCompletionSource Resume { get; } = NewStopSignal();
        public TaskCompletionSource ReturnedEvent { get; } = NewStopSignal();
        public TaskCompletionSource Disposed { get; } = NewStopSignal();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (!Entered.TrySetResult()) return 0;
            using var registration = ct.Register(() => Cancelled.TrySetResult());
            await Resume.Task; // Return a valid SSE event even after the read token was cancelled.
            ReadOnlySpan<byte> change = "data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/tools/list_changed\"}\n\n"u8;
            change.CopyTo(buffer.Span);
            ReturnedEvent.TrySetResult();
            return change.Length;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) Disposed.TrySetResult();
        }
    }
}
