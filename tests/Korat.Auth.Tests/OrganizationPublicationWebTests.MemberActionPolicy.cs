using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Spaces;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string PolicyReading = "read_release_instructions";
    private const string PolicyPublishing = "publish_release";
    private const string PolicyListing = """
        [{"name":"read_release_instructions","title":"Sensitive synthetic title",
          "description":"Synthetic private description","inputSchema":{"type":"object","properties":{
          "syntheticPrivateArgument":{"type":"string"}}}},
         {"name":"publish_release","description":"Synthetic private publishing description"}]
        """;

    [Fact]
    public Task MemberActionPolicyDecisionCommitsOnceAndRejectsStaleChoices() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var initial = await ReviewActionPolicyAsync(card, card.WriterServices);
            Assert.Equal(MemberActionMode.ServiceWide, initial.Mode);
            Assert.NotEqual(Guid.Empty, initial.Basis.PolicyRevision);
            Assert.Equal(MemberActionClient.UseServiceRoute, EvaluateAction(initial, PolicyPublishing).Client);
            var rule = ObservedRule(initial, PolicyReading);
            var edit = new MemberActionChange(initial.Basis, Guid.NewGuid(), MemberActionMode.Restricted, [rule]);
            await using var witness = await OpenActionPolicyDatabaseAsync(card.ReaderServices);
            var initialRow = await ReadActionPolicyRecordAsync(witness, card);
            Assert.Equal(initial.Basis.PolicyRevision, initialRow.Revision);
            Assert.Equal("serviceWide", initialRow.Mode);
            Assert.Null(initialRow.Rules);
            Assert.Empty(await ActionPolicyAuditsAsync(witness));

            // The caller loses the reply after committing. A new service scope and
            // independent database read establish the stored revision before retry.
            _ = await SaveActionPolicyAsync(card, card.WriterServices, edit);
            var committed = await ReadActionPolicyRecordAsync(witness, card);
            AssertActionPolicyRecord(card, initial, committed, "restricted");
            Assert.NotEqual(initialRow.Revision, committed.Revision);
            Assert.NotNull(committed.Rules);
            var replay = await SaveActionPolicyAsync(card, card.ReaderServices, edit);
            Assert.True(replay.Replayed);
            Assert.Equal(committed.Revision, replay.Revision);
            await AssertActionPolicyReceiptAsync(witness, card, edit, committed.Revision);
            var audit = Assert.Single(await ActionPolicyAuditsAsync(witness));
            AssertActionPolicyAudit(card, edit, committed.Revision, audit);

            var observed = await ReviewActionPolicyAsync(card, card.ReaderServices);
            Assert.Equal(committed.Revision, observed.Basis.PolicyRevision);
            Assert.Equal(MemberActionMode.Restricted, observed.Mode);
            Assert.Equal(rule.Generation, ObservedRule(observed, PolicyReading).Generation);
            var pending = EvaluateAction(observed, PolicyReading);
            Assert.Equal(MemberActionClient.Selected, pending.Client);
            Assert.NotNull(pending.Selection);
            Assert.Equal(rule.Generation, pending.Selection.Generation);
            Assert.Equal(MemberActionClient.Unavailable, EvaluateAction(observed, PolicyPublishing).Client);
            await AssertActionPolicyRejectionAsync(SharingFailure.Conflict, () => SaveActionPolicyAsync(card,
                card.ReaderServices, edit with { Rules = [] }));
            await AssertActionPolicyRejectionAsync(SharingFailure.Conflict, () => SaveActionPolicyAsync(card,
                card.ReaderServices, edit with { OperationId = Guid.NewGuid() }));
            await AssertActionPolicyRejectionAsync(SharingFailure.Invalid, () => SaveActionPolicyAsync(card,
                card.ReaderServices, new(observed.Basis, Guid.NewGuid(), MemberActionMode.Restricted, [rule, rule])));
            var mismatched = rule with { Generation = ObservedRule(observed, PolicyPublishing).Generation };
            await AssertActionPolicyRejectionAsync(SharingFailure.Conflict, () => SaveActionPolicyAsync(card,
                card.ReaderServices, new(observed.Basis, Guid.NewGuid(), MemberActionMode.Restricted, [mismatched])));

            // Force the audit insert to fail at transaction COMMIT, after policy
            // and retry records were staged in the same transaction.
            await witness.Database.ExecuteSqlRawAsync("""
                CREATE FUNCTION reject_action_policy_audit() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'Synthetic decision audit failure' USING ERRCODE = '23514';
                END; $$;
                CREATE CONSTRAINT TRIGGER reject_action_policy_audit AFTER INSERT ON "AuditEvents"
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
                    WHEN (NEW."Action" = 'organization.member_action_policy_changed')
                    EXECUTE FUNCTION reject_action_policy_audit();
                """);
            var revoke = new MemberActionChange(observed.Basis, Guid.NewGuid(), MemberActionMode.Restricted, []);
            var head = await witness.AuditChainHead.AsNoTracking().SingleAsync();
            try
            {
                await AssertActionPolicyRejectionAsync(SharingFailure.Busy,
                    () => SaveActionPolicyAsync(card, card.WriterServices, revoke));
                Assert.Equivalent(committed, await ReadActionPolicyRecordAsync(witness, card), strict: true);
                Assert.Equivalent(head, await witness.AuditChainHead.AsNoTracking().SingleAsync(), strict: true);
                Assert.False(await witness.Set<MemberActionDecisionReceipt>().AnyAsync(r => r.OperationId == revoke.OperationId));
                Assert.Equal(audit.Seq, Assert.Single(await ActionPolicyAuditsAsync(witness)).Seq);
            }
            finally
            {
                await witness.Database.ExecuteSqlRawAsync("DROP FUNCTION reject_action_policy_audit() CASCADE");
            }

            var revoked = await SaveActionPolicyAsync(card, card.WriterServices, revoke);
            Assert.False(revoked.Replayed);
            var empty = await ReviewActionPolicyAsync(card, card.ReaderServices);
            Assert.Equal(revoked.Revision, empty.Basis.PolicyRevision);
            Assert.Equal(MemberActionMode.Restricted, empty.Mode);
            Assert.Equal(MemberActionReason.NotSelected, EvaluateAction(empty, PolicyReading).Reason);
            Assert.Equal(MemberActionClient.Unavailable, MemberActionPolicy.Recheck(pending.Selection, empty.Basis.Scope,
                empty.Policy, empty.Observation, PolicyReading).Client);
            await AssertActionPolicyReceiptAsync(witness, card, revoke, revoked.Revision);

            // Re-selecting the identical original definition creates a new
            // policy revision and cannot revive a previously pending selection.
            var restore = new MemberActionChange(empty.Basis, Guid.NewGuid(), MemberActionMode.Restricted, [rule]);
            var restored = await SaveActionPolicyAsync(card, card.ReaderServices, restore);
            var current = await ReviewActionPolicyAsync(card, card.WriterServices);
            Assert.NotEqual(committed.Revision, restored.Revision);
            Assert.NotEqual(revoked.Revision, restored.Revision);
            Assert.Equal(restored.Revision, current.Basis.PolicyRevision);
            Assert.Equal(MemberActionClient.Selected, EvaluateAction(current, PolicyReading).Client);
            Assert.Equal(MemberActionReason.PolicyChanged, MemberActionPolicy.Recheck(pending.Selection, current.Basis.Scope,
                current.Policy, current.Observation, PolicyReading).Reason);
            await AssertActionPolicyReceiptAsync(witness, card, restore, restored.Revision);
            var oldReplay = await SaveActionPolicyAsync(card, card.ReaderServices, edit);
            Assert.True(oldReplay.Replayed);
            Assert.Equal(committed.Revision, oldReplay.Revision);
            Assert.Equal(3, await witness.Set<MemberActionDecisionReceipt>().CountAsync());
            var audits = await ActionPolicyAuditsAsync(witness);
            Assert.Equal(3, audits.Length);
            AssertActionPolicyAudit(card, revoke, revoked.Revision, audits[1]);
            AssertActionPolicyAudit(card, restore, restored.Revision, audits[2]);
            Assert.Equal(restored.Revision, (await ReadActionPolicyRecordAsync(witness, card)).Revision);
            var verifier = new AuditVerifier(card.ReaderServices.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            Assert.True((await verifier.VerifyAsync()).Ok);
        }, initial: PolicyListing, reviewSeconds: 3600);

    [Fact]
    public Task MemberActionPolicyConcurrentEditorsHaveOneWinner() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var initial = await ReviewActionPolicyAsync(card, card.WriterServices);
            var first = new MemberActionChange(initial.Basis, Guid.NewGuid(), MemberActionMode.Restricted,
                [ObservedRule(initial, PolicyReading)]);
            var second = new MemberActionChange(initial.Basis, Guid.NewGuid(), MemberActionMode.Restricted,
                [ObservedRule(initial, PolicyPublishing)]);
            var firstReads = NewActionPolicyReads(card);
            var secondReads = NewActionPolicyReads(card);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var count = 0;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            async Task<MemberToolWorkerStamp?> Meet(MemberToolWorkerStamp stamp)
            {
                if (Interlocked.Increment(ref count) == 2) ready.TrySetResult();
                await ready.Task.WaitAsync(timeout.Token);
                return stamp;
            }
            firstReads.LastWorker = secondReads.LastWorker = Meet;
            async Task<MemberActionSaved?> Compete(IServiceProvider host, MemberActionChange change, EmployeeListReads reads)
            {
                try { return await SaveActionPolicyAsync(card, host, change, reads, timeout.Token); }
                catch (SharingRejected rejected) when (rejected.Reason == SharingFailure.Conflict) { return null; }
            }
            var results = await Task.WhenAll(Compete(card.WriterServices, first, firstReads),
                Compete(card.ReaderServices, second, secondReads)).WaitAsync(timeout.Token);
            Assert.Equal(2, count);
            var winner = Assert.Single(results.OfType<MemberActionSaved>());
            var command = results[0] is not null ? first : second;
            var loser = results[0] is not null ? second : first;
            Assert.False(winner.Replayed);
            await using var witness = await OpenActionPolicyDatabaseAsync(card.WriterServices);
            var record = await ReadActionPolicyRecordAsync(witness, card);
            Assert.Equal(winner.Revision, record.Revision);
            AssertActionPolicyRecord(card, initial, record, "restricted");
            await AssertActionPolicyReceiptAsync(witness, card, command, record.Revision);
            Assert.False(await witness.Set<MemberActionDecisionReceipt>().AnyAsync(r => r.OperationId == loser.OperationId));
            Assert.Single(await ActionPolicyAuditsAsync(witness));
            var final = await ReviewActionPolicyAsync(card, card.ReaderServices);
            Assert.Equal(winner.Revision, final.Basis.PolicyRevision);
            Assert.Equal(MemberActionClient.Selected, EvaluateAction(final, command.Rules.Single().Name).Client);
            Assert.Equal(MemberActionClient.Unavailable, EvaluateAction(final, loser.Rules.Single().Name).Client);
        }, initial: PolicyListing, reviewSeconds: 3600);

    private static EmployeeListReads NewActionPolicyReads(EmployeeListCard card) => new(card.Reads.Key, card.Reads.Stamp);

    private static async Task<SharingActor> ResolveActionPolicyActorAsync(EmployeeListCard card, IServiceProvider services, CancellationToken ct)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Headers.Cookie = card.Owner.Client.DefaultRequestHeaders.GetValues("Cookie").Single();
        var actor = Assert.IsType<SharingActor>(await services.GetRequiredService<OrganizationSsoProof>().ResolveAsync(context, ct));
        Assert.Equal(card.Owner.Id, actor.Identity.User.Value);
        Assert.Equal(card.ViewerSession, actor.SessionId);
        return actor;
    }

    private static async Task<MemberActionReview> ReviewActionPolicyAsync(EmployeeListCard card, IServiceProvider host,
        EmployeeListReads? reads = null, CancellationToken ct = default)
    {
        await using var scope = host.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var actor = await ResolveActionPolicyActorAsync(card, services, ct);
        reads ??= NewActionPolicyReads(card);
        var review = await services.GetRequiredService<OrganizationPublications>().ReviewMemberActionsAsync(actor, reads.Cluster(),
            card.Scope.Pin.ActivationId, card.Scope.Pin.GrantId, ct);
        Assert.Empty(reads.Unexpected);
        Assert.Equal(card.Scope.Pin, review.Basis.Scope.Pin);
        Assert.Equal(card.Scope.Consumer, review.Basis.Scope.Consumer);
        return review;
    }

    private static async Task<MemberActionSaved> SaveActionPolicyAsync(EmployeeListCard card, IServiceProvider host,
        MemberActionChange change, EmployeeListReads? reads = null, CancellationToken ct = default)
    {
        await using var scope = host.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var actor = await ResolveActionPolicyActorAsync(card, services, ct);
        reads ??= NewActionPolicyReads(card);
        try
        {
            return await services.GetRequiredService<OrganizationPublications>().SaveMemberActionsAsync(actor, reads.Cluster(), change, ct);
        }
        finally { Assert.Empty(reads.Unexpected); }
    }

    private static MemberActionDecision EvaluateAction(MemberActionReview review, string name) =>
        MemberActionPolicy.Evaluate(review.Basis.Scope, review.Policy, review.Observation, name);

    private static MemberActionRule ObservedRule(MemberActionReview review, string name)
    {
        var observation = Assert.IsType<MemberActionObservation>(review.Observation);
        Assert.Equal(MemberToolStatus.Current, observation.Reading.Status);
        var snapshot = Assert.IsType<MemberToolSnapshot>(observation.Reading.Snapshot);
        return new(name, Assert.IsType<Guid>(snapshot.GenerationOf(name)));
    }

    private static async Task AssertActionPolicyRejectionAsync(SharingFailure reason, Func<Task> operation) =>
        Assert.Equal(reason, (await Assert.ThrowsAsync<SharingRejected>(operation)).Reason);

    private static Task<KoratDbContext> OpenActionPolicyDatabaseAsync(IServiceProvider host) =>
        host.GetRequiredService<IDbContextFactory<KoratDbContext>>().CreateDbContextAsync();

    private static Task<MemberActionPolicyRecord> ReadActionPolicyRecordAsync(KoratDbContext db, EmployeeListCard card) =>
        db.Set<MemberActionPolicyRecord>().AsNoTracking().SingleAsync(r => r.ActivationId == card.Scope.Pin.ActivationId);

    private static void AssertActionPolicyRecord(EmployeeListCard card, MemberActionReview review,
        MemberActionPolicyRecord row, string mode)
    {
        var scope = review.Basis.Scope;
        Assert.Equal(card.Scope.Pin.ActivationId, row.ActivationId);
        Assert.Equal(card.Scope.Pin.GrantId, row.GrantId);
        Assert.Equal(card.Owner.Id, row.OwnerId);
        Assert.Equal(scope.Organization.Value, row.OrganizationId);
        Assert.Equal(scope.Pin.AccountId, row.AccountId);
        Assert.Equal(scope.Pin.ClientId, row.ClientId);
        Assert.Equal(scope.Pin.SpaceId, row.SpaceId);
        Assert.Equal(scope.Pin.ServerId, row.ServerId);
        Assert.Equal(scope.Consumer.Value, row.ConsumerId);
        Assert.Equal(scope.ActivationVersion, row.ActivationVersion);
        Assert.Equal(scope.PublicationId, row.PublicationId);
        Assert.Equal(scope.SourceRevision, row.SourceRevision);
        Assert.Equal(scope.ExecutionBinding, row.ExecutionBinding);
        Assert.Equal(mode, row.Mode);
        Assert.Equal(1, row.FormatVersion);
        if (mode == "restricted") Assert.Equal(scope.Pin.Stamp, row.Stamp);
    }

    private static async Task AssertActionPolicyReceiptAsync(KoratDbContext db, EmployeeListCard card,
        MemberActionChange change, Guid revision)
    {
        var receipt = await db.Set<MemberActionDecisionReceipt>().AsNoTracking()
            .SingleAsync(r => r.OperationId == change.OperationId);
        Assert.Equal(change.Expected.Scope.Organization.Value, receipt.OrganizationId);
        Assert.Equal(card.Owner.Id, receipt.OwnerId);
        Assert.Equal(card.Scope.Pin.ActivationId, receipt.ActivationId);
        Assert.Equal(card.Scope.Pin.GrantId, receipt.GrantId);
        Assert.Equal(change.Expected.PolicyRevision, receipt.PreviousRevision);
        Assert.Equal(revision, receipt.Revision);
        Assert.Equal(64, receipt.Fingerprint.Length);
    }

    private static Task<AuditEventRecord[]> ActionPolicyAuditsAsync(KoratDbContext db) => db.AuditEvents.AsNoTracking()
        .Where(e => e.Action == AuditActions.MemberActionPolicyChanged).OrderBy(e => e.Seq).ToArrayAsync();

    private static void AssertActionPolicyAudit(EmployeeListCard card, MemberActionChange change, Guid revision, AuditEventRecord audit)
    {
        Assert.Equal(card.Scope.Pin.SpaceId, audit.SpaceId);
        Assert.Equal(card.Owner.Id, Guid.Parse(audit.ActorId));
        Assert.Equal("success", audit.Outcome);
        Assert.Equal(card.Scope.Pin.ActivationId, Guid.Parse(audit.TargetId));
        var json = Assert.IsType<string>(audit.DetailsJson);
        using var detail = JsonDocument.Parse(json);
        var properties = detail.RootElement;
        Assert.Equal(change.Expected.Scope.Organization.Value, properties.GetProperty("organizationId").GetGuid());
        Assert.Equal(change.OperationId, properties.GetProperty("operationId").GetGuid());
        Assert.Equal(card.Scope.Pin.GrantId, properties.GetProperty("grantId").GetString());
        Assert.Equal(change.Expected.PolicyRevision, properties.GetProperty("previousRevision").GetGuid());
        Assert.Equal(revision, properties.GetProperty("revision").GetGuid());
        Assert.Equal("restricted", properties.GetProperty("mode").GetString());
        Assert.Equal(change.Rules.Count, properties.GetProperty("selectedCount").GetInt32());
        foreach (var forbidden in new[] { PolicyReading, PolicyPublishing, "Sensitive synthetic title", "Synthetic private description",
            "syntheticPrivateArgument", "Synthetic private publishing description", "inputSchema", "arguments", "response", "credential", "denialReason" })
            Assert.DoesNotContain(forbidden, json, StringComparison.OrdinalIgnoreCase);
    }
}
