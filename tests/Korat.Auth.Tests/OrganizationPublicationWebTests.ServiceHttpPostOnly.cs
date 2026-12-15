using System.Net;
using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.Persistence;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ServiceHttpGet405CannotEraseAnExpiredWindowWhenTheTimerIsLate() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var employee = await OpenHttpDispatchSessionAsync(opening);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            var authority = new IdleNotificationAuthority(opening.Authority, employee.Id, "hung");
            var getStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allow405 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var transport = new NotificationsHttpTransport(getResponse: async (_, ct) =>
            {
                getStarted.TrySetResult();
                await allow405.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
            });

            await WithNotificationProxyAsync(opening, authority, transport, clock, async probe =>
            {
                var ct = probe.Token;
                probe.Initialize(employee, 10);
                Assert.Equal(10, (await probe.ReadFrame(employee))["id"]!.GetValue<int>());
                probe.Initialized(employee);
                await getStarted.Task.WaitAsync(ct);
                probe.ListTools(employee, 11); // FIFO barrier for the reader handle
                Assert.Equal(11, (await probe.ReadFrame(employee))["id"]!.GetValue<int>());
                var reader = probe.NotificationCompletion(employee);
                Assert.NotNull(reader);
                try
                {
                    clock.Advance(MemberDispatchProtocol.RenewAfter);
                    await authority.FaultedRenewal.Task.WaitAsync(ct);
                    var remaining = MemberDispatchProtocol.Lifetime - MemberDispatchProtocol.RenewAfter;
                    await clock.WaitForTimerAsync(remaining, ct);
                    // The 405 continuation wins the race against the due timer.
                    clock.Advance(remaining, fireTimers: false);
                    allow405.TrySetResult();
                    await reader.WaitAsync(ct);
                    Assert.Null(probe.NotificationCompletion(employee));
                    await probe.ExpectClosedAsync(opening, employee);
                }
                finally { authority.Resume.TrySetResult(); }
                clock.Advance(MemberDispatchProtocol.Lifetime);
                Assert.Equal(new[] { "initialize:10", "notifications/initialized", "GET", "tools/list" },
                    transport.Sent.ToArray());
                probe.AssertEmpty();
            });
        });

    [Fact]
    public Task ServiceHttpGet405EndsRenewalAndKeepsEmployeePostWorking() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var employee = await OpenHttpDispatchSessionAsync(opening);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            var getStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allow405 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var transport = new NotificationsHttpTransport(getResponse: async (request, ct) =>
            {
                Assert.Equal("upstream-10", request.Headers.GetValues("Mcp-Session-Id").Single());
                getStarted.TrySetResult();
                await allow405.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
            });

            await WithNotificationProxyAsync(opening, opening.Authority, transport, clock, async probe =>
            {
                async Task CheckRunbookAsync(int id)
                {
                    probe.ReadRunbook(employee, id);
                    var reply = await probe.ReadFrame(employee);
                    Assert.Equal(id, reply["id"]!.GetValue<int>());
                    Assert.Null(reply["error"]);
                    Assert.Equal(AdmissionSourceName, reply["result"]!["content"]![0]!["text"]!.GetValue<string>());
                    Assert.Equal("SYNTHETIC-RUNBOOK-RELEASE-ROLLBACK-v1",
                        reply["result"]!["structuredContent"]!["reference"]!.GetValue<string>());
                }

                probe.Initialize(employee, 10);
                var init = await probe.ReadFrame(employee);
                Assert.Equal(10, init["id"]!.GetValue<int>());
                Assert.True(init["result"]!["capabilities"]!["tools"]!["listChanged"]!.GetValue<bool>());
                probe.Initialized(employee);
                await getStarted.Task.WaitAsync(probe.Token);
                await clock.WaitForTimerAsync(MemberDispatchProtocol.RenewAfter, probe.Token);

                // This POST also puts the observation after the FIFO worker stored the GET task.
                await CheckRunbookAsync(11);
                var completion = probe.NotificationCompletion(employee);
                Assert.NotNull(completion);
                Assert.False(completion.IsCompleted);
                allow405.TrySetResult();
                await completion.WaitAsync(probe.Token);
                Assert.False(clock.HasTimerAt(MemberDispatchProtocol.RenewAfter));

                var elapsed = MemberDispatchProtocol.Lifetime + TimeSpan.FromTicks(1);
                clock.Advance(elapsed);
                opening.Clock.Now += elapsed;
                await CheckRunbookAsync(12);

                var (session, receipt) = await ReadAdmissionReceiverAsync(opening, employee.Id);
                Assert.Equal(SessionStatus.Active, Assert.IsType<SessionRecord>(session).Status);
                Assert.False(Assert.IsType<MemberSessionReceipt>(receipt).Sealed);
                Assert.Equal(new[] { "initialize:10", "notifications/initialized", "GET", "tools/call", "tools/call" },
                    transport.Sent.ToArray());
                probe.AssertEmpty();
            });
        });
}
