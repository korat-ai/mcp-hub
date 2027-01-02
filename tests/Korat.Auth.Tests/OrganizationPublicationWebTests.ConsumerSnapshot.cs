using System.Data;
using System.Data.Common;
using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Orleans;
using Orleans.Runtime;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static SpaceMcpConsumerSessionsGrain ConsumerRegistry(ApprovedOpening opening,
        Func<string, ISpaceMcpAggregatorGrain> resolve)
    {
        var context = InvalidationFake<IGrainContext>((method, _) => method.Name == "get_GrainId"
            ? GrainId.Create("consumer", opening.Consumer.Value)
            : throw new NotSupportedException(method.Name));
        var factory = InvalidationFake<IGrainFactory>((method, args) => method.Name == nameof(IGrainFactory.GetGrain)
            ? resolve(Assert.IsType<string>(args![0])) : throw new NotSupportedException(method.Name));
        var runtime = InvalidationFake<IGrainRuntime>((method, _) => method.Name switch
        {
            "get_GrainFactory" => factory,
            nameof(IGrainRuntime.DeactivateOnIdle) => null,
            _ => throw new NotSupportedException(method.Name)
        });
        return new(NullLogger<SpaceMcpConsumerSessionsGrain>.Instance, context, runtime, opening.ReceiverDatabases);
    }

    [Fact]
    public Task ConsumerSnapshotKeepsOneViewAcrossPagesAndReapprovalDuringFanOut()
    {
        var pause = new ConsumerPagePause();
        return WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = timeout.Token;
            var handles = Enumerable.Range(1, 65).Select(i => i.ToString("X32")).ToArray();
            foreach (var handle in handles.Reverse())
                await ReserveReceiverAsync(opening, handle, ct);

            var called = new List<(string Handle, MemberServicePin? Pin)>();
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var binding = new SpaceMcpBinding(opening.Consumer.Value, opening.Pin.SpaceId) { Member = opening.Pin };
            ISpaceMcpAggregatorGrain Resolve(string handle) =>
                InvalidationFake<ISpaceMcpAggregatorGrain>((op, args) =>
                {
                    if (op.Name == nameof(ISpaceMcpAggregatorGrain.GetBindingAsync)) return Task.FromResult(binding);
                    if (op.Name == nameof(ISpaceMcpAggregatorGrain.TerminateMemberAsync))
                    {
                        called.Add((handle, (MemberServicePin?)args![0]));
                        return Task.FromResult(true);
                    }
                    called.Add((handle, null));
                    waiting.TrySetResult();
                    return release.Task;
                });

            var previous = ConsumerRegistry(opening, Resolve);
            await previous.RegisterAsync("legacy");
            Assert.Equal(handles.Append("legacy").Order(), (await previous.ListAsync()).Order());
            var registry = ConsumerRegistry(opening, Resolve);
            var page = await registry.ReadPageAsync(null, 64);
            Assert.NotEqual((await previous.ReadPageAsync(null, 64)).Generation, page.Generation);
            Assert.Empty(page.Entries);
            Assert.Equal(handles, (await registry.ListAsync()).Order());
            await registry.RegisterAsync("owner");
            await registry.RegisterAsync(handles[0]); // a stale duplicate cannot force unconditional teardown
            var late = new string('F', 32);
            var fresh = MintIntentHandle();
            pause.PauseFirstRead = true;
            var revoking = registry.TerminateAllAsync();
            try
            {
                await Task.WhenAny(pause.Written.Task, revoking).WaitAsync(ct);
                Assert.False(revoking.IsCompleted);
                await ReserveReceiverAsync(opening, late, ct);
                pause.Release.TrySetResult();
                await Task.WhenAny(waiting.Task, revoking).WaitAsync(ct);
                Assert.False(revoking.IsCompleted);

                // A separate reader already sees the exact committed cut while the
                // owner's teardown waits. The later handle sorts after both pages.
                await using var witness = await opening.Databases.CreateDbContextAsync(ct);
                var index = witness.Set<MemberConsumerRegistration>().AsNoTracking();
                Assert.Equal(handles, (await index.Where(s => s.Closed).Select(s => s.Handle).ToArrayAsync(ct)).Order());
                Assert.Equal(late, await index.Where(s => !s.Closed).Select(s => s.Handle).SingleAsync(ct));
                await registry.UnregisterAsync("owner");
                await registry.RegisterAsync("owner");
                await opening.Withdraw();
                var renewed = await opening.Reapprove();
                Assert.Equal(opening.Consumer, renewed.Consumer);
                Assert.NotEqual(opening.Pin.ActivationId, renewed.Pin.ActivationId);
                await ReserveReceiverAsync(renewed, fresh, ct);
            }
            finally
            {
                pause.Release.TrySetResult();
                release.TrySetResult();
                await revoking.WaitAsync(ct);
            }
            Assert.Equal(new[] { "owner", late, fresh }.Order(), (await registry.ListAsync()).Order());
            Assert.Equal("owner", Assert.Single(called, c => c.Pin is null).Handle);
            Assert.Equal(handles, called.Where(c => c.Pin == opening.Pin).Select(c => c.Handle).Order());
            Assert.Equal(handles.Length + 1, called.Count);
        }, pause);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ConsumerSnapshotConcurrentClosePreservesFanOutAndSecondPageFailureRollsBack(bool failSecondPage)
    {
        var pause = new ConsumerPagePause { FailSecondPage = failSecondPage };
        return WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = timeout.Token;
            var handles = Enumerable.Range(1, 65).Select(i => i.ToString("X32")).ToArray();
            foreach (var handle in handles[..64]) await ReserveReceiverAsync(opening, handle, ct);
            var last = await ReserveReceiverAsync(opening, handles[^1], ct);
            var late = new string('F', 32);
            var calls = new List<(string Handle, string Method, object? Pin)>();
            var binding = new SpaceMcpBinding(opening.Consumer.Value, opening.Pin.SpaceId) { Member = opening.Pin };
            var registry = ConsumerRegistry(opening, handle =>
                InvalidationFake<ISpaceMcpAggregatorGrain>((method, args) =>
                {
                    if (method.Name == nameof(ISpaceMcpAggregatorGrain.GetBindingAsync)) return Task.FromResult(binding);
                    calls.Add((handle, method.Name, args?.FirstOrDefault()));
                    return Task.FromResult(true);
                }));
            await registry.RegisterAsync("owner");
            var revoking = registry.TerminateAllAsync();
            try
            {
                await Task.WhenAny(pause.Written.Task, revoking).WaitAsync(ct);
                Assert.False(revoking.IsCompleted);
                // An independent close of row 65 used to cause a serialization
                // failure, rolling back all 64 and skipping even the owner.
                if (!failSecondPage) await last.CloseIndexAsync(ct);
                await ReserveReceiverAsync(opening, late, ct);
            }
            finally { pause.Release.TrySetResult(); }

            if (failSecondPage)
            {
                var error = await Record.ExceptionAsync(() => revoking.WaitAsync(ct));
                Assert.Same(pause.Failure, error?.GetBaseException());
                Assert.Empty(calls);
                Assert.Equal(handles.Append(late).Append("owner").Order(), (await registry.ListAsync()).Order());
                return;
            }

            await revoking.WaitAsync(ct);
            Assert.Equal(late, Assert.Single(await registry.ListAsync()));
            Assert.Equal("owner", Assert.Single(calls,
                c => c.Method == nameof(ISpaceMcpAggregatorGrain.TerminateAsync)).Handle);
            Assert.Equal(handles, calls.Where(c => c.Method == nameof(ISpaceMcpAggregatorGrain.TerminateMemberAsync)
                && Equals(c.Pin, opening.Pin)).Select(c => c.Handle).Order());
            Assert.Equal(handles.Length + 1, calls.Count);
        }, pause);
    }

    private sealed class ConsumerPagePause : DbCommandInterceptor
    {
        internal readonly TaskCompletionSource Written = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool PauseFirstRead;
        internal bool FailSecondPage;
        internal readonly IOException Failure = new("Synthetic failure after the second page update.");

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (PauseFirstRead && command.CommandText.Contains(
                    """FROM "MemberConsumerRegistrations" WHERE "Handle" >""", StringComparison.Ordinal)
                && Written.TrySetResult())
            {
                Assert.Equal(IsolationLevel.RepeatableRead, command.Transaction?.IsolationLevel);
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
            return result;
        }

        public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (!command.CommandText.StartsWith("UPDATE \"MemberConsumerRegistrations\"", StringComparison.Ordinal))
                return result;
            if (result == 64 && !PauseFirstRead && Written.TrySetResult())
            {
                Assert.Equal(IsolationLevel.ReadCommitted, command.Transaction?.IsolationLevel);
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
            else if (FailSecondPage && result == 1 && Written.Task.IsCompleted)
                throw Failure;
            return result;
        }
    }

    [Fact]
    public Task ConsumerSnapshotRoutesOnlyMatchingPinsAndLeavesIndependentEmployeeAndReceiversAlone() =>
        WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var client = CreateRenewalClient(reader);
            var (_, _, member, peer) = await ApproveRegisteredRunbooksAsync(
                writer, reader, client, owner, reviewer, employee, colleague, clock);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = limit.Token;
            var opening = member.Opening;
            var other = MintIntentHandle();
            var independent = await ReserveReceiverAsync(peer.Opening, other, ct);
            var pin = opening.Pin;
            var original = new SpaceMcpBinding(opening.Consumer.Value, pin.SpaceId) { Member = pin };
            SpaceMcpBinding?[] bindings =
            [
                original, null, original with { Member = null },
                original with { ConsumerId = peer.Opening.Consumer.Value },
                original with { SpaceId = "different" },
                original with { Member = pin with { Stamp = new string('0', 64) } },
                original with { Member = pin with { ActivationId = Guid.NewGuid() } },
                original with { Member = pin with { GrantId = peer.Opening.Pin.GrantId } },
                original with { Member = pin with { AccountId = peer.Opening.Pin.AccountId } }
            ];
            var handles = bindings.Select(_ => MintIntentHandle()).ToArray();
            foreach (var handle in handles)
                await ReserveReceiverAsync(opening, handle, ct);
            var visits = new List<string>();
            var terminations = new List<(string Handle, string Method, object? Pin)>();
            var registry = ConsumerRegistry(opening, handle =>
            {
                visits.Add(handle);
                return InvalidationFake<ISpaceMcpAggregatorGrain>((method, args) =>
                {
                    if (method.Name == nameof(ISpaceMcpAggregatorGrain.GetBindingAsync))
                        return Task.FromResult(bindings[Array.IndexOf(handles, handle)]);
                    terminations.Add((handle, method.Name, args?.FirstOrDefault()));
                    return Task.FromResult(false); // the target might have changed during the call
                });
            });
            await registry.RegisterAsync(other);
            Assert.Equal(handles.Order(), (await registry.ListAsync()).Order());
            await registry.TerminateAllAsync();
            await registry.RegisterAsync(handles[0]);
            await registry.TerminateAllAsync();
            Assert.Empty(await registry.ListAsync());
            Assert.Equal(handles.Order(), visits.Order());
            var call = Assert.Single(terminations);
            Assert.Equal(handles[0], call.Handle);
            Assert.Equal(nameof(ISpaceMcpAggregatorGrain.TerminateMemberAsync), call.Method);
            Assert.Equal(pin, call.Pin);
            Assert.Equal(other, Assert.Single(await ConsumerRegistry(peer.Opening,
                _ => throw new InvalidOperationException()).ListAsync()));
            Assert.True(await independent.StartAsync(ct));
            await using var db = await opening.Databases.CreateDbContextAsync(ct);
            Assert.False(await db.Set<MemberReceiverStop>().AnyAsync(s => s.BlockedAt != null || s.DrainedAt != null, ct));
            Assert.False(await db.Set<MemberActivation>().AnyAsync(a => a.InvalidationCompletedAt != null, ct));
        });

    [Fact]
    public async Task ConsumerSnapshotInMemoryKeepsOwnerRegistrationsLocal()
    {
        var databases = new EnvelopeSecurityAcceptanceTests.TestDbContextFactory(new(), Guid.NewGuid().ToString());
        var members = await MemberConsumerSnapshot.ReadAsync(databases, "owner", [new(1, "legacy")], close: true);
        Assert.Empty(members.Shadowed);
        Assert.Empty(members.Open);
    }

    [Fact]
    public Task ConsumerSnapshotDistinguishesMissingCurrentIndexFromKnownOldSchema() =>
        WithApprovedOpeningAsync(async opening =>
        {
            await using var db = await opening.Databases.CreateDbContextAsync();
            // Issue before opening coverage exists, then exercise the index
            // on today's schema and the older fallback in the same database.
            await UpgradeMemberFixtureAsync(db);
            var calls = new List<string>();
            var registry = ConsumerRegistry(opening, handle =>
            {
                calls.Add(handle);
                return InvalidationFake<ISpaceMcpAggregatorGrain>((_, _) => Task.CompletedTask);
            });
            await registry.RegisterAsync("owner");
            await db.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "MemberConsumerRegistrations" RENAME TO "MissingConsumerFixture" """);
            try
            {
                Assert.Equal(PostgresErrorCodes.UndefinedTable,
                    (await Assert.ThrowsAsync<PostgresException>(() => registry.ListAsync())).SqlState);
                Assert.Equal(PostgresErrorCodes.UndefinedTable,
                    (await Assert.ThrowsAsync<PostgresException>(() => registry.TerminateAllAsync())).SqlState);
                Assert.Empty(calls);
            }
            finally
            {
                await db.Database.ExecuteSqlRawAsync(
                    """ALTER TABLE "MissingConsumerFixture" RENAME TO "MemberConsumerRegistrations" """);
            }

            await db.GetService<IMigrator>().MigrateAsync(MemberReceiverStopsMigration);
            Assert.Equal("owner", Assert.Single(await registry.ListAsync()));
            await registry.TerminateAllAsync();
            Assert.Equal("owner", Assert.Single(calls));
            Assert.Empty(await registry.ListAsync());
        }, initialMigration: TransferMigration, datedAccess: true);
}
