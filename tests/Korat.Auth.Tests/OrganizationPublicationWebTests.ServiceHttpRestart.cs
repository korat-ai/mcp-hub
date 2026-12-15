using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Persistence;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ServiceHttpRestartCannotInferWorkerExitFromASealedAdmission() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            var release = NewStopSignal();
            using var stream = new IdleNotificationStream(release.Task);
            using var transport = new NotificationsHttpTransport(_ => stream);

            // Read the same reservation from a fresh database context every time.
            // No local worker reference or stop acknowledgement reaches recovery.
            async Task CheckRecoveryPassAsync()
            {
                var peers = new RestartTransports();
                var unknown = new List<int>();
                await RunRestartPassAsync(opening, peers, turn =>
                {
                    if (turn.Page.SealedReceipts > 0) unknown.Add(turn.Page.Unknown);
                    return Task.CompletedTask;
                });
                Assert.Equal(opening.Pin, Assert.Single(peers.AggregatorCalls).Pin);
                Assert.Equal(1, Assert.Single(unknown));

                var page = await SealOpeningEvidenceAsync(opening);
                var item = Assert.Single(page.Items);
                Assert.Equal(opening.Pin, item.Pin);
                Assert.Equal(session.Id.Value, item.Backend?.SessionId);
                Assert.Equal(McpServerTransports.HttpCloud, item.Backend?.Transport);
                Assert.Equal(1, page.Sealed);
                Assert.Equal(MemberOpeningRecovery.Admission.RequiresTransport, item.Evidence);
                Assert.True(item.PendingChild);
                await AssertRestartStillPendingAsync(opening);
            }

            await WithNotificationProxyAsync(opening, opening.Authority, transport, clock, async probe =>
            {
                var ct = probe.Token;
                try
                {
                    await InitializeHttpStopSessionAsync(probe, session, 10);
                    await stream.WaitForReadAsync(ct);
                    await clock.WaitForTimerAsync(MemberDispatchProtocol.RenewAfter, ct);
                    var execution = probe.Proxy.ObserveExecution(session.Id, session.AgentConnectionId);
                    Assert.NotNull(execution);
                    await opening.Withdraw();
                    clock.Advance(MemberDispatchProtocol.RenewAfter);
                    await stream.Cancelled.Task.WaitAsync(ct);
                    await probe.ExpectClosedAsync(opening, session);

                    // Even a successful conditional close of the parent and a saved
                    // recovery pass can coexist with a reader still inside ReadAsync.
                    await CheckRecoveryPassAsync();
                    Assert.False(execution.Stopped.IsCompleted);
                    release.TrySetResult();
                    // The database recovery pass has its own deadline. Measure
                    // reader shutdown from release, independently of that pass.
                    await execution.Stopped.WaitAsync(TimeSpan.FromSeconds(15));
                    Assert.True(stream.Released.Task.IsCompletedSuccessfully);
                }
                finally { release.TrySetResult(); }
            });

            await MakeInvalidationDueAsync(opening.Databases, opening.Pin.ActivationId);
            await CheckRecoveryPassAsync();
        });
}
