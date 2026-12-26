using System.Data.Common;
using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData("withdrawal")]
    [InlineData("publication")]
    [InlineData("owner")]
    [InlineData("expiry")]
    [InlineData("observation")]
    public Task MemberActionPolicyRejectsSaveWhenReviewChanges(string change) =>
        WithEmployeeListStatusAsync(async card =>
        {
            var initial = await ReviewActionPolicyAsync(card, card.WriterServices);
            var edit = new MemberActionChange(initial.Basis, Guid.NewGuid(), MemberActionMode.Restricted,
                [ObservedRule(initial, PolicyReading)]);
            var saved = await SaveActionPolicyAsync(card, card.WriterServices, edit);
            var baseline = await ReviewActionPolicyAsync(card, card.ReaderServices);
            Assert.Equal(saved.Revision, baseline.Basis.PolicyRevision);
            var next = new MemberActionChange(baseline.Basis, Guid.NewGuid(), MemberActionMode.Restricted, []);
            await using var witness = await OpenActionPolicyDatabaseAsync(card.WriterServices);
            var original = await ReadActionPolicyRecordAsync(witness, card);
            var audit = Assert.Single(await ActionPolicyAuditsAsync(witness));

            // Suspend only the last witness, after the original scope, evidence
            // and revision were resolved. Commit the independent change before
            // returning the old witness. The save has to recheck its basis.
            var reads = NewActionPolicyReads(card);
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = deadline.Token;
            reads.LastWorker = async stamp =>
            {
                reached.TrySetResult();
                await release.Task.WaitAsync(ct);
                return stamp;
            };
            var pending = SaveActionPolicyAsync(card, card.ReaderServices, next, reads, ct);
            try
            {
                Assert.Same(reached.Task, await Task.WhenAny(reached.Task, pending).WaitAsync(ct));
                Assert.Equal(4, reads.Calls.Count);
                switch (change)
                {
                    case "withdrawal":
                        await card.Withdraw().WaitAsync(ct);
                        break;
                    case "publication":
                        // A source revision change invalidates its previously
                        // approved publication through the normal metadata write.
                        var repository = card.WriterServices.GetRequiredService<IMetadataRepository>();
                        var server = Assert.IsType<McpServer>(await repository.GetMcpServerAsync(new(card.Scope.Pin.ServerId)));
                        server.RemoteUrl += "-synthetic-revision";
                        await repository.UpsertMcpServerAsync(server).WaitAsync(ct);
                        break;
                    case "owner":
                        Assert.Equal(1, await witness.SpaceMembers.Where(x => x.SpaceId == card.Scope.Pin.SpaceId &&
                            x.UserId == card.Owner.Id.ToString("N")).ExecuteDeleteAsync(ct));
                        break;
                    case "expiry":
                        var observation = await ReadToolObservationCompletionAsync(witness, card.Scope);
                        card.Clock.Now = Assert.IsType<DateTimeOffset>(observation.SnapshotCapturedAt).AddSeconds(60);
                        break;
                    case "observation":
                        var attempt = await card.Observer.BeginAsync(card.Scope, ct);
                        Assert.Equal(MemberToolStatus.Pending, attempt.Status);
                        var current = await card.Observer.CompleteAsync(card.Scope, attempt.Revision,
                            ObserveDefinitions("""[{"name":"read_release_instructions","description":"New synthetic definition"}]"""), ct);
                        Assert.Equal(MemberToolStatus.Current, current.Status);
                        Assert.NotEqual(baseline.Observation.Reading.SnapshotId, current.SnapshotId);
                        var completed = await ReadToolObservationCompletionAsync(witness, card.Scope);
                        var completedAt = Assert.IsType<DateTimeOffset>(completed.LastCompletedAt);
                        if (card.Clock.Now <= completedAt) card.Clock.Now = completedAt.AddSeconds(1);
                        break;
                }
                Assert.False(pending.IsCompleted);
            }
            finally { release.TrySetResult(); }

            var rejected = await Assert.ThrowsAsync<SharingRejected>(() => pending.WaitAsync(ct));
            Assert.Equal(change == "observation" ? SharingFailure.Conflict : SharingFailure.Unavailable, rejected.Reason);
            if (change is "withdrawal" or "publication" or "owner")
                await AssertActionPolicyRejectionAsync(SharingFailure.Unavailable,
                    () => SaveActionPolicyAsync(card, card.ReaderServices, edit));
            Assert.Equivalent(original, await ReadActionPolicyRecordAsync(witness, card), strict: true);
            Assert.Equal(audit.Seq, Assert.Single(await ActionPolicyAuditsAsync(witness)).Seq);
            Assert.Single(await witness.Set<MemberActionDecisionReceipt>().AsNoTracking().ToListAsync(ct));
            Assert.False(await witness.Set<MemberActionDecisionReceipt>().AnyAsync(r => r.OperationId == next.OperationId, ct));
        }, initial: PolicyListing, reviewSeconds: 60);

    [Fact]
    public Task MemberActionPolicyRejectsExpiryWhileWaitingForAudit()
    {
        var pause = new PauseBeforeReviewAppend();
        return WithEmployeeListStatusAsync(async card =>
        {
            var baseline = await ReviewActionPolicyAsync(card, card.WriterServices);
            var change = new MemberActionChange(baseline.Basis, Guid.NewGuid(), MemberActionMode.Restricted,
                [ObservedRule(baseline, PolicyReading)]);
            await using var witness = await OpenActionPolicyDatabaseAsync(card.WriterServices);
            var original = await ReadActionPolicyRecordAsync(witness, card);
            var head = await witness.AuditChainHead.AsNoTracking().SingleAsync();
            var observation = await ReadToolObservationCompletionAsync(witness, card.Scope);
            var expires = Assert.IsType<DateTimeOffset>(observation.SnapshotCapturedAt).AddSeconds(60);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            pause.Armed = true;
            var pending = SaveActionPolicyAsync(card, card.ReaderServices, change, ct: timeout.Token);
            try
            {
                Assert.Same(pause.Reached.Task, await Task.WhenAny(pause.Reached.Task, pending).WaitAsync(timeout.Token));
                card.Clock.Now = expires;
            }
            finally { pause.Resume.TrySetResult(); }
            await AssertActionPolicyRejectionAsync(SharingFailure.Unavailable, () => pending.WaitAsync(timeout.Token));
            Assert.Equivalent(original, await ReadActionPolicyRecordAsync(witness, card), strict: true);
            Assert.Equivalent(head, await witness.AuditChainHead.AsNoTracking().SingleAsync(), strict: true);
            Assert.Empty(await ActionPolicyAuditsAsync(witness));
            Assert.Empty(await witness.Set<MemberActionDecisionReceipt>().AsNoTracking().ToListAsync());
        }, initial: PolicyListing, reviewSeconds: 60, pause: pause);
    }

    [Fact]
    public Task MemberActionPolicyWaitsForSessionClosureWithoutBlockingIt()
    {
        var pause = new PauseAfterActionSessionSeal();
        return WithEmployeeListStatusAsync(async card =>
        {
            var review = await ReviewActionPolicyAsync(card, card.ReaderServices);
            var edit = new MemberActionChange(review.Basis, Guid.NewGuid(), MemberActionMode.Restricted,
                [ObservedRule(review, PolicyReading)]);
            var store = Assert.IsType<EfMetadataRepository>(card.WriterServices.GetRequiredService<IMetadataRepository>());
            var id = new SessionId(card.Scope.SessionId);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            var closing = store.EndSessionAsync(id, null, SessionCloseReason.Revoked, ct);
            Task<MemberActionSaved> saving;
            try
            {
                if (await Task.WhenAny(closing, pause.Sealed.Task).WaitAsync(ct) == closing) await closing;
                Assert.False(closing.IsCompleted);
                saving = SaveActionPolicyAsync(card, card.ReaderServices, edit, ct: ct);
                await WaitForActivationLockAsync(card.Db, 1, ct, saving);
                Assert.False(saving.IsCompleted);
            }
            finally { pause.Release.TrySetResult(); }

            Assert.Equal(SessionStatus.Closed, (await closing.WaitAsync(ct))?.Status);
            await AssertActionPolicyRejectionAsync(SharingFailure.Unavailable, () => saving.WaitAsync(ct));
            Assert.Equal(review.Basis.PolicyRevision, (await ReadActionPolicyRecordAsync(card.Db, card)).Revision);
            Assert.False(await card.Db.Set<MemberActionDecisionReceipt>().AnyAsync(ct));
            Assert.Empty(await ActionPolicyAuditsAsync(card.Db));
        }, initial: PolicyListing, reviewSeconds: 3600, writerInterceptor: pause);
    }

    private sealed class PauseAfterActionSessionSeal : DbCommandInterceptor
    {
        internal TaskCompletionSource Sealed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (result == 1 && command.CommandText.Contains("INSERT INTO \"MemberSessionReceipts\"", StringComparison.Ordinal) &&
                command.CommandText.Contains("DO UPDATE SET \"Sealed\" = TRUE", StringComparison.Ordinal) &&
                Sealed.TrySetResult())
            {
                Assert.NotNull(command.Transaction);
                await Release.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }

    [Fact]
    public async Task MemberActionPolicyRequiresFreshEvidenceButKeepsAnAuthorizedReceipt()
    {
        await WithEmployeeListStatusAsync(async card =>
        {
            // A card may be viewable under the earlier read-only rules.
            // Opening the editor requires an explicit finite lifetime.
            var reads = NewActionPolicyReads(card);
            await AssertActionPolicyRejectionAsync(SharingFailure.Unavailable,
                () => ReviewActionPolicyAsync(card, card.WriterServices, reads));
            Assert.Empty(reads.Calls);
            Assert.Empty(await ActionPolicyAuditsAsync(card.Db));
        }, initial: PolicyListing);

        await WithEmployeeListStatusAsync(async card =>
        {
            var initial = await ReviewActionPolicyAsync(card, card.WriterServices);
            var edit = new MemberActionChange(initial.Basis, Guid.NewGuid(), MemberActionMode.Restricted,
                [ObservedRule(initial, PolicyReading)]);
            var saved = await SaveActionPolicyAsync(card, card.WriterServices, edit);
            var next = await ReviewActionPolicyAsync(card, card.ReaderServices);
            var stale = new MemberActionChange(next.Basis, Guid.NewGuid(), MemberActionMode.ServiceWide, []);
            var evidence = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            card.Clock.Now = Assert.IsType<DateTimeOffset>(evidence.SnapshotCapturedAt).AddSeconds(60);
            await AssertActionPolicyRejectionAsync(SharingFailure.Unavailable,
                () => ReviewActionPolicyAsync(card, card.ReaderServices));
            await AssertActionPolicyRejectionAsync(SharingFailure.Unavailable,
                () => SaveActionPolicyAsync(card, card.ReaderServices, stale));
            var replay = await SaveActionPolicyAsync(card, card.ReaderServices, edit);
            Assert.True(replay.Replayed);
            Assert.Equal(saved.Revision, replay.Revision);
            var stored = await ReadActionPolicyRecordAsync(card.Db, card);
            Assert.Equal(saved.Revision, stored.Revision);
            Assert.Equal("restricted", stored.Mode);
            Assert.Single(await ActionPolicyAuditsAsync(card.Db));
            Assert.Single(await card.Db.Set<MemberActionDecisionReceipt>().ToListAsync());
        }, initial: PolicyListing, reviewSeconds: 60);
    }

    [Fact]
    public async Task MemberActionPolicyResolvesTenThousandActionsInBoundedReads()
    {
        const int count = 10_000;
        static string Name(int i) => $"synthetic_action_{i:D5}";
        var names = Enumerable.Range(0, count).Select(Name).ToArray();
        var listing = JsonSerializer.Serialize(names.Select(name => new { name }));
        var counter = new ActionPolicyQueryCounter();
        int smallCatalog = 0;
        await WithEmployeeListStatusAsync(async card =>
        {
            var initial = await ReviewActionPolicyAsync(card, card.WriterServices);
            var rule = ObservedRule(initial, names[0]);
            await SaveActionPolicyAsync(card, card.ReaderServices,
                new(initial.Basis, Guid.NewGuid(), MemberActionMode.Restricted, [rule]));
            var measured = await CountReviewAsync(card);
            Assert.Equal(MemberActionClient.Selected, EvaluateAction(measured.Review, names[0]).Client);
            smallCatalog = measured.Queries;
        }, initial: JsonSerializer.Serialize(new[] { new { name = names[0] } }),
            reviewSeconds: 3600, writerInterceptor: counter);

        await WithEmployeeListStatusAsync(async card =>
        {
            var baseline = await ReviewActionPolicyAsync(card, card.WriterServices);
            var rules = names.Select(name => ObservedRule(baseline, name)).ToArray();
            Assert.Equal(count, rules.Select(rule => rule.Generation).Distinct().Count());
            var first = await SaveActionPolicyAsync(card, card.ReaderServices,
                new(baseline.Basis, Guid.NewGuid(), MemberActionMode.Restricted, [rules[0]]));
            var single = await CountReviewAsync(card);
            Assert.Equal(first.Revision, single.Review.Basis.PolicyRevision);
            Assert.Equal(MemberActionClient.Selected, EvaluateAction(single.Review, names[0]).Client);
            Assert.Equal(MemberActionClient.Unavailable, EvaluateAction(single.Review, names[^1]).Client);

            var complete = await SaveActionPolicyAsync(card, card.ReaderServices,
                new(single.Review.Basis, Guid.NewGuid(), MemberActionMode.Restricted, rules));
            var all = await CountReviewAsync(card);
            Assert.Equal(complete.Revision, all.Review.Basis.PolicyRevision);
            Assert.InRange(single.Queries, 1, 160);
            Assert.InRange(all.Queries, 1, 160);
            Assert.Equal(single.Queries, all.Queries);
            Assert.Equal(smallCatalog, all.Queries);
            Assert.True(all.PolicyQueries > 0);
            Assert.True(all.ObservationQueries > 0);
            Assert.Equal(single.PolicyQueries, all.PolicyQueries);
            Assert.Equal(single.ObservationQueries, all.ObservationQueries);

            // Evaluating the complete catalog needs no more SQL; the loaded
            // revision and observation are used for every individual action.
            var before = counter.Count;
            counter.Armed = true;
            try
            {
                foreach (var rule in rules)
                {
                    var selected = EvaluateAction(all.Review, rule.Name);
                    Assert.Equal(MemberActionClient.Selected, selected.Client);
                    Assert.Equal(rule.Generation, selected.Selection!.Generation);
                }
                Assert.Equal(MemberActionClient.Unavailable, EvaluateAction(all.Review, Name(count)).Client);
                Assert.Equal(before, counter.Count);
            }
            finally { counter.Armed = false; }
        }, initial: listing, reviewSeconds: 3600, writerInterceptor: counter);

        async Task<(MemberActionReview Review, int Queries, int PolicyQueries, int ObservationQueries)> CountReviewAsync(EmployeeListCard card)
        {
            counter.Reset();
            counter.Armed = true;
            try
            {
                var review = await ReviewActionPolicyAsync(card, card.WriterServices);
                return (review, counter.Count, counter.PolicyCount, counter.ObservationCount);
            }
            finally { counter.Armed = false; }
        }
    }

    private sealed class ActionPolicyQueryCounter : DbCommandInterceptor
    {
        internal bool Armed { get; set; }
        internal int Count { get; private set; }
        internal int PolicyCount { get; private set; }
        internal int ObservationCount { get; private set; }
        internal void Reset() => (Count, PolicyCount, ObservationCount) = (0, 0, 0);

        // This intercepts every fully initialized SQL command, including
        // ExecuteSql lock batches, scalar queries and ordinary reader queries.
        public override DbCommand CommandInitialized(CommandEndEventData eventData, DbCommand result)
        {
            Record(result);
            return result;
        }

        private void Record(DbCommand command)
        {
            if (!Armed) return;
            Count++;
            if (command.CommandText.Contains("\"MemberActionPolicies\"", StringComparison.Ordinal)) PolicyCount++;
            if (command.CommandText.Contains("\"MemberToolObservations\"", StringComparison.Ordinal)) ObservationCount++;
        }
    }
}
