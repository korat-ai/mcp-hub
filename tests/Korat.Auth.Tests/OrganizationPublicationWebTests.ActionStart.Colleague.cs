using System.Collections.Concurrent;
using System.Data.Common;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ActionStartPendingAnnaDoesNotDelayBorisOnTheSameProxy()
    {
        var barrier = new PendingActionRead();
        return WithQueuedEmployeesAsync(async (first, colleague, _, _) =>
        {
            var opening = first.Opening;
            var clients = new ColleagueHttpClients();
            Assert.Same(first.ReaderServices, colleague.ReaderServices);
            Assert.NotSame(first.WriterServices, first.ReaderServices);
            await WithNotificationProxyAsync(opening, opening.Authority, clients, TimeProvider.System, async probe =>
            {
                NotificationProbe Attach(NotificationsHttpTransport transport)
                {
                    clients.Register(transport);
                    return probe;
                }

                await WithInstalledConnectionAsync(first, async anna =>
                {
                    await anna.AllowAsync();
                    await WithInstalledConnectionAsync(colleague, async boris =>
                    {
                        await boris.AllowAsync();
                        Assert.Same(anna.Queue.Proxy, boris.Queue.Proxy);
                        Assert.Same(probe.Proxy, anna.Queue.Proxy);
                        const int id = 381;
                        var a = QueuedOffer(await QueuedTicketAsync(anna), id);
                        var b = QueuedOffer(await QueuedTicketAsync(boris), id);
                        Assert.Equal(a.Evidence.ServerId, b.Evidence.ServerId);
                        Assert.Equal(a.Evidence.ToolName, b.Evidence.ToolName);
                        Assert.NotEqual(a.Evidence.GrantId, b.Evidence.GrantId);
                        Assert.NotEqual(a.Evidence.SessionId, b.Evidence.SessionId);
                        Assert.NotEqual(a.Evidence.Worker.ExecutionId, b.Evidence.Worker.ExecutionId);
                        var ct = probe.Token;
                        barrier.Attempt = a.AttemptId;
                        var waiting = anna.Queue.ForwardAsync(a);
                        try
                        {
                            await probe.Restricted.WaitForEnqueueAsync(a.AttemptId, ct);
                            Assert.Same(barrier.Reached.Task, await Task.WhenAny(barrier.Reached.Task, waiting).WaitAsync(ct));
                            var pending = first.Db.Set<MemberActionStart>().AsNoTracking()
                                .Where(row => row.AttemptId == a.AttemptId);
                            Assert.Equal("pending", (await pending.SingleAsync(ct)).State);
                            Assert.False(waiting.IsCompleted);
                            anna.Queue.AssertReceived(anna);

                            await boris.Queue.SendAsync(b);
                            await boris.Queue.ReplyAsync(id, allowed: true);
                            boris.Queue.AssertReceived(boris, id);
                            await AssertStartedAsync(boris, b);
                            Assert.Null((await pending.SingleAsync(ct)).FinishedAt);
                            Assert.False(waiting.IsCompleted);
                            anna.Queue.AssertReceived(anna);
                        }
                        finally { barrier.Resume.TrySetResult(); }

                        Assert.Equal(FrameForwardOutcome.Delivered, await waiting.WaitAsync(ct));
                        await anna.Queue.ReplyAsync(id, allowed: true);
                        await AssertStartedAsync(anna, a);
                        anna.Queue.AssertReceived(anna, id);
                        boris.Queue.AssertReceived(boris, id);
                    }, queuedReads: true, shareProxy: Attach);
                }, queuedReads: true, shareProxy: Attach);
            }, scenarioTimeout: TimeSpan.FromSeconds(30), toolStreams: new MemberToolStreams(opening.ReceiverDatabases),
                actionScopes: first.ReaderServices.GetRequiredService<IServiceScopeFactory>());
        }, workerObserver: barrier);
    }

    // Each consumer creates one HttpClient during its own sequential handshake.
    // Keep separate synthetic GET streams and receipt logs behind the same proxy.
    private sealed class ColleagueHttpClients : IOutboundHttpClientFactory
    {
        private readonly ConcurrentQueue<NotificationsHttpTransport> clients = new();
        internal void Register(NotificationsHttpTransport transport) => clients.Enqueue(transport);
        public HttpClient CreateClient(string purposeLabel) => clients.TryDequeue(out var client)
            ? client.CreateClient(purposeLabel) : throw new InvalidOperationException("Unexpected consumer.");
    }

    // Pause only Anna's read of the committed reservation, outside the writer
    // transaction. The actual SQL, validation and HTTP sender still run on resume.
    private sealed class PendingActionRead : DbCommandInterceptor
    {
        internal Guid Attempt { get; set; }
        internal TaskCompletionSource Reached { get; } = NewStopSignal();
        internal TaskCompletionSource Resume { get; } = NewStopSignal();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Attempt != Guid.Empty && command.Transaction is null &&
                command.CommandText.Contains("\"MemberActionStarts\"", StringComparison.Ordinal) &&
                command.Parameters.Cast<DbParameter>().Any(p => p.Value is Guid id && id == Attempt) &&
                Reached.TrySetResult())
                await Resume.Task.WaitAsync(cancellationToken);
            return result;
        }
    }
}
