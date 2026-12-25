using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Relay.V1;

namespace Korat.Auth.Tests;

public partial class SessionRoutingTableTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MemberFrame_AdmitsRepliesAndNotificationsButChecksNeitherControlMessage(bool subscribe)
    {
        var backplane = new SerializedConnectionBackplane();
        await using var sender = NewTable(backplane);
        await using var receiver = NewTable(backplane);
        var writer = new RecordingWriter();
        var sessions = new List<string>();
        var allowed = true;
        var registration = receiver.BeginMemberStreamRegistration(Employee, writer, default,
            MemberFrameReceiver((session, _) =>
            {
                sessions.Add(session);
                return Task.FromResult(allowed);
            }));
        await registration.Registered.WaitAsync(Deadline);

        var reply = Frame("""{"jsonrpc":"2.0","id":1,"result":{}}""");
        var notification = Frame("""{"jsonrpc":"2.0","method":"notifications/tools/list_changed"}""");
        await DeliverAsync(reply, expected: false);
        Assert.Empty(sessions);
        Assert.True(registration.TryBindBackend(RecipientSession));
        await DeliverAsync(reply, expected: true);
        await DeliverAsync(notification, expected: true);

        allowed = false;
        await DeliverAsync(reply, expected: false);
        await DeliverAsync(notification, expected: false);
        foreach (var wrong in RecipientMessages("Backend-session")) await DeliverAsync(wrong, expected: false);
        var matching = RecipientMessages(RecipientSession);
        await DeliverAsync(matching[1], expected: true);
        await DeliverAsync(matching[2], expected: true);
        Assert.Equal([RecipientSession, RecipientSession, RecipientSession, RecipientSession], sessions);
        Assert.Equal([reply, notification, matching[1], matching[2]], writer.Written);

        Task DeliverAsync(GatewayToNodeMessage message, bool expected) =>
            DeliverMemberFrameAsync(sender, receiver, backplane, message, subscribe, expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MemberFrame_RevocationWhileQueuedDropsTheFrameAfterTheWriterReleases(bool subscribe)
    {
        var backplane = new SerializedConnectionBackplane();
        await using var sender = NewTable(backplane);
        await using var receiver = NewTable(backplane);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new RecordingWriter
        {
            BeforeWrite = _ =>
            {
                entered.TrySetResult();
                return release.Task.WaitAsync(Deadline);
            }
        };
        var checks = 0;
        var allowed = true;
        var registration = receiver.BeginMemberStreamRegistration(Employee, writer, default,
            MemberFrameReceiver((_, _) =>
            {
                Interlocked.Increment(ref checks);
                return Task.FromResult(allowed);
            }));
        await registration.Registered.WaitAsync(Deadline);
        Assert.True(registration.TryBindBackend(RecipientSession));
        var first = Frame("first");
        var admitted = DeliverMemberFrameAsync(sender, receiver, backplane, first, subscribe, expected: true);
        Task? queued = null;
        try
        {
            await entered.Task.WaitAsync(Deadline);
            queued = DeliverMemberFrameAsync(sender, receiver, backplane, Frame("queued"), subscribe, expected: false);
            Assert.False(queued.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref checks));
            allowed = false;
        }
        finally
        {
            release.TrySetResult();
            await admitted.WaitAsync(Deadline);
            if (queued is not null) await queued.WaitAsync(Deadline);
        }
        Assert.Equal(2, Volatile.Read(ref checks));
        Assert.Equal(first, Assert.Single(writer.Written));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MemberFrame_DrainWaitsForTheWriteThatStartedBeforeClose(bool subscribe)
    {
        var backplane = new SerializedConnectionBackplane();
        await using var sender = NewTable(backplane);
        await using var receiver = NewTable(backplane);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new RecordingWriter
        {
            BeforeWrite = _ =>
            {
                entered.TrySetResult();
                return release.Task.WaitAsync(Deadline);
            }
        };
        var confirmations = 0;
        var registration = receiver.BeginMemberStreamRegistration(Employee, writer, default,
            MemberFrameReceiver((_, _) => Task.FromResult(true), _ =>
            {
                Interlocked.Increment(ref confirmations);
                return Task.CompletedTask;
            }));
        await registration.Registered.WaitAsync(Deadline);
        Assert.True(registration.TryBindBackend(RecipientSession));
        var first = Frame("first");
        var admitted = DeliverMemberFrameAsync(sender, receiver, backplane, first, subscribe, expected: true);
        try
        {
            await entered.Task.WaitAsync(Deadline);
            registration.Close();
            Assert.False(registration.IsActive);
            Assert.False(registration.Cleanup.IsCompleted);
            Assert.Equal(0, Volatile.Read(ref confirmations));
        }
        finally
        {
            release.TrySetResult();
            await admitted.WaitAsync(Deadline);
        }
        await registration.Cleanup.WaitAsync(Deadline);
        Assert.Equal(1, Volatile.Read(ref confirmations));
        Assert.Equal(first, Assert.Single(writer.Written));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MemberFrame_AdmissionFailureDropsTheFrameAndAllowsExactClose(bool subscribe)
    {
        var backplane = new SerializedConnectionBackplane();
        await using var sender = NewTable(backplane);
        await using var receiver = NewTable(backplane);
        var writer = new RecordingWriter();
        var checks = 0;
        var registration = receiver.BeginMemberStreamRegistration(Employee, writer, default,
            MemberFrameReceiver((_, _) =>
            {
                checks++;
                return Task.FromException<bool>(new InvalidOperationException("synthetic receipt failure"));
            }));
        await registration.Registered.WaitAsync(Deadline);
        Assert.True(registration.TryBindBackend(RecipientSession));

        await DeliverMemberFrameAsync(sender, receiver, backplane, Frame("blocked"), subscribe, expected: false);
        Assert.Empty(writer.Written);
        var close = RecipientMessages(RecipientSession)[2];
        await DeliverMemberFrameAsync(sender, receiver, backplane, close, subscribe, expected: true);
        Assert.Equal(1, checks);
        Assert.Equal(close, Assert.Single(writer.Written));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task MemberFrame_RejectsAnAdmissionForARemovedBindingOrRegistration(bool subscribe, bool replace)
    {
        var backplane = new SerializedConnectionBackplane();
        await using var sender = NewTable(backplane);
        await using var receiver = NewTable(backplane);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admission = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var originalWriter = new RecordingWriter();
        var replacementWriter = new RecordingWriter();
        var registration = receiver.BeginMemberStreamRegistration(Employee, originalWriter, default,
            MemberFrameReceiver((_, _) =>
            {
                entered.SetResult();
                return admission.Task.WaitAsync(Deadline);
            }));
        await registration.Registered.WaitAsync(Deadline);
        Assert.True(registration.TryBindBackend(RecipientSession));
        var stale = DeliverMemberFrameAsync(sender, receiver, backplane, Frame("stale"), subscribe, expected: false);
        try
        {
            await entered.Task.WaitAsync(Deadline);
            if (replace)
            {
                var replacement = receiver.BeginMemberStreamRegistration(Employee, replacementWriter, default,
                    MemberFrameReceiver((_, _) => Task.FromResult(true)));
                await replacement.Registered.WaitAsync(Deadline);
                Assert.True(replacement.TryBindBackend(RecipientSession));
                var current = Frame("current");
                await DeliverMemberFrameAsync(sender, receiver, backplane, current, subscribe, expected: true);
                Assert.Equal(current, Assert.Single(replacementWriter.Written));
            }
            else
            {
                registration.UnbindBackend(RecipientSession);
            }
        }
        finally
        {
            admission.TrySetResult(true);
            await stale.WaitAsync(Deadline);
        }
        Assert.Empty(originalWriter.Written);
        Assert.Equal(replace ? 1 : 0, replacementWriter.Written.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MemberFrame_ReceiverCheckRunsOnlyAfterAProducerCheckSucceeds(bool producerAllows)
    {
        var backplane = new SerializedConnectionBackplane();
        await using var receiver = NewTable(backplane);
        var writer = new RecordingWriter();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var producerCheck = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiverChecks = 0;
        var registration = receiver.BeginMemberStreamRegistration(Employee, writer, default,
            MemberFrameReceiver((_, _) =>
            {
                Interlocked.Increment(ref receiverChecks);
                return Task.FromResult(false);
            }));
        await registration.Registered.WaitAsync(Deadline);
        Assert.True(registration.TryBindBackend(RecipientSession));

        var delivery = receiver.PushHttpCloudResponseAsync(new SessionId(RecipientSession), Employee, "response"u8.ToArray(),
            default, _ =>
            {
                entered.SetResult();
                return producerCheck.Task.WaitAsync(Deadline);
            });
        try
        {
            await entered.Task.WaitAsync(Deadline);
            Assert.Equal(0, Volatile.Read(ref receiverChecks));
            Assert.Empty(writer.Written);
        }
        finally
        {
            producerCheck.TrySetResult(producerAllows);
            Assert.False(await delivery.WaitAsync(Deadline));
        }
        Assert.Equal(producerAllows ? 1 : 0, Volatile.Read(ref receiverChecks));
        Assert.Empty(writer.Written);
    }

    private static MemberReceiverReservation MemberFrameReceiver(Func<string, CancellationToken, Task<bool>> admit,
        Func<CancellationToken, Task>? confirm = null) => new(_ => Task.FromResult(true),
        confirm ?? (_ => Task.CompletedTask), _ => Task.FromResult(true), _ => Task.CompletedTask, admit);

    private static async Task DeliverMemberFrameAsync(SessionRoutingTable sender, SessionRoutingTable receiver,
        SerializedConnectionBackplane backplane, GatewayToNodeMessage message, bool subscribe, bool expected)
    {
        if (subscribe)
        {
            var delivery = await PublishAsync(sender, backplane, Employee, message);
            await delivery.DeliverAsync().WaitAsync(Deadline);
        }
        else
        {
            Assert.Equal(expected, await receiver.SendToConnectionAsync(Employee, message, default).WaitAsync(Deadline));
        }
    }
}
