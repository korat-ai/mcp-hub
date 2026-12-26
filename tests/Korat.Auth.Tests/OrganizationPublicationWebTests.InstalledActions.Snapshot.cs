using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task InstalledActionsSnapshotWitnessUsesTheAcceptedBytesAcrossReordering() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var scope = new MemberToolScope(opening.Pin, opening.Consumer, session.Id.Value, Guid.NewGuid());
            var observer = new MemberToolObserver(opening.ReaderScopes);
            var stream = Guid.NewGuid();
            Assert.True(await new MemberToolStreams(opening.ReceiverDatabases)
                .OpenAsync(session.Id, session.AgentConnectionId, stream, default));
            var worker = new MemberToolWorkerStamp(Guid.NewGuid(), stream, Guid.NewGuid(), Guid.NewGuid());
            var watch = new MemberToolWatch(observer, scope, _ => Task.FromResult<MemberToolWorkerStamp?>(worker));
            await using var db = await opening.Databases.CreateDbContextAsync();

            async Task<(MemberToolObservation Row, MemberToolWitness Witness)> Accept(MemberToolDefinitions definitions)
            {
                var pending = await watch.BeginAsync(default);
                Assert.Equal(MemberToolStatus.Pending, pending.Status);
                Assert.Null(pending.SnapshotDigest);
                var before = await watch.ReadStampAsync(pending, default);
                var after = await watch.ReadStampAsync(pending, default);
                var complete = await watch.CompleteAsync(pending, definitions, default);
                Assert.Equal(MemberToolStatus.Current, complete.Status);
                Assert.Null(complete.Snapshot);
                var row = await ReadToolObservationCompletionAsync(db, scope);
                var digest = InstalledActionsSnapshotDigest(row);
                Assert.Equal(("current", complete.Revision, complete.SnapshotId), (row.Status, row.Revision, row.SnapshotId));
                Assert.Equal(digest, complete.SnapshotDigest);

                var witness = Assert.IsType<MemberToolWitness>(watch.CreateWitness(complete, before, after));
                Assert.Equal(digest, witness.SnapshotDigest);
                var key = new MemberToolWitnessKey(scope.Pin, scope.Consumer.Value, "synthetic-handle", Guid.NewGuid(),
                    scope.SessionId, session.AgentConnectionId.Value, scope.ObserverId, row.Revision,
                    row.SnapshotId!.Value, stream);
                Assert.Equal(worker, watch.ReadWitness(witness, key));
                Assert.Null(witness.Confirm(scope, complete with { SnapshotDigest = null }, key));
                Assert.DoesNotContain(digest, witness.ToString());
                Assert.DoesNotContain(digest, complete.ToString());
                Assert.DoesNotContain(digest, JsonSerializer.Serialize(witness));
                Assert.DoesNotContain(digest, JsonSerializer.Serialize(complete));
                var read = await observer.ReadAsync(scope, default);
                Assert.Equal(MemberToolStatus.Current, read.Status);
                Assert.Null(read.SnapshotDigest);
                return (row, witness);
            }

            var original = ObserveDefinitions("""[{"name":"read","title":"Release guide","inputSchema":{"type":"object","properties":{}}},{"name":"index"}]""");
            var properties = ObserveDefinitions("""[{"title":"Release guide","inputSchema":{"properties":{},"type":"object"},"name":"read"},{"name":"index"}]""");
            var elements = ObserveDefinitions("""[{"name":"index"},{"title":"Release guide","inputSchema":{"properties":{},"type":"object"},"name":"read"}]""");
            var changed = ObserveDefinitions("""[{"name":"index"},{"title":"Updated guide","inputSchema":{"properties":{},"type":"object"},"name":"read"}]""");
            var (first, firstWitness) = await Accept(original);
            var firstSnapshot = MemberToolSnapshot.Decode(first.Snapshot!);
            foreach (var reordered in new[] { properties, elements })
            {
                // Prove the candidate's serialization differs even though all of
                // its generations match. The persisted bytes must win in both cases.
                var candidate = MemberToolSnapshot.Create(reordered, firstSnapshot);
                Assert.True(candidate.SameVersions(firstSnapshot));
                Assert.NotEqual(InstalledActionsSnapshotDigest(first), Convert.ToHexString(SHA256.HashData(candidate.Encode())));
                var (retained, witness) = await Accept(reordered);
                Assert.NotEqual(firstWitness.Revision, witness.Revision);
                Assert.Equal(first.SnapshotId, retained.SnapshotId);
                Assert.Equal(first.Snapshot, retained.Snapshot);
                Assert.Equal(firstWitness.SnapshotDigest, witness.SnapshotDigest);
            }
            var (updated, updatedWitness) = await Accept(changed);
            Assert.NotEqual(first.SnapshotId, updated.SnapshotId);
            Assert.Equal(first.Snapshot, updated.Previous);
            Assert.NotEqual(firstWitness.SnapshotDigest, updatedWitness.SnapshotDigest);
            var updatedSnapshot = MemberToolSnapshot.Decode(updated.Snapshot!);
            Assert.Equal(firstSnapshot.GenerationOf("index"), updatedSnapshot.GenerationOf("index"));
            Assert.NotEqual(firstSnapshot.GenerationOf("read"), updatedSnapshot.GenerationOf("read"));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InstalledActionsSnapshotCommitFaultCannotSupplyEvidence(bool committed)
    {
        var fault = new InstalledActionsSnapshotCommitFault(committed);
        return WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var scope = new MemberToolScope(opening.Pin, opening.Consumer, session.Id.Value, Guid.NewGuid());
            var observer = new MemberToolObserver(opening.ReaderScopes);
            Assert.True(await new MemberToolStreams(opening.ReceiverDatabases)
                .OpenAsync(session.Id, session.AgentConnectionId, Guid.NewGuid(), default));
            await using var db = await opening.Databases.CreateDbContextAsync();
            var original = ObserveDefinitions("""[{"name":"read","title":"Before"}]""");
            var changed = ObserveDefinitions("""[{"name":"read","title":"After"}]""");
            var start = await observer.BeginAsync(scope, default);
            var first = await observer.CompleteAsync(scope, start.Revision, original, default);
            var before = await ReadToolObservationCompletionAsync(db, scope);
            Assert.Equal(InstalledActionsSnapshotDigest(before), first.SnapshotDigest);

            var next = await observer.BeginAsync(scope, default);
            Assert.Equal(MemberToolStatus.Pending, next.Status);
            fault.Revision = next.Revision;
            var lost = await observer.CompleteAsync(scope, next.Revision, changed, default);
            Assert.Equal(MemberToolStatus.Unavailable, lost.Status);
            Assert.Null(lost.SnapshotDigest);
            Assert.False(scope.Confirms(next.Revision));
            Assert.Equal(1, fault.CommitAttempts);
            Assert.Equal(committed ? 1 : 0, fault.Commits);

            var stored = await ReadToolObservationCompletionAsync(db, scope);
            Assert.Equal(next.Revision, stored.Revision);
            if (committed)
            {
                Assert.Equal("current", stored.Status);
                Assert.Equal(before.Snapshot, stored.Previous);
                Assert.NotEqual(first.SnapshotDigest, InstalledActionsSnapshotDigest(stored));
                Assert.Equal("After", MemberToolSnapshot.Decode(stored.Snapshot!).DefinitionOf("read")!.Value.GetProperty("title").GetString());
            }
            else
            {
                Assert.Equal("pending", stored.Status);
                AssertToolObservationReviewAgeSlots(before, stored);
            }
            var read = await observer.ReadAsync(scope, default);
            Assert.Equal(MemberToolStatus.Unavailable, read.Status);
            Assert.Null(read.SnapshotDigest);
        }, observer: fault);
    }

    [Fact]
    public Task InstalledActionsSnapshotOnlyConfirmedCompleteAttemptSuppliesEvidence() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var scope = new MemberToolScope(opening.Pin, opening.Consumer, session.Id.Value, Guid.NewGuid());
            var observer = new MemberToolObserver(opening.ReaderScopes);
            var streams = new MemberToolStreams(opening.ReceiverDatabases);
            await using var db = await opening.Databases.CreateDbContextAsync();
            var input = ObserveDefinitions("""[{"name":"read"}]""");

            var initial = await observer.BeginAsync(scope, default);
            Assert.Equal(MemberToolStatus.Pending, initial.Status);
            var stream = Guid.NewGuid();
            Assert.True(await streams.OpenAsync(session.Id, session.AgentConnectionId, stream, default));
            var retry = await observer.CompleteAsync(scope, initial.Revision, input, default, allowStreamRetry: true);
            Assert.Equal(MemberToolStatus.Pending, retry.Status);
            Assert.Null(retry.SnapshotDigest);
            Assert.Null((await ReadToolObservationCompletionAsync(db, scope)).Snapshot);
            var complete = await observer.CompleteAsync(scope, retry.Revision, input, default);
            var retained = await ReadToolObservationCompletionAsync(db, scope);
            Assert.Equal(InstalledActionsSnapshotDigest(retained), complete.SnapshotDigest);

            // Model the failed page read, then let its late completion arrive.
            var incomplete = await observer.BeginAsync(scope, default);
            Assert.Null(incomplete.SnapshotDigest);
            var failed = await observer.FailAsync(scope, incomplete.Revision, default);
            Assert.Equal(MemberToolStatus.Unavailable, failed.Status);
            Assert.Null(failed.SnapshotDigest);
            var late = await observer.CompleteAsync(scope, incomplete.Revision, input, default);
            Assert.Equal(MemberToolStatus.Unavailable, late.Status);
            Assert.Null(late.SnapshotDigest);
            AssertToolObservationReviewAgeSlots(retained, await ReadToolObservationCompletionAsync(db, scope));

            var interrupted = await observer.BeginAsync(scope, default);
            await streams.CloseAsync(session.Id, session.AgentConnectionId, stream);
            var disconnected = await observer.CompleteAsync(scope, interrupted.Revision, input, default);
            Assert.Equal(MemberToolStatus.Unavailable, disconnected.Status);
            Assert.Null(disconnected.SnapshotDigest);
            AssertToolObservationReviewAgeSlots(retained, await ReadToolObservationCompletionAsync(db, scope));

            Assert.True(await streams.OpenAsync(session.Id, session.AgentConnectionId, Guid.NewGuid(), default));
            var pending = await observer.BeginAsync(scope, default);
            // A local invalidation can precede a successful database completion.
            // Even that committed row cannot recreate the proof for this attempt.
            scope.Forget();
            var unconfirmed = await observer.CompleteAsync(scope, pending.Revision, input, default);
            Assert.Equal(MemberToolStatus.Current, unconfirmed.Status);
            Assert.Null(unconfirmed.SnapshotDigest);
            var committed = await ReadToolObservationCompletionAsync(db, scope);
            Assert.Equal(("current", pending.Revision), (committed.Status, committed.Revision));
            Assert.NotNull(committed.Snapshot);
            Assert.Equal(MemberToolStatus.Unavailable, (await observer.ReadAsync(scope, default)).Status);
        });

    [Fact]
    public Task InstalledActionsSnapshotUsesReplayedBytesAndWithholdsRejectedBudget() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var db = card.Db;
            var before = await ReadToolObservationCompletionAsync(db, card.Scope);
            var organization = before.OrganizationId;
            var size = before.Snapshot!.LongLength;
            await SetEmployeeBudgetAsync(db, organization, size);

            // The tentative acceptance inherits the old bytes, then expires
            // while waiting in PostgreSQL. Only the replayed bytes can fit.
            var captured = Assert.IsType<DateTimeOffset>(before.SnapshotCapturedAt);
            card.Clock.Now = captured.AddSeconds(59);
            var pending = await BeginMaintenanceListingAsync(card);
            Assert.True((await ReadToolObservationCompletionAsync(db, card.Scope)).CanCompare);
            await InstallBudgetPauseAsync(db, decision: false);
            Task<MemberToolReading> accepting;
            await using (var hold = await db.Database.BeginTransactionAsync())
            {
                await HoldRetirementPauseAsync(db);
                accepting = card.Observer.CompleteAsync(card.Scope, pending, ObserveDefinitions(EmployeeListDefinition), default);
                await WaitForMaintenanceBlockAsync(db, accepting);
                card.Clock.Now = captured.AddSeconds(60);
                await hold.RollbackAsync();
            }
            var accepted = await accepting;
            Assert.Equal(MemberToolStatus.Current, accepted.Status);
            var replayed = await ReadToolObservationCompletionAsync(db, card.Scope);
            Assert.NotEqual(before.SnapshotId, replayed.SnapshotId);
            Assert.Null(replayed.Previous);
            Assert.Equal(InstalledActionsSnapshotDigest(replayed), accepted.SnapshotDigest);
            Assert.NotEqual(InstalledActionsSnapshotDigest(before), accepted.SnapshotDigest);
            Assert.Equal(size, await AssertEmployeeBudgetAsync(db, organization));
            await AssertEmployeeBudgetDecisionAsync(db, replayed.ActivationId, pending, "saved");

            var next = await BeginMaintenanceListingAsync(card);
            var rejected = await card.Observer.CompleteAsync(card.Scope, next,
                ObserveDefinitions("""[{"name":"synthetic_private_definition","title":"Larger"}]"""), default);
            Assert.Equal(MemberToolStatus.Unavailable, rejected.Status);
            Assert.Null(rejected.SnapshotDigest);
            var retained = await ReadToolObservationCompletionAsync(db, card.Scope);
            AssertToolObservationReviewAgeSlots(replayed, retained);
            Assert.Equal(size, await AssertEmployeeBudgetAsync(db, organization));
            await AssertEmployeeBudgetDecisionAsync(db, replayed.ActivationId, next, "full");
        }, maintenance: true, budget: true, reviewSeconds: 60);

    private static string InstalledActionsSnapshotDigest(MemberToolObservation row) =>
        Convert.ToHexString(SHA256.HashData(Assert.IsType<byte[]>(row.Snapshot)));

    private sealed class InstalledActionsSnapshotCommitFault(bool committed) : DbTransactionInterceptor
    {
        internal Guid? Revision { get; set; }
        internal int CommitAttempts { get; private set; }
        internal int Commits { get; private set; }
        private Guid? _transaction;

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Revision is { } revision && eventData.Context is { } db &&
                db.ChangeTracker.Entries<MemberToolObservation>().Any(entry =>
                    entry.Entity.Revision == revision && entry.Entity.Status == "current"))
            {
                Revision = null;
                _transaction = eventData.TransactionId;
                CommitAttempts++;
                if (!committed) throw new IOException("Synthetic observation transaction failure.");
            }
            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (_transaction == eventData.TransactionId)
            {
                Commits++;
                throw new IOException("Synthetic loss of the observation commit acknowledgement.");
            }
            return Task.CompletedTask;
        }
    }
}
