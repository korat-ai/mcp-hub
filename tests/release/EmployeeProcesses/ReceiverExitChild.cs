using System.Text.Json;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static async Task<int> PrepareReceiverExitAsync(string stage)
    {
        await WithApprovedOpeningAsync(async opening =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = deadline.Token;
            var handle = MintIntentHandle();
            var receiver = await ReserveReceiverAsync(opening, handle, ct);
            Assert.True(await receiver.StartAsync(ct));
            var target = Assert.IsType<MemberTransferTarget>(receiver.TransferTarget);
            var reached = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task PauseAsync(CancellationToken token)
            {
                // Both callbacks have seen the original subscription return. Only one
                // has saved the receipt. Hold the callback past the router's own wait.
                if (stage == "after") await receiver.ConfirmAsync(token);
                reached.SetResult(token);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }

            var inspector = new McpToolCallInspector(new NotificationsNoopSink(), NullLogger<McpToolCallInspector>.Instance);
            await using var routes = new SessionRoutingTable(new NullRelayBackplane(), null!, inspector,
                _ => throw new NotSupportedException(), _ => throw new NotSupportedException(),
                NullLogger<SessionRoutingTable>.Instance, new MemberTransferStore(opening.ReceiverDatabases));
            var original = routes.BeginMemberStreamRegistration(SpaceMcpConsumerIdentity.SyntheticConnectionId(handle),
                new NatsRecipientIntegrationTests.RecordingWriter(), ct, receiver with { ConfirmAsync = PauseAsync });
            await original.Registered.WaitAsync(ct);
            Assert.True(original.IsActive);
            await opening.Withdraw();
            await receiver.CloseIndexAsync(ct);
            original.Close();
            var budget = await reached.Task.WaitAsync(ct);
            await original.Cleanup.WaitAsync(ct);
            Assert.True(budget.IsCancellationRequested);
            Assert.False(original.IsActive);
            var work = await ReadOpeningEvidenceProgressAsync(opening, ct);
            await using var db = await opening.Databases.CreateDbContextAsync(ct);
            var ready = new ReceiverExitReady(Environment.ProcessId, db.Database.GetDbConnection().Database,
                work.OrganizationId, opening.Pin.ActivationId, handle, target.ReceiverId);
            Signal(ReceiverReadyFile(stage), JsonSerializer.Serialize(ready));
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        });
        return 5;
    }

    private static async Task<int> ResumeReceiverExitAsync(string stage)
    {
        var ready = JsonSerializer.Deserialize<ReceiverExitReady>(await AwaitSignalAsync(ReceiverReadyFile(stage)))!;
        Assert.NotEqual(ready.Pid, Environment.ProcessId);
        Assert.Matches("^korat_orleans_[0-9a-f]{32}$", ready.Database);
        var address = new NpgsqlConnectionStringBuilder(RequireProcessFixture()) { Database = ready.Database, Pooling = false };
        await using var host = BuildActivationProvider(address.ConnectionString, TimeProvider.System);
        var factory = host.GetRequiredService<IDbContextFactory<KoratDbContext>>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var ct = deadline.Token;
        var registry = RecoveryRegistry();
        var closes = 0;
        ISpaceMcpAggregatorGrain Peer(string handle) =>
            InvalidationFake<ISpaceMcpAggregatorGrain>((method, args) =>
            {
                Assert.Equal(nameof(ISpaceMcpAggregatorGrain.TerminateMemberAsync), method.Name);
                Assert.Equal(ready.Handle, handle);
                Assert.Equal(ready.Activation, Assert.IsType<MemberServicePin>(Assert.Single(args!)).ActivationId);
                Interlocked.Increment(ref closes);
                return Task.FromResult(true);
            });
        var runner = new MemberInvalidationRunner(new(factory),
            new(factory, _ => registry, Peer, (_, _) => throw new InvalidOperationException()),
            RecoveryPublications(factory, TimeProvider.System))
        {
            CompletionEnabled = true, CompletionTimeout = TimeSpan.FromSeconds(10), RetryDelay = TimeSpan.FromHours(1)
        };

        var confirmed = stage == "after";
        var pending = 0;
        var drained = 0;
        for (var page = 0; page < 5; page++)
        {
            var turn = Assert.IsType<MemberInvalidationRunner.Turn>(await runner.RunOnceAsync(ct));
            Assert.True(turn.Saved);
            Assert.Equal((ready.Organization, ready.Activation), (turn.OrganizationId, turn.ActivationId));
            pending += turn.Page.PendingReceivers;
            drained += turn.Page.DrainedReceivers;
            if (!turn.PassEnded) continue;
            Assert.Equal(1, closes);
            Assert.Equal(confirmed ? (0, 1) : (1, 0), (pending, drained));
            Assert.Equal(confirmed, turn.Completed);
            Assert.Null(await runner.RunOnceAsync(ct));
            return 0;
        }
        throw new InvalidOperationException("The receiver recovery pass did not finish.");
    }
}
