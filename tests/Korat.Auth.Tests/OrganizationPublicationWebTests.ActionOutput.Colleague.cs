using Korat.Cloud.Mcp.Space;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ActionOutputWaitingForAnnaReceiverDoesNotDelayBorisOnTheSameProxy() =>
        WithQueuedEmployeesAsync(async (first, colleague, _, _) =>
        {
            var opening = first.Opening;
            var clients = new ColleagueHttpClients();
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
                        const int id = 431;
                        var original = await QueuedTicketAsync(anna);
                        var a = QueuedOffer(original, id);
                        var b = QueuedOffer(await QueuedTicketAsync(boris), id);
                        Assert.NotEqual(a.ReceiverId, b.ReceiverId);
                        Assert.NotEqual(a.Evidence.GrantId, b.Evidence.GrantId);
                        Assert.NotEqual(a.Evidence.SessionId, b.Evidence.SessionId);
                        var entered = NewStopSignal();
                        var release = NewStopSignal();
                        anna.Queue.BeforeReplyAdmission = async ct =>
                        {
                            if (entered.TrySetResult()) await release.Task.WaitAsync(ct);
                        };

                        try
                        {
                            await anna.Queue.SendAsync(a);
                            await entered.Task.WaitAsync(anna.Token);
                            anna.Queue.AssertReceived(anna, id);
                            Assert.Empty(anna.Queue.OfferedReplies);
                            await RemoveOutputActionAsync(anna);

                            await boris.Queue.SendAsync(b);
                            await boris.Queue.ReplyAsync(id, allowed: true);
                            Assert.Equal(b, Assert.Single(boris.Queue.OfferedReplies).Dispatch);
                            await AssertStartedAsync(boris, b);
                            boris.Queue.AssertReceived(boris, id);
                            Assert.Empty(anna.Queue.OfferedReplies);
                        }
                        finally
                        {
                            release.TrySetResult();
                        }

                        await anna.Queue.ReplyAsync(id, allowed: false);
                        Assert.True(Assert.Single(anna.Queue.OfferedReplies).IsRefusal);
                        await anna.AllowAsync();
                        await ReadFreshAsync(anna, anna.Queue, id + 1);
                        anna.Queue.AssertReceived(anna, id, id + 1);
                        boris.Queue.AssertReceived(boris, id);
                        Assert.Single(boris.Queue.ReturnedReplies);
                    }, queuedReads: true, shareProxy: Attach);
                }, queuedReads: true, shareProxy: Attach);
            }, scenarioTimeout: TimeSpan.FromSeconds(30), toolStreams: new MemberToolStreams(opening.ReceiverDatabases),
                actionScopes: first.ReaderServices.GetRequiredService<IServiceScopeFactory>());
        });
}
