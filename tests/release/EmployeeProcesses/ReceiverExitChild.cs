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
    // Only the synthetic opening identity crosses this private handshake.
    private sealed record ReceiverNeighborPlan(string Database, DateTimeOffset Now, MemberServicePin Pin, string Consumer);

    private static async Task<int> PrepareReceiverExitAsync(string stage)
    {
        if (NeighborCase(stage) is not null || IsTransferExit(stage))
        {
            var plan = JsonSerializer.Deserialize<ReceiverNeighborPlan>(await AwaitSignalAsync($"{stage}.plan"))!;
            Assert.Matches("^korat_orleans_[0-9a-f]{32}$", plan.Database);
            var address = new NpgsqlConnectionStringBuilder(RequireProcessFixture()) { Database = plan.Database, Pooling = false };
            var clock = new ReviewClock { Now = plan.Now };
            await using var host = BuildActivationProvider(address.ConnectionString, clock);
            var databases = host.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            var policy = new MemberServicePolicy(host.GetRequiredService<IServiceScopeFactory>(), clock);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var receiver = Assert.IsType<MemberReceiverReservation>(await policy.ReserveReceiverAsync(
                plan.Pin, new(plan.Consumer), MintIntentHandle(), deadline.Token));
            if (IsTransferExit(stage))
                return await HoldClaimedTransferAsync(stage, plan, receiver, databases, deadline.Token);
            await HoldReceiverExitAsync(stage, receiver, databases, databases, plan.Pin.ActivationId, async () =>
            {
                Signal($"{stage}.registered", "active");
                Assert.Equal("revoked", await AwaitSignalAsync($"{stage}.close", 45));
            }, deadline.Token);
            return 5;
        }

        await WithApprovedOpeningAsync(async opening =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var receiver = await ReserveReceiverAsync(opening, MintIntentHandle(), deadline.Token);
            await HoldReceiverExitAsync(stage, receiver, opening.ReceiverDatabases, opening.Databases,
                opening.Pin.ActivationId, opening.Withdraw, deadline.Token);
        });
        return 5;
    }

    private static SessionRoutingTable ReceiverExitRoutes(IDbContextFactory<KoratDbContext> databases)
    {
        var inspector = new McpToolCallInspector(new NotificationsNoopSink(), NullLogger<McpToolCallInspector>.Instance);
        return new SessionRoutingTable(new NullRelayBackplane(), null!, inspector,
            _ => throw new NotSupportedException(), _ => throw new NotSupportedException(),
            NullLogger<SessionRoutingTable>.Instance, new MemberTransferStore(databases));
    }

    private static async Task HoldReceiverExitAsync(string stage, MemberReceiverReservation receiver,
        IDbContextFactory<KoratDbContext> routesDb, IDbContextFactory<KoratDbContext> witness, Guid activation,
        Func<Task> withdraw, CancellationToken ct)
    {
        Assert.True(await receiver.StartAsync(ct));
        var target = Assert.IsType<MemberTransferTarget>(receiver.TransferTarget);
        var reached = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task PauseAsync(CancellationToken token)
        {
            // Both cleanup cases have seen the original subscription return. Only one
            // has saved the receipt. Hold the callback past the router's own wait.
            if (stage == "after") await receiver.ConfirmAsync(token);
            reached.SetResult(token);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }

        await using var routes = ReceiverExitRoutes(routesDb);
        // For live routes, only the supervisor can end this subscription.
        // A setup deadline firing during its database read must not trigger disposal.
        var live = stage == "open-index" || NeighborCase(stage) is not null;
        var lifetime = live ? CancellationToken.None : ct;
        var original = routes.BeginMemberStreamRegistration(SpaceMcpConsumerIdentity.SyntheticConnectionId(target.Handle),
            new NatsRecipientIntegrationTests.RecordingWriter(), lifetime,
            live ? receiver : receiver with { ConfirmAsync = PauseAsync });
        await original.Registered.WaitAsync(ct);
        Assert.True(original.IsActive);
        await withdraw();
        if (stage != "open-index") await receiver.CloseIndexAsync(ct);
        if (live)
        {
            Assert.Equal(stage == "open-index", await receiver.IsIndexedAsync(ct));
            Assert.True(original.IsActive);
            Assert.False(original.Cleanup.IsCompleted);
        }
        else
        {
            original.Close();
            var budget = await reached.Task.WaitAsync(ct);
            await original.Cleanup.WaitAsync(ct);
            Assert.True(budget.IsCancellationRequested);
            Assert.False(original.IsActive);
        }
        await using var db = await witness.CreateDbContextAsync(ct);
        var work = await db.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync(p => p.ActivationId == activation, ct);
        var ready = new ReceiverExitReady(Environment.ProcessId, db.Database.GetDbConnection().Database,
            work.OrganizationId, activation, target.Handle, target.ReceiverId);
        if (live) Assert.True(original.IsActive && !original.Cleanup.IsCompleted);
        Signal(ReceiverReadyFile(stage), JsonSerializer.Serialize(ready));
        await Task.Delay(Timeout.InfiniteTimeSpan, lifetime);
    }

    private static async Task<int> ResumeReceiverExitAsync(string stage, bool retry = false)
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
        Assert.Empty((await registry.ReadPageAsync(null, 1)).Entries);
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
        var followUp = stage == "open-index" && !retry;
        var runner = new MemberInvalidationRunner(new(factory),
            new(factory, _ => registry, Peer, (_, _) => throw new InvalidOperationException()),
            RecoveryPublications(factory, TimeProvider.System))
        {
            CompletionEnabled = true, CompletionTimeout = TimeSpan.FromSeconds(10),
            RetryDelay = followUp ? FirstReceiverRetry : TimeSpan.FromHours(1)
        };

        var confirmed = stage == "after";
        var claimed = IsTransferExit(stage);
        var pending = 0;
        var drained = 0;
        var transfers = 0;
        var terminals = 0;
        for (var page = 0; page < 5; page++)
        {
            var turn = Assert.IsType<MemberInvalidationRunner.Turn>(await runner.RunOnceAsync(ct));
            Assert.True(turn.Saved);
            Assert.Equal((ready.Organization, ready.Activation), (turn.OrganizationId, turn.ActivationId));
            // The runner catches failed close calls. Do not let an unexpected
            // call against a live neighbor disappear into a pending result.
            // An admitted backend counts as a pending child even when its session is terminal.
            // Its opening must still have both the original receiver and the unfinished transfer.
            Assert.Equal(claimed ? turn.Page.PendingTransfers : 0, turn.Page.Unknown);
            Assert.Equal(0, turn.Page.UnknownTransfers);
            transfers += turn.Page.PendingTransfers;
            terminals += turn.Page.StoredTerminal;
            Assert.Equal(0, turn.Page.BackendAttempts);
            pending += turn.Page.PendingReceivers;
            drained += turn.Page.DrainedReceivers;
            if (!turn.PassEnded) continue;
            Assert.Equal(1, closes);
            Assert.Equal(confirmed ? (0, 1) : (1, 0), (pending, drained));
            Assert.Equal(claimed ? (1, 1) : (0, 0), (transfers, terminals));
            Assert.Equal(confirmed, turn.Completed);
            // On a slow host the short retry may already be due. Only a fresh worker may take it.
            if (!followUp) Assert.Null(await runner.RunOnceAsync(ct));
            return 0;
        }
        throw new InvalidOperationException("The receiver recovery pass did not finish.");
    }
}
