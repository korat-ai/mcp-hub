using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    // The same clean shutdown evidence exists in both cases. Only the original
    // sender can record that it did not invoke the tool.
    private static async Task<int> PrepareRecoveryExitAsync(string stage)
    {
        await WithEmployeeListStatusAsync(seed => WithQueuedConnectionAsync(seed, async (source, queue) =>
        {
            var ct = source.Token;
            var dispatch = QueuedOffer(await QueuedTicketAsync(source), 393);
            await using var senderScope = seed.ReaderServices.CreateAsyncScope();
            var sender = senderScope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var reservation = Guid.NewGuid();
            var permit = Assert.IsType<MemberStartPermit>(await sender.ReserveActionStartAsync(dispatch, reservation, ct));
            Assert.True(await sender.ActionStartCurrentAsync(permit, false, ct));

            await using var scope = seed.WriterServices.CreateAsyncScope();
            var recovery = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var claim = await DrainActionOpeningAsync(seed, source, dispatch, recovery);
            Assert.False(await sender.ActionStartCurrentAsync(permit, false, ct));
            if (stage == "skipped")
                Assert.True(await sender.FinishActionStartAsync(dispatch, reservation, "skipped", ct));

            // Leave a real, due checkpoint. The next process must claim it
            // through the queue, without modifying any timestamps.
            Assert.True(await new MemberInvalidationQueue(seed.Opening.Databases).SaveAsync(claim, TimeSpan.Zero, ct));
            queue.AssertReceived(source);
            var ready = new RecoveryReady(Environment.ProcessId, seed.Db.Database.GetDbConnection().Database,
                dispatch.AttemptId);
            Signal(RecoveryReadyFile(stage), JsonSerializer.Serialize(ready));
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }), reviewSeconds: 3600, restrictedEnrollment: true);
        return 5;
    }

    private static async Task<int> RunRecoveryResumeAsync(string stage)
    {
        var ready = JsonSerializer.Deserialize<RecoveryReady>(await AwaitSignalAsync(RecoveryReadyFile(stage)))!;
        Assert.NotEqual(ready.Pid, Environment.ProcessId);
        Assert.Matches("^korat_orleans_[0-9a-f]{32}$", ready.Database);
        var address = new NpgsqlConnectionStringBuilder(RequireProcessFixture())
        {
            Database = ready.Database, Pooling = false
        };
        await using var host = new ServiceCollection()
            .AddDbContextFactory<KoratDbContext>(options => options.UseNpgsql(address.ConnectionString))
            .BuildServiceProvider();
        var factory = host.GetRequiredService<IDbContextFactory<KoratDbContext>>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var ct = timeout.Token;
        await using var db = await factory.CreateDbContextAsync(ct);
        var prior = await ReadWithdrawalStartAsync(ready, stage, db, resumed: false, ct);
        var registry = RecoveryRegistry();
        // Even with an empty live registry, the recovery scan must visit
        // each durable handle once. A peer may only receive a matching close.
        var handles = await db.Set<MemberHandleIntent>().AsNoTracking().ToDictionaryAsync(h => h.Handle, ct);
        Assert.NotEmpty(handles);
        var expectedStops = await db.Set<MemberHttpExecution>().CountAsync(ct);
        Assert.True(expectedStops > 0);
        var confirmedStops = 0;
        var unexpectedCalls = 0;
        ISpaceMcpAggregatorGrain Peer(string handle) =>
            InvalidationFake<ISpaceMcpAggregatorGrain>((method, args) =>
            {
                if (method.Name == nameof(ISpaceMcpAggregatorGrain.TerminateMemberAsync)
                    && args is [MemberServicePin pin] && handles.Remove(handle, out var saved)
                    && (pin.ActivationId, pin.GrantId, pin.Stamp) == (saved.ActivationId, saved.GrantId, saved.Stamp))
                    return Task.FromResult(true);
                Interlocked.Increment(ref unexpectedCalls);
                throw new InvalidOperationException("Expected one conditional close per original handle.");
            });
        var backendStops = 0;
        var runner = new MemberInvalidationRunner(new(factory),
            new(factory, _ => registry, Peer, (_, _) =>
            {
                Interlocked.Increment(ref backendStops);
                throw new InvalidOperationException("These backends are already closed.");
            }), RecoveryPublications(factory, TimeProvider.System))
        {
            CompletionEnabled = true, CompletionTimeout = TimeSpan.FromSeconds(10), RetryDelay = TimeSpan.FromHours(1)
        };
        for (var page = 0; page < 5; page++)
        {
            var turn = Assert.IsType<MemberInvalidationRunner.Turn>(await runner.RunOnceAsync(ct));
            Assert.Equal((prior.History.Organization, prior.History.Activation), (turn.OrganizationId, turn.ActivationId));
            Assert.True(turn.Saved);
            // Admitted children still count as unresolved by the admission
            // scan. The separate HTTP history must confirm both stops.
            Assert.Equal(turn.Page.ConfirmedHttpStops, turn.Page.Unknown);
            confirmedStops += turn.Page.ConfirmedHttpStops;
            if (!turn.PassEnded) continue;
            Assert.Equal(stage == "skipped", turn.Completed);
            Assert.Null(await runner.RunOnceAsync(ct));
            Assert.Equal(expectedStops, confirmedStops);
            Assert.Empty(handles);
            Assert.Equal(0, unexpectedCalls);
            Assert.Equal(0, backendStops);
            return 0;
        }
        throw new InvalidOperationException("The recovery pass did not finish.");
    }
}
