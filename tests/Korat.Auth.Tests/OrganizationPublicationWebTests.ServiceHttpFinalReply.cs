using Korat.Domain.Persistence;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ServiceHttpReplyDistinguishesExpiredLiveStreamFromEndedStream(bool ended) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            var drain = NewStopSignal();
            using var stream = new IdleNotificationStream(drain.Task);
            var authority = new HeldOutputAuthority(opening.Authority);
            using var transport = new NotificationsHttpTransport(_ => stream, endedOn: ended ? "tools/list" : null);
            await WithNotificationProxyAsync(opening, authority, transport, clock, async probe =>
            {
                var ct = probe.Token;
                await InitializeHttpStopSessionAsync(probe, session, 10);
                Assert.True(await stream.WaitForReadAsync(ct));
                var stopped = Assert.IsAssignableFrom<Task>(probe.NotificationCompletion(session));
                var elapsed = MemberDispatchProtocol.RenewAfter / 2;
                clock.Advance(elapsed);
                authority.Hold = () => transport.Sent.Contains("tools/list");
                try
                {
                    probe.ListTools(session, 11);
                    if (ended) await stream.Cancelled.Task.WaitAsync(ct);
                    var check = await authority.Held.Task.WaitAsync(ct);
                    Assert.False(stopped.IsCompleted);
                    Assert.Equal(31, probe.AvailableNotificationSlots);
                    // Expire the original GET without firing its renewal. The POST has its own
                    // later deadline, but only the final reply may outlast the old GET.
                    clock.Advance(MemberDispatchProtocol.Lifetime - elapsed / 2, fireTimers: false);
                    Assert.False(check.IsCancellationRequested);
                    if (ended)
                    {
                        drain.TrySetResult();
                        await stopped.WaitAsync(ct);
                        Assert.Equal(32, probe.AvailableNotificationSlots);
                    }
                    else Assert.False(stream.Cancelled.Task.IsCompleted);
                    authority.Resume.TrySetResult();
                    await authority.Returned.Task.WaitAsync(ct);
                    if (ended)
                    {
                        var last = await probe.ReadFrame(session);
                        Assert.Equal(11, last["id"]!.GetValue<int>());
                        Assert.Equal("The MCP server ended this session.", last["error"]!["message"]!.GetValue<string>());
                        await probe.ExpectClosedAsync(opening, session, "upstream_session_ended");
                    }
                    else
                    {
                        await probe.ExpectClosedAsync(opening, session);
                        await stream.Cancelled.Task.WaitAsync(ct);
                        Assert.False(stopped.IsCompleted);
                        Assert.Equal(31, probe.AvailableNotificationSlots);
                    }
                }
                finally
                {
                    drain.TrySetResult();
                    authority.Resume.TrySetResult();
                }
                await stopped.WaitAsync(ct);
                Assert.True(stream.Released.Task.IsCompletedSuccessfully);
                Assert.Equal(32, probe.AvailableNotificationSlots);
                Assert.Equal(["initialize:10", "notifications/initialized", "GET", "tools/list"], transport.Sent.ToArray());
                probe.AssertEmpty();
            });
        });
}
