using System.Threading.Channels;
using Google.Protobuf;
using Korat.Cloud.Gateways;
using Korat.Domain;
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.Core;

namespace Korat.Auth.Tests;

public partial class SessionRoutingTableTests
{
    [Theory]
    [InlineData("transfer")]
    [InlineData("reply")]
    [InlineData("readiness")]
    public async Task NatsEmployeeRegistrationRejectsAnInboxClosedDuringFinalConfirmation(string closed)
    {
        var dispatch = ActionPacket().Reply.Dispatch;
        var target = new ConnectionId(dispatch.Evidence.ConnectionId);
        var ready = NatsSubjects.MemberReplyReady(dispatch.ReceiverId);
        var closing = closed switch
        {
            "reply" => NatsSubjects.MemberReply(dispatch.ReceiverId),
            "readiness" => ready,
            _ => NatsSubjects.Conn(target)
        };
        var queues = new Dictionary<string, Channel<NatsMsg<byte[]>>>();
        var disposals = 0;
        var drained = 0;
        string? lastSubject = null;
        var connection = ActionStub<INatsConnection>((method, args) => method.Name switch
        {
            "get_Opts" => NatsOpts.Default,
            nameof(INatsConnection.SubscribeCoreAsync) => Subscribe((string)args![0]!),
            nameof(INatsConnection.PingAsync) => Confirm(),
            _ => throw new NotSupportedException(method.Name)
        });
        await using var services = new ServiceCollection().BuildServiceProvider();
        await using var table = ActionTable(connection, services);
        var registration = table.BeginMemberStreamRegistration(target, new ReplyOnlyWriter(), default,
            ActionReceiver(dispatch, _ => { Interlocked.Increment(ref drained); return Task.CompletedTask; }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => registration.Registered.WaitAsync(Deadline));
        await Assert.ThrowsAsync<InvalidOperationException>(() => registration.Cleanup.WaitAsync(Deadline));
        Assert.False(registration.TryBindBackend(dispatch.Evidence.SessionId));
        Assert.Equal(3, queues.Count);
        Assert.Equal(3, Volatile.Read(ref disposals));
        Assert.Equal(0, Volatile.Read(ref drained));

        ValueTask<TimeSpan> Confirm()
        {
            if (lastSubject == ready)
                queues[closing].Writer.Complete();
            return ValueTask.FromResult(TimeSpan.Zero);
        }

        ValueTask<INatsSub<byte[]>> Subscribe(string subject)
        {
            lastSubject = subject;
            var queue = Channel.CreateUnbounded<NatsMsg<byte[]>>();
            queues.Add(subject, queue);
            return ValueTask.FromResult(ActionStub<INatsSub<byte[]>>((method, _) => method.Name switch
            {
                "get_Msgs" => queue.Reader,
                nameof(IAsyncDisposable.DisposeAsync) => Dispose(),
                _ => throw new NotSupportedException(method.Name)
            }));

            ValueTask Dispose()
            {
                Interlocked.Increment(ref disposals);
                queue.Writer.TryComplete();
                return ValueTask.CompletedTask;
            }
        }
    }

    [Theory]
    [InlineData("connection")]
    [InlineData("transfer")]
    [InlineData("reply")]
    [InlineData("readiness")]
    public async Task NatsEmployeeRegistrationWaitsForConfirmationAndCancelsOnlyItsOwnInboxes(string stage)
    {
        var dispatch = ActionPacket().Reply.Dispatch;
        var target = new ConnectionId(dispatch.Evidence.ConnectionId);
        var (held, expectedDisposals) = stage switch
        {
            "reply" => (NatsSubjects.MemberReply(dispatch.ReceiverId), 2),
            "readiness" => (NatsSubjects.MemberReplyReady(dispatch.ReceiverId), 3),
            _ => (NatsSubjects.Conn(target), 1)
        };
        var confirming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peerInbox = Channel.CreateUnbounded<NatsMsg<byte[]>>();
        var disposals = 0;
        var drained = 0;
        string? lastSubject = null;
        CancellationToken retained = default;
        var connection = ActionStub<INatsConnection>((method, args) => method.Name switch
        {
            "get_Opts" => NatsOpts.Default with { CommandTimeout = TimeSpan.FromSeconds(20) },
            nameof(INatsConnection.SubscribeCoreAsync) => Subscribe((string)args![0]!, (CancellationToken)args[4]!),
            nameof(INatsConnection.PingAsync) => ConfirmAsync((CancellationToken)args![0]!),
            _ => throw new NotSupportedException(method.Name)
        });

        using var request = new CancellationTokenSource();
        await using var services = new ServiceCollection().BuildServiceProvider();
        await using var table = ActionTable(connection, services);
        var peerWriter = new NatsRecipientIntegrationTests.RecordingWriter();
        var peer = table.BeginSpaceStreamRegistration(Colleague, peerWriter, default, _ => Task.CompletedTask);
        await peer.Registered.WaitAsync(Deadline);
        Assert.True(peer.TryBindBackend(RecipientSession));
        var writer = new RecordingWriter();
        var registration = stage == "connection"
            ? table.BeginSpaceStreamRegistration(target, writer, request.Token, Drained)
            : table.BeginMemberStreamRegistration(target, stage == "transfer" ? writer : new ReplyOnlyWriter(),
                request.Token, ActionReceiver(dispatch, Drained));
        try
        {
            await Task.WhenAny(confirming.Task, registration.Registered).WaitAsync(Deadline);
            Assert.True(confirming.Task.IsCompletedSuccessfully);
            Assert.False(registration.Registered.IsCompleted);
            Assert.False(registration.TryBindBackend(dispatch.Evidence.SessionId));
            request.Cancel();
            await disposing.Task.WaitAsync(Deadline);
            Assert.False(retained.IsCancellationRequested);
            Assert.False(registration.Registered.IsCompleted);
            Assert.False(registration.Cleanup.IsCompleted);

            // The failed setup still owns its subscription. A colleague can receive a reply meanwhile.
            var message = Frame("peer");
            Assert.True(peerInbox.Writer.TryWrite(new NatsMsg<byte[]> { Data = message.ToByteArray() }));
            using var read = new CancellationTokenSource(Deadline);
            Assert.Equal(message, await peerWriter.ReadAsync(read.Token));
            Assert.True(peer.IsActive);
            Assert.Empty(writer.Written);
        }
        finally
        {
            request.Cancel();
            release.TrySetResult();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registration.Registered.WaitAsync(Deadline));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registration.Cleanup.WaitAsync(Deadline));
        Assert.Equal(expectedDisposals, Volatile.Read(ref disposals));
        Assert.Equal(0, Volatile.Read(ref drained));
        Assert.False(registration.IsActive);

        Task Drained(CancellationToken _)
        {
            Interlocked.Increment(ref drained);
            return Task.CompletedTask;
        }

        async ValueTask<TimeSpan> ConfirmAsync(CancellationToken token)
        {
            if (lastSubject == held)
            {
                confirming.TrySetResult();
                await Task.Delay(Deadline, token);
            }
            return TimeSpan.Zero;
        }

        ValueTask<INatsSub<byte[]>> Subscribe(string subject, CancellationToken token)
        {
            lastSubject = subject;
            if (subject == held) retained = token;
            var queue = subject == NatsSubjects.Conn(Colleague) ? peerInbox : Channel.CreateUnbounded<NatsMsg<byte[]>>();
            return ValueTask.FromResult(ActionStub<INatsSub<byte[]>>((method, _) => method.Name switch
            {
                "get_Msgs" => queue.Reader,
                nameof(IAsyncDisposable.DisposeAsync) => DisposeAsync(),
                _ => throw new NotSupportedException(method.Name)
            }));

            async ValueTask DisposeAsync()
            {
                if (subject == held)
                {
                    disposing.TrySetResult();
                    await release.Task.WaitAsync(Deadline);
                }
                Interlocked.Increment(ref disposals);
                queue.Writer.Complete();
            }
        }
    }
}
