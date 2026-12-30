using System.Text.Json.Nodes;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ServiceHttpFinalReplyCancelsPendingNotificationOutput() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            using var stream = new IdleNotificationStream();
            var authority = new HeldOutputAuthority(opening.Authority);
            using var transport = new NotificationsHttpTransport(_ => stream, endedOn: "tools/list");
            var cancelledBeforeReply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            await WithNotificationProxyAsync(opening, authority, transport, clock, async probe =>
            {
                var ct = probe.Token;
                await InitializeHttpStopSessionAsync(probe, session, 10);
                Assert.True(await stream.WaitForReadAsync(ct));
                var stopped = Assert.IsAssignableFrom<Task>(probe.NotificationCompletion(session));
                var execution = probe.Proxy.ObserveExecution(session.Id, session.AgentConnectionId);
                Assert.NotNull(execution);

                authority.Hold = () => true;
                try
                {
                    Assert.True(stream.SendChange());
                    var waiting = await authority.Held.Task.WaitAsync(ct);
                    Assert.False(waiting.IsCancellationRequested);
                    Assert.Equal(["initialize:10", "notifications/initialized", "GET"], transport.Sent.ToArray());
                    probe.AssertEmpty();

                    probe.ListTools(session, 11);
                    await stopped.WaitAsync(ct);
                    Assert.True(waiting.IsCancellationRequested);
                    Assert.True(stream.Released.Task.IsCompletedSuccessfully);
                    Assert.Equal(32, probe.AvailableNotificationSlots);
                    Assert.False(authority.Returned.Task.IsCompleted);

                    var last = await probe.ReadFrame(session);
                    Assert.Equal(11, last["id"]!.GetValue<int>());
                    Assert.Equal("The MCP server ended this session.", last["error"]!["message"]!.GetValue<string>());
                    Assert.True(await cancelledBeforeReply.Task.WaitAsync(ct));
                    await probe.ExpectClosedAsync(opening, session, "upstream_session_ended");
                    Assert.False(execution.Stopped.IsCompleted);
                    probe.AssertEmpty();
                }
                finally { authority.Resume.TrySetResult(); }

                await authority.Returned.Task.WaitAsync(ct);
                await execution.Stopped.WaitAsync(ct);
                Assert.Equal(["initialize:10", "notifications/initialized", "GET", "tools/list"], transport.Sent.ToArray());
                probe.AssertEmpty();
            }, beforePublish: (_, message, _) =>
            {
                if (message.Frame is { } frame && JsonNode.Parse(frame.Ciphertext.ToByteArray())?["id"]?.GetValue<int>() == 11)
                    cancelledBeforeReply.TrySetResult(authority.Held.Task.IsCompletedSuccessfully &&
                        authority.Held.Task.Result.IsCancellationRequested);
                return Task.CompletedTask;
            });
        });
}
