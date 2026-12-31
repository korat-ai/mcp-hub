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
    private static async Task RevokeRecoveryApprovalAsync(EmployeeListCard seed, CancellationToken ct)
    {
        var pin = seed.Opening.Pin;
        var request = await (from activation in seed.Db.Set<MemberActivation>().AsNoTracking()
                             join original in seed.Db.Set<MemberServiceRequest>().AsNoTracking()
                                 on activation.RequestId equals original.Id
                             where activation.Id == pin.ActivationId && activation.GrantId == pin.GrantId
                             select original).SingleAsync(ct);
        var approval = Assert.Single((await ReadRequestsAsync(seed.Owner)).Received, r => r.Id == request.Id);
        await AssertRevocationOfferAsync(seed.Owner, "received", request.Id, expected: true);
        Assert.True(approval.Status == "approved" &&
            approval.Version == request.Version && approval.EmployeeId == pin.AccountId);
        Assert.Equal(System.Net.HttpStatusCode.NoContent, await ActOnRequestAsync(seed.Owner, approval, "revoke"));
        await AssertOwnerRevokedRequestAsync(seed.Db, request, seed.Owner, seed.Clock.Now);
    }

    // The same clean shutdown evidence exists in both cases. Only the original
    // sender can record that it did not invoke the tool.
    private static async Task<int> PrepareRecoveryExitAsync(RecoveryCase sample)
    {
        void MarkStage(string stage)
        {
            var path = Handshake("checking.EmployeeProcessOperator");
            File.WriteAllText(path + ".tmp", $"recovery-exit.{sample.Name} incomplete unknown stage={stage}",
                System.Text.Encoding.ASCII);
            File.Move(path + ".tmp", path, overwrite: true);
        }

        MarkStage("fixture");
        await WithEmployeeListStatusAsync(PrepareQueueAsync, reviewSeconds: 3600, restrictedEnrollment: true);
        return 5;

        Task PrepareQueueAsync(EmployeeListCard seed)
        {
            MarkStage("queue");
            return WithQueuedConnectionAsync(seed, (source, queue) => PrepareAsync(seed, source, queue));
        }

        async Task PrepareAsync(EmployeeListCard seed, InstalledConnection source, QueuedReads queue)
        {
            var ct = source.Token;
            var dispatch = QueuedOffer(await QueuedTicketAsync(source), 393);
            MarkStage("reserve");
            await using var senderScope = seed.ReaderServices.CreateAsyncScope();
            var sender = senderScope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var reservation = Guid.NewGuid();
            var permit = Assert.IsType<MemberStartPermit>(await sender.ReserveActionStartAsync(dispatch, reservation, ct));
            Assert.True(await sender.ActionStartCurrentAsync(permit, false, ct));

            MarkStage("drain");
            await using var scope = seed.WriterServices.CreateAsyncScope();
            var recovery = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var removal = sample.ByOwner ? seed with { Withdraw = () => RevokeRecoveryApprovalAsync(seed, ct) } : seed;
            var claim = await DrainActionOpeningAsync(removal, source, dispatch, recovery);
            Assert.False(await sender.ActionStartCurrentAsync(permit, false, ct));
            if (sample.State == "skipped")
            {
                MarkStage("finish");
                Assert.True(await sender.FinishActionStartAsync(dispatch, reservation, "skipped", ct));
            }

            MarkStage("save");
            var work = new MemberInvalidationQueue(seed.Opening.Databases);
            Assert.True(await work.SaveAsync(claim, TimeSpan.Zero, ct));
            RecoveryLease? lease = null;
            if (sample.Held)
            {
                // Take the next turn through the real queue and disappear
                // before saving its first page. Never move the database clock.
                MarkStage("claim");
                var held = Assert.IsType<MemberInvalidationProgress>(
                    await work.ClaimAsync(TimeSpan.FromSeconds(15), ct));
                Assert.Equal((claim.OrganizationId, claim.ActivationId), (held.OrganizationId, held.ActivationId));
                Assert.NotNull(held.ClaimId);
                Assert.NotEqual(claim.ClaimId, held.ClaimId);
                lease = new(held.ClaimId.Value, held.DueAt);
            }
            MarkStage("ready");
            queue.AssertReceived(source);
            var ready = new RecoveryReady(Environment.ProcessId, seed.Db.Database.GetDbConnection().Database,
                dispatch.AttemptId, lease);
            Signal(sample.ReadyFile, JsonSerializer.Serialize(ready));
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
    }

    private static async Task<int> RunRecoveryResumeAsync(RecoveryCase sample, bool restored = false)
    {
        var ready = JsonSerializer.Deserialize<RecoveryReady>(await AwaitSignalAsync(sample.ReadyFile))!;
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
        var prior = await ReadWithdrawalStartAsync(ready, sample, db, resumed: false, ct);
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
        var work = new MemberInvalidationQueue(factory);
        var recovery = RecoveryPublications(factory, TimeProvider.System);
        var runner = new MemberInvalidationRunner(work,
            new(factory, _ => registry, Peer, (_, _) =>
            {
                Interlocked.Increment(ref backendStops);
                throw new InvalidOperationException("These backends are already closed.");
            }), recovery)
        {
            CompletionEnabled = true, CompletionTimeout = TimeSpan.FromSeconds(10), RetryDelay = TimeSpan.FromHours(1)
        };
        if (sample.Held)
            await CheckAbandonedTurnAsync(db, runner, work, recovery, restored ? sample.Name : null, ct);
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
            Assert.Equal(sample.State == "skipped", turn.Completed);
            Assert.Null(await runner.RunOnceAsync(ct));
            Assert.Equal(expectedStops, confirmedStops);
            Assert.Empty(handles);
            Assert.Equal(0, unexpectedCalls);
            Assert.Equal(0, backendStops);
            return 0;
        }
        throw new InvalidOperationException("The recovery pass did not finish.");
    }

    private static async Task CheckAbandonedTurnAsync(KoratDbContext db, MemberInvalidationRunner runner,
        MemberInvalidationQueue work, OrganizationPublications recovery, string? restoredCase, CancellationToken ct)
    {
        var stale = await db.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync(ct);
        var before = await ReadPendingCompletionAsync(db, ct);
        Task<DateTimeOffset> NowAsync() => db.Database.SqlQueryRaw<DateTimeOffset>(
            """SELECT clock_timestamp() AS "Value" """).SingleAsync(ct);
        // Restart and version handover must observe the live claim. A dump and
        // restore can outlast it. Never run a replacement early in that case.
        if (restoredCase is null)
        {
            Assert.Null(await runner.RunOnceAsync(ct));
            Assert.True(await NowAsync() < stale.DueAt);
        }
        await db.Database.ExecuteSqlAsync($"""
            SELECT pg_sleep(GREATEST(0, EXTRACT(epoch FROM ("DueAt" - clock_timestamp()))::double precision))
            FROM "MemberInvalidationProgress" WHERE "ActivationId" = {stale.ActivationId}
            """, ct);
        Assert.True(await NowAsync() >= stale.DueAt);

        // Even before a successor claims the item, a late checkpoint,
        // observation or completion from the previous turn must be rejected.
        stale.BackendNext = !stale.BackendNext;
        Assert.False(await work.SaveAsync(stale, TimeSpan.Zero, ct));
        Assert.False(await work.SaveAsync(stale, TimeSpan.FromHours(1), ct, MemberInvalidationDecision.Timeout));
        Assert.False(await recovery.TryCompleteMemberInvalidationAsync(stale, ct));
        Assert.Equivalent(before, await ReadPendingCompletionAsync(db, ct), strict: true);
        Assert.False(await db.Set<MemberInvalidationObservation>().AnyAsync(ct));
        if (restoredCase is not null)
            Signal($"restore-expiry.{restoredCase}", "late-writes-rejected");
    }
}
