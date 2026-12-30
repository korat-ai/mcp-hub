using System.Collections;
using System.Reflection;
using Korat.Cloud.Gateways;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ServiceHttpEndedRequestKeepsTheLastReplyWhileLinkedCancellationPropagates() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var stream = new IdleNotificationStream();
            var authority = new HeldOutputAuthority(opening.Authority);
            using var transport = new NotificationsHttpTransport(_ => stream, endedOn: "tools/list");
            await WithNotificationProxyAsync(opening, authority, transport, new IdleNotificationClock(opening.Clock.Now),
                async probe =>
                {
                    var ct = probe.Token;
                    probe.Initialize(session, 10);
                    Assert.Equal(10, (await probe.ReadFrame(session))["id"]!.GetValue<int>());
                    probe.Initialized(session);
                    await stream.WaitForReadAsync(ct);
                    var stopped = Assert.IsAssignableFrom<Task>(probe.NotificationCompletion(session));

                    // Use the live worker and its cancellation source. Install one extra linked
                    // observer like the renewal timer. Callbacks run in reverse registration order,
                    // so the observer can attempt retirement while its token is still current.
                    var field = typeof(HttpMcpProxyGrain).GetField("_consumers", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    var workers = Assert.IsAssignableFrom<IDictionary>(field.GetValue(probe.Proxy));
                    var worker = workers[session.Id.Value]!;
                    var lifetime = Assert.IsType<CancellationTokenSource>(
                        worker.GetType().GetProperty("NotificationLifetime")!.GetValue(worker));
                    var retire = worker.GetType().GetMethod("TryRetire")!;
                    using var observer = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    var checkedRetirement = new TaskCompletionSource<(bool Cancelled, bool Retired)>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    using var registration = lifetime.Token.Register(() =>
                    {
                        try
                        {
                            var pending = observer.Token;
                            checkedRetirement.TrySetResult((pending.IsCancellationRequested,
                                (bool)retire.Invoke(worker, [pending])!));
                        }
                        catch (Exception error) { checkedRetirement.TrySetException(error); }
                    });

                    authority.Hold = () => transport.Sent.Contains("tools/list");
                    try
                    {
                        probe.ListTools(session, 11);
                        var attempt = await checkedRetirement.Task.WaitAsync(ct);
                        Assert.False(attempt.Cancelled);
                        Assert.False(attempt.Retired);
                        await authority.Held.Task.WaitAsync(ct);
                        await stopped.WaitAsync(ct);
                        Assert.True(observer.IsCancellationRequested);
                        probe.AssertEmpty();
                    }
                    finally { authority.Resume.TrySetResult(); }

                    var last = await probe.ReadFrame(session);
                    Assert.Equal(11, last["id"]!.GetValue<int>());
                    Assert.Equal("The MCP server ended this session.", last["error"]!["message"]!.GetValue<string>());
                    await probe.ExpectClosedAsync(opening, session, "upstream_session_ended");
                    probe.AssertEmpty();
                });
        });
}
