using Google.Protobuf;
using Korat.Domain;
using Korat.Relay.V1;

namespace Korat.Auth.Tests;

public partial class SessionRoutingTableTests
{
    private const string RecipientSession = "backend-session";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SpaceStream_OnlyWritesSupportedMessagesWithAnExactBinding(bool subscribe)
    {
        var backplane = new SerializedConnectionBackplane();
        await using var sender = NewTable(backplane);
        await using var receiver = NewTable(backplane);
        var writer = new RecordingWriter();
        var registration = receiver.BeginSpaceStreamRegistration(Employee, writer, default);
        await registration.Registered.WaitAsync(Deadline);

        async Task DeliverAsync(GatewayToNodeMessage message, bool allowed)
        {
            if (subscribe)
            {
                var delivery = await PublishAsync(sender, backplane, Employee, message);
                await delivery.DeliverAsync().WaitAsync(Deadline);
            }
            else
            {
                Assert.Equal(allowed, await receiver.SendToConnectionAsync(Employee, message, default).WaitAsync(Deadline));
            }
        }

        foreach (var message in RecipientMessages(RecipientSession)) await DeliverAsync(message, allowed: false);
        Assert.Empty(writer.Written);
        Assert.False(registration.TryBindBackend(string.Empty));
        Assert.False(registration.TryBindBackend(" "));
        Assert.True(registration.TryBindBackend(RecipientSession));
        Assert.False(registration.TryBindBackend(RecipientSession));

        foreach (var message in RecipientMessages("Backend-session")) await DeliverAsync(message, allowed: false);
        foreach (var message in RecipientMessages(string.Empty)) await DeliverAsync(message, allowed: false);
        await DeliverAsync(new GatewayToNodeMessage { SessionOpened = new SessionOpened { SessionId = RecipientSession } },
            allowed: false);
        await DeliverAsync(new GatewayToNodeMessage(), allowed: false);
        Assert.Empty(writer.Written);

        var expected = RecipientMessages(RecipientSession);
        foreach (var message in expected) await DeliverAsync(message, allowed: true);
        Assert.True(registration.TryBindBackend("another-session"));
        registration.UnbindBackend(RecipientSession);
        registration.UnbindBackend(RecipientSession);
        foreach (var message in expected) await DeliverAsync(message, allowed: false);
        var another = RecipientMessages("another-session")[0];
        await DeliverAsync(another, allowed: true);

        Assert.Equal(expected.Append(another).ToArray(), writer.Written.ToArray());
        Assert.Empty(backplane.PendingDeliveries);
    }

    [Fact]
    public async Task SpaceStream_ReplacementStartsEmptyAndLeavesOtherStreamsActive()
    {
        var backplane = new FakeBackplane();
        await using var receiver = NewTable(backplane);
        var original = receiver.BeginSpaceStreamRegistration(Employee, new RecordingWriter(), default);
        await original.Registered.WaitAsync(Deadline);
        Assert.True(original.TryBindBackend(RecipientSession));

        var owner = new RecordingWriter();
        await receiver.RegisterAgentStreamAsync(Owner, owner, default).WaitAsync(Deadline);
        var colleague = new RecordingWriter();
        var sibling = receiver.BeginSpaceStreamRegistration(Colleague, colleague, default);
        await sibling.Registered.WaitAsync(Deadline);
        Assert.True(sibling.TryBindBackend("sibling-session"));

        var replacement = new RecordingWriter();
        var current = receiver.BeginSpaceStreamRegistration(Employee, replacement, default);
        await current.Registered.WaitAsync(Deadline);
        var employeeFrame = Frame("employee frame");
        Assert.False(await receiver.SendToConnectionAsync(Employee, employeeFrame, default).WaitAsync(Deadline));
        Assert.False(original.TryBindBackend(RecipientSession));
        Assert.True(current.TryBindBackend(RecipientSession));
        original.UnbindBackend(RecipientSession);
        await original.CloseAsync().WaitAsync(Deadline);

        Assert.True(await receiver.SendToConnectionAsync(Employee, employeeFrame, default).WaitAsync(Deadline));
        Assert.False(await receiver.SendToConnectionAsync(Colleague, employeeFrame, default).WaitAsync(Deadline));
        var siblingFrame = RecipientMessages("sibling-session")[0];
        Assert.True(await receiver.SendToConnectionAsync(Colleague, siblingFrame, default).WaitAsync(Deadline));
        var opened = new GatewayToNodeMessage { SessionOpened = new SessionOpened { SessionId = "owner-session" } };
        Assert.True(await receiver.SendToConnectionAsync(Owner, opened, default).WaitAsync(Deadline));
        Assert.Equal(employeeFrame, Assert.Single(replacement.Written));
        Assert.Equal(siblingFrame, Assert.Single(colleague.Written));
        Assert.Equal(opened, Assert.Single(owner.Written));
        Assert.Empty(backplane.PublishedConn);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SpaceStream_UnbindRejectsQueuedWriteBeforeAuthorization(bool subscribe)
    {
        var backplane = new FakeBackplane();
        await using var receiver = NewTable(backplane);
        var enteredWriter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWriter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new RecordingWriter
        {
            BeforeWrite = async _ =>
            {
                enteredWriter.TrySetResult();
                await releaseWriter.Task.WaitAsync(Deadline);
            }
        };
        var registration = receiver.BeginSpaceStreamRegistration(Employee, writer, default);
        await registration.Registered.WaitAsync(Deadline);
        Assert.True(registration.TryBindBackend(RecipientSession));
        var first = Frame("already admitted");
        var admitted = receiver.SendToConnectionAsync(Employee, first, default);

        Task? queued = null;
        var authorizationChecks = 0;
        try
        {
            await enteredWriter.Task.WaitAsync(Deadline);
            queued = subscribe
                ? backplane.ConnHandlers[Employee](Frame("queued"), default)
                : receiver.PushHttpCloudResponseAsync(new SessionId(RecipientSession), Employee, "queued"u8.ToArray(),
                    default, _ =>
                    {
                        authorizationChecks++;
                        return Task.FromResult(true);
                    });
            Assert.False(queued.IsCompleted);
            registration.UnbindBackend(RecipientSession);
        }
        finally
        {
            releaseWriter.TrySetResult();
            Assert.True(await admitted.WaitAsync(Deadline));
            if (queued is not null) await queued.WaitAsync(Deadline);
        }

        if (queued is Task<bool> local) Assert.False(await local);
        Assert.Equal(0, authorizationChecks);
        Assert.Equal(first, Assert.Single(writer.Written));
        Assert.Empty(backplane.PublishedConn);
    }

    [Fact]
    public async Task SpaceStream_UnbindRejectsWriteAfterAsyncAuthorizationReturns()
    {
        var backplane = new FakeBackplane();
        await using var receiver = NewTable(backplane);
        var writer = new RecordingWriter();
        var registration = receiver.BeginSpaceStreamRegistration(Employee, writer, default);
        await registration.Registered.WaitAsync(Deadline);
        Assert.True(registration.TryBindBackend(RecipientSession));
        var authorizing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var authorization = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var write = receiver.PushHttpCloudResponseAsync(new SessionId(RecipientSession), Employee, "response"u8.ToArray(),
            default, _ =>
            {
                authorizing.SetResult();
                return authorization.Task;
            });

        try
        {
            await authorizing.Task.WaitAsync(Deadline);
            registration.UnbindBackend(RecipientSession);
        }
        finally
        {
            authorization.TrySetResult(true);
        }

        Assert.False(await write.WaitAsync(Deadline));
        Assert.Empty(writer.Written);
        Assert.Empty(backplane.PublishedConn);
    }

    private static GatewayToNodeMessage[] RecipientMessages(string sessionId) =>
    [
        new() { Frame = new RelayFrame { SessionId = sessionId, Ciphertext = ByteString.CopyFromUtf8("recipient frame") } },
        new() { PayloadLimitExceeded = new PayloadLimitExceeded { SessionId = sessionId, LimitName = "per_message_limit" } },
        new() { CloseSession = new CloseSession { SessionId = sessionId, Reason = "closed" } }
    ];
}
