using System.Data;
using System.Data.Common;
using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.GrainInterfaces;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public async Task EmployeeActionReaderCatalogAndDirectSelectionHaveBoundedReads()
    {
        var counter = new ActionPolicyQueryCounter();
        var small = await MeasureAsync(1);
        var large = await MeasureAsync(10_000);
        Assert.Equal(small, large);

        async Task<(int List, int Direct)> MeasureAsync(int size)
        {
            var names = Enumerable.Range(0, size).Select(i => $"synthetic_action_{i:D5}").ToArray();
            var initial = JsonSerializer.Serialize(names.Select(name => new { name }));
            var counts = (List: 0, Direct: 0);
            await WithEmployeeListStatusAsync(async card =>
            {
                var review = await ReviewActionPolicyAsync(card, card.ReaderServices);
                var rules = names.Select(name => ObservedRule(review, name)).ToArray();
                await SaveActionPolicyAsync(card, card.ReaderServices,
                    new(review.Basis, Guid.NewGuid(), MemberActionMode.Restricted, rules));
                var live = ReaderLive(card, review.Basis.SnapshotDigest);
                var host = card.WriterServices;
                var direct = await MeasureReadAsync(() => ReaderSelectAsync(card, live, names[^1], host: host));
                Assert.Equal(MemberActionClient.Selected, direct.Result.Client);
                Assert.NotNull(direct.Result.Ticket);
                var list = await MeasureReadAsync(() => ReaderListAsync(card, live, host: host));
                Assert.Equal(MemberActionClient.Selected, list.Result.Client);
                Assert.Equal(names, list.Result.Tools.Select(tool => tool.GetProperty("name").GetString())
                    .Order(StringComparer.Ordinal));
                AssertReaderWithheld(await ReaderSelectAsync(card, live, "synthetic_action_10000", host: host));
                counts = (list.Commands, direct.Commands);
            }, initial: initial, reviewSeconds: 3600, writerInterceptor: counter);
            return counts;
        }

        async Task<(T Result, int Commands)> MeasureReadAsync<T>(Func<Task<T>> read)
        {
            counter.Reset();
            counter.Armed = true;
            try
            {
                var result = await read();
                Assert.InRange(counter.Count, 1, 160);
                Assert.True(counter.PolicyCount >= 2);
                Assert.True(counter.ObservationCount >= 2);
                return (result, counter.Count);
            }
            finally { counter.Armed = false; }
        }
    }

    [Fact]
    public Task EmployeeActionReaderUsesTwoSnapshotsAndReleasesConnectionsBeforeWorkerReads()
    {
        var probe = new EmployeeReadTransactions();
        return WithEmployeeListStatusAsync(async card =>
        {
            var live = await RestrictEmployeeReaderAsync(card, card.ReaderServices, PolicyReading);
            var sequence = new List<string>();
            var keys = new List<MemberToolWitnessKey>();
            var openDuringWait = new List<bool>();
            var observed = live with
            {
                ReadLocal = key =>
                {
                    keys.Add(key);
                    sequence.Add("local");
                    return live.ReadLocal(key);
                },
                ReadWorker = async token =>
                {
                    sequence.Add("worker");
                    await Task.Yield();
                    openDuringWait.Add(probe.Connections.Any(c => c.State != ConnectionState.Closed));
                    return await live.ReadWorker(token);
                }
            };
            probe.Armed = true;
            var selected = await ReaderSelectAsync(card, observed, PolicyReading, host: card.WriterServices);
            probe.Armed = false;
            Assert.Equal(MemberActionClient.Selected, selected.Client);
            Assert.Equal(["local", "worker", "local", "worker"], sequence.Take(4));
            Assert.Equal("local", sequence[^1]);
            Assert.All(keys, key => Assert.Equal(card.Reads.Key, key));
            Assert.Equal([false, false], openDuringWait);
            Assert.Equal(2, probe.Transactions.Count);
            Assert.All(probe.Transactions.Values, isolation => Assert.Equal(IsolationLevel.RepeatableRead, isolation));
            Assert.All(probe.Connections, connection => Assert.Equal(ConnectionState.Closed, connection.State));
            Assert.Empty(card.Reads.Calls);
        }, initial: PolicyListing, reviewSeconds: 3600, writerInterceptor: probe);
    }

    private sealed class EmployeeReadTransactions : DbCommandInterceptor
    {
        internal bool Armed { get; set; }
        internal HashSet<DbConnection> Connections { get; } = [];
        internal Dictionary<Guid, IsolationLevel> Transactions { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Armed && command.CommandText.Contains("\"MemberActionPolicies\"", StringComparison.Ordinal))
            {
                Connections.Add(command.Connection!);
                var id = eventData.Context!.Database.CurrentTransaction!.TransactionId;
                Transactions[id] = command.Transaction!.IsolationLevel;
            }
            return new(result);
        }
    }

    [Fact]
    public Task EmployeeActionReaderRequiresMatchingExecutionAndChangeVersionAcrossWaits() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var live = await RestrictEmployeeReaderAsync(card, card.ReaderServices, PolicyReading);
            var installed = false;
            var workers = 0;
            var opening = live with
            {
                ReadLocal = key => installed ? live.ReadLocal(key) : null,
                ReadWorker = token => { workers++; return live.ReadWorker(token); }
            };
            AssertReaderWithheld(await ReaderListAsync(card, opening));
            AssertReaderWithheld(await ReaderSelectAsync(card, opening, PolicyReading));
            Assert.Equal(0, workers);
            Assert.Empty(card.Reads.Calls);
            installed = true;
            var ready = await ReaderListAsync(card, opening);
            Assert.Equal(MemberActionClient.Selected, ready.Client);
            Assert.Equal(PolicyReading, Assert.Single(ready.Tools).GetProperty("name").GetString());
            Assert.Equal(2, workers);
            var pending = await ReaderSelectAsync(card, live, PolicyReading);
            Assert.Equal(MemberActionClient.Selected, pending.Client);
            Assert.NotNull(pending.Ticket);
            var stamp = card.Reads.Stamp;
            var digest = await ReaderDigestAsync(card);
            MemberActionLive AgreeOn(MemberToolWorkerStamp value) => live with
            {
                ReadLocal = _ => new(value, digest),
                ReadWorker = _ => Task.FromResult<MemberToolWorkerStamp?>(value)
            };
            // Agreement between witnesses alone cannot replace the database binding.
            foreach (var wrong in new[] { stamp with { ExecutionId = Guid.NewGuid() },
                stamp with { StreamId = Guid.NewGuid() }, stamp with { ActivationVersion = Guid.NewGuid() },
                stamp with { ChangeVersion = Guid.Empty } })
            {
                AssertReaderWithheld(await ReaderListAsync(card, AgreeOn(wrong)));
                AssertReaderWithheld(await ReaderSelectAsync(card, AgreeOn(wrong), PolicyReading));
            }
            var other = stamp with { ChangeVersion = Guid.NewGuid() };
            var changed = AgreeOn(other);
            Assert.Equal(MemberActionClient.Selected, (await ReaderSelectAsync(card, changed, PolicyReading)).Client);
            AssertReaderWithheld(await ReaderRecheckAsync(card, changed, PolicyReading, pending.Ticket));
            var reads = 0;
            AssertReaderWithheld(await ReaderListAsync(card, live with
            {
                ReadWorker = _ => Task.FromResult<MemberToolWorkerStamp?>(++reads == 1 ? stamp : other)
            }));
            Assert.Equal(2, reads);
            // The installed catalog disappears after both worker responses
            // have matched. Only the final local read can see this change.
            var completed = 0;
            var removed = live with
            {
                ReadLocal = key => completed < 2 ? live.ReadLocal(key) : null,
                ReadWorker = token =>
                {
                    completed++;
                    return live.ReadWorker(token);
                }
            };
            AssertReaderWithheld(await ReaderListAsync(card, removed));
            Assert.Equal(2, completed);
            completed = 0;
            AssertReaderWithheld(await ReaderRecheckAsync(card, removed, PolicyReading, pending.Ticket));
            Assert.Equal(2, completed);
            AssertReaderWithheld(await ReaderSelectAsync(card, live with
            {
                ReadLocal = _ => new(stamp, new string('0', 64))
            }, PolicyReading));
            AssertReaderWithheld(await ReaderSelectAsync(card, live with
            {
                ReadWorker = _ => Task.FromException<MemberToolWorkerStamp?>(new InvalidOperationException("Synthetic fault"))
            }, PolicyReading));
        }, initial: PolicyListing, reviewSeconds: 3600);

    [Fact]
    public Task EmployeeActionReaderStopsWaitingForAnUnresponsiveWorkerAndPropagatesCallerCancellation() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var live = await RestrictEmployeeReaderAsync(card, card.ReaderServices, PolicyReading);
            var late = new TaskCompletionSource<MemberToolWorkerStamp?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken budget = default;
            var blocked = live with
            {
                ReadWorker = token => { budget = token; reached.TrySetResult(); return late.Task; }
            };
            using var caller = new CancellationTokenSource();
            using var stopped = new CancellationTokenSource();
            var retired = live with { ReadLocal = _ => { stopped.Cancel(); return null; } };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReaderListAsync(card, retired, ct: stopped.Token));
            var bound = TimeSpan.FromSeconds(5);
            try
            {
                var pending = ReaderSelectAsync(card, blocked, PolicyReading, ct: caller.Token);
                await reached.Task.WaitAsync(bound);
                caller.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(bound));
                budget = default;
                AssertReaderWithheld(await ReaderListAsync(card, blocked).WaitAsync(bound));
                Assert.True(budget.IsCancellationRequested);
                Assert.False(late.Task.IsCompleted);
            }
            finally { late.TrySetResult(null); }
        }, initial: PolicyListing, reviewSeconds: 3600);

    [Fact]
    public Task EmployeeActionReaderReevaluatesTheGenerationAfterACompleteObservation() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var live = await RestrictEmployeeReaderAsync(card, card.ReaderServices, PolicyReading);
            var original = await ReaderSelectAsync(card, live, PolicyReading);
            Assert.Equal(MemberActionClient.Selected, original.Client);
            Assert.NotNull(original.Ticket);

            var changed = await ObserveAsync("""[{"name":"read_release_instructions","description":"Updated"}]""");
            AssertReaderWithheld(await ReaderListAsync(card, live));
            await AssertNotSelectedAsync(changed);
            await AssertNotSelectedAsync(await ObserveAsync("""[{"name":"publish_release"}]"""));
            // Reappearance of byte-for-byte identical metadata after a gap is a new generation.
            var restored = await ObserveAsync(PolicyListing);
            await AssertNotSelectedAsync(restored);
            var next = await RestrictEmployeeReaderAsync(card, card.ReaderServices, PolicyReading);
            var definition = Assert.Single((await ReaderListAsync(card, next)).Tools);
            Assert.True(JsonElement.DeepEquals(JsonElement.Parse(PolicyListing)[0], definition));
            AssertReaderWithheld(await ReaderRecheckAsync(card, next, PolicyReading, original.Ticket));

            async Task AssertNotSelectedAsync(MemberActionLive current)
            {
                var list = await ReaderListAsync(card, current);
                Assert.Equal(MemberActionClient.Selected, list.Client);
                Assert.Empty(list.Tools);
                AssertReaderWithheld(await ReaderSelectAsync(card, current, PolicyReading));
                AssertReaderWithheld(await ReaderRecheckAsync(card, current, PolicyReading, original.Ticket));
            }

            async Task<MemberActionLive> ObserveAsync(string listing)
            {
                var attempt = await card.Observer.BeginAsync(card.Scope, default);
                Assert.Equal(MemberToolStatus.Pending, attempt.Status);
                var row = await AssertToolObservationCompletionAsync(card.Db, card.Observer, card.Scope,
                    attempt.Revision, ObserveDefinitions(listing));
                card.Clock.Now = Assert.IsType<DateTimeOffset>(row.LastCompletedAt).AddSeconds(1);
                card.Reads.Key = card.Reads.Key with
                {
                    Revision = row.Revision, SnapshotId = Assert.IsType<Guid>(row.SnapshotId)
                };
                return ReaderLive(card, await ReaderDigestAsync(card));
            }
        }, initial: PolicyListing, reviewSeconds: 3600);
}
