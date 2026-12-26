using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string EmployeeReaderListing = """
        [{"name":"read_release_instructions","title":"Read release guide",
          "description":"Synthetic release instructions","inputSchema":{"type":"object","properties":{
          "release":{"type":"string"}}},"annotations":{"readOnlyHint":true}},
         {"name":"Read_Release_Instructions","title":"Hidden case variant"},
         {"name":"publish_release","title":"Hidden publishing title","description":"Hidden publishing description",
          "inputSchema":{"type":"object","properties":{"hiddenArgument":{"type":"string"}}},
          "annotations":{"title":"Hidden publishing annotation"}}]
        """;

    [Fact]
    public Task EmployeeActionReaderDirectSelectionAndCatalogExposeOnlySelectedOriginalDefinitions() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var basis = await ReviewActionPolicyAsync(card, card.WriterServices);
            await SaveActionPolicyAsync(card, card.WriterServices, new(basis.Basis, Guid.NewGuid(),
                MemberActionMode.Restricted, [ObservedRule(basis, PolicyReading)]));
            var live = ReaderLive(card, basis.Basis.SnapshotDigest);
            await using var witness = await OpenActionPolicyDatabaseAsync(card.ReaderServices);
            // The owner has signed out of both test hosts. The approved
            // publication and the employee's admission are still current.
            var ownerSessions = witness.AuthSessions.Where(s =>
                s.UserId == new Korat.Domain.Auth.UserId(card.Owner.Id) && s.RevokedAt == null);
            Assert.True(await ownerSessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, card.Clock.Now)) > 0);
            Assert.False(await ownerSessions.AnyAsync());
            var original = await ReadActionPolicyRecordAsync(witness, card);
            var auditBefore = await EmployeeReaderAuditSequencesAsync(witness);
            var receipt = Assert.Single(await witness.Set<MemberActionDecisionReceipt>().AsNoTracking().ToListAsync());

            // A fresh selection uses the original name without any employee list history.
            var direct = await ReaderSelectAsync(card, live, PolicyReading);
            Assert.Equal(MemberActionClient.Selected, direct.Client);
            Assert.NotNull(direct.Ticket);
            var hidden = await ReaderSelectAsync(card, live, PolicyPublishing);
            var absent = await ReaderSelectAsync(card, live, "synthetic_missing_action");
            Assert.Equal(MemberActionClient.Unavailable, hidden.Client);
            Assert.Null(hidden.Ticket);
            Assert.Equivalent(hidden, absent, strict: true);
            Assert.Equal(JsonSerializer.Serialize(hidden), JsonSerializer.Serialize(absent));
            using var publicDecision = JsonDocument.Parse(JsonSerializer.Serialize(direct));
            Assert.Equal("Client", Assert.Single(publicDecision.RootElement.EnumerateObject()).Name);
            Assert.Equivalent(hidden, await ReaderSelectAsync(card, live, "Read_Release_Instructions"), strict: true);
            Assert.Equivalent(hidden, await ReaderSelectAsync(card, live, "Read release guide"), strict: true);

            var catalog = await ReaderListAsync(card, live);
            Assert.Equal(MemberActionClient.Selected, catalog.Client);
            var definition = Assert.Single(catalog.Tools);
            using var supplied = JsonDocument.Parse(EmployeeReaderListing);
            Assert.Equal(PolicyReading, definition.GetProperty("name").GetString());
            Assert.True(JsonElement.DeepEquals(supplied.RootElement[0], definition));
            var projection = JsonSerializer.Serialize(catalog);
            using var publicCatalog = JsonDocument.Parse(projection);
            Assert.Equal(new[] { "Client", "Tools" }, publicCatalog.RootElement.EnumerateObject()
                .Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
            foreach (var withheld in new[] { PolicyPublishing, "Hidden case variant", "Hidden publishing title",
                "Hidden publishing description", "Hidden publishing annotation", "hiddenArgument" })
                Assert.DoesNotContain(withheld, projection, StringComparison.OrdinalIgnoreCase);

            var afterList = await ReaderSelectAsync(card, live, PolicyReading);
            Assert.Equal(MemberActionClient.Selected, afterList.Client);
            Assert.NotNull(afterList.Ticket);
            Assert.Equal(MemberActionClient.Selected,
                (await ReaderRecheckAsync(card, live, PolicyReading, direct.Ticket)).Client);
            Assert.Equivalent(hidden, await ReaderSelectAsync(card, live, PolicyPublishing), strict: true);
            Assert.Equivalent(hidden, await ReaderSelectAsync(card, live, "synthetic_missing_action"), strict: true);
            Assert.Equivalent(original, await ReadActionPolicyRecordAsync(witness, card), strict: true);
            Assert.Equivalent(receipt, Assert.Single(await witness.Set<MemberActionDecisionReceipt>().AsNoTracking()
                .ToListAsync()), strict: true);
            Assert.Equal(auditBefore, await EmployeeReaderAuditSequencesAsync(witness));
        }, initial: EmployeeReaderListing, reviewSeconds: 3600);

    [Fact]
    public Task EmployeeActionReaderPendingSelectionCannotResumeAfterDecisionIsRestored() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var initial = await ReviewActionPolicyAsync(card, card.WriterServices);
            var rule = ObservedRule(initial, PolicyReading);
            var edit = new MemberActionChange(initial.Basis, Guid.NewGuid(), MemberActionMode.Restricted, [rule]);
            // Simulate an acknowledgement lost after the owner decision commits.
            _ = await SaveActionPolicyAsync(card, card.WriterServices, edit);
            var live = ReaderLive(card, initial.Basis.SnapshotDigest);
            await using var witness = await OpenActionPolicyDatabaseAsync(card.ReaderServices);
            var committed = await ReadActionPolicyRecordAsync(witness, card);
            Assert.NotEqual(initial.Basis.PolicyRevision, committed.Revision);
            Assert.Single(await ActionPolicyAuditsAsync(witness));
            var beforeRetry = await EmployeeReaderAuditSequencesAsync(witness);

            // The first employee read's reply is also lost. Independently scoped
            // reads on the other host must see the committed decision.
            var discardedReply = await ReaderListAsync(card, live, host: card.WriterServices);
            Assert.Equal(MemberActionClient.Selected, discardedReply.Client);
            Assert.Equal(PolicyReading, Assert.Single(discardedReply.Tools).GetProperty("name").GetString());
            var catalog = await ReaderListAsync(card, live, host: card.ReaderServices);
            Assert.Equal(MemberActionClient.Selected, catalog.Client);
            Assert.Equal(PolicyReading, Assert.Single(catalog.Tools).GetProperty("name").GetString());
            var pending = await ReaderSelectAsync(card, live, PolicyReading, host: card.ReaderServices);
            Assert.Equal(MemberActionClient.Selected, pending.Client);
            Assert.NotNull(pending.Ticket);
            Assert.Equal(MemberActionClient.Selected,
                (await ReaderRecheckAsync(card, live, PolicyReading, pending.Ticket, host: card.WriterServices)).Client);
            Assert.Equal(beforeRetry, await EmployeeReaderAuditSequencesAsync(witness));
            Assert.Equivalent(committed, await ReadActionPolicyRecordAsync(witness, card), strict: true);
            Assert.Single(await witness.Set<MemberActionDecisionReceipt>().AsNoTracking().ToListAsync());
            var acknowledged = await ReviewActionPolicyAsync(card, card.ReaderServices);
            Assert.Equal(committed.Revision, acknowledged.Basis.PolicyRevision);

            // Change the decision while another independent selection is in
            // its final witness wait, using the real owner decision path.
            var reached = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var checks = 0;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var paused = live with
            {
                ReadWorker = async token =>
                {
                    if (++checks == 2)
                    {
                        reached.TrySetResult(token);
                        await release.Task.WaitAsync(token);
                    }
                    return card.Reads.Stamp;
                }
            };
            var waiting = ReaderSelectAsync(card, paused, PolicyReading, host: card.ReaderServices, ct: timeout.Token);
            MemberActionSaved revoked;
            try
            {
                Assert.Same(reached.Task, await Task.WhenAny(reached.Task, waiting).WaitAsync(timeout.Token));
                revoked = await SaveActionPolicyAsync(card, card.WriterServices, new(acknowledged.Basis,
                    Guid.NewGuid(), MemberActionMode.Restricted, []), ct: timeout.Token);
                Assert.False(waiting.IsCompleted);
                Assert.False((await reached.Task).IsCancellationRequested);
            }
            finally { release.TrySetResult(); }
            var raced = await waiting.WaitAsync(timeout.Token);
            Assert.Equal(MemberActionClient.Unavailable, raced.Client);
            Assert.Null(raced.Ticket);

            var denied = await ReaderRecheckAsync(card, live, PolicyReading, pending.Ticket, host: card.WriterServices);
            Assert.Equal(MemberActionClient.Unavailable, denied.Client);
            Assert.Null(denied.Ticket);
            Assert.Equivalent(denied, await ReaderSelectAsync(card, live, PolicyReading), strict: true);
            var empty = await ReaderListAsync(card, live);
            Assert.Equal(MemberActionClient.Selected, empty.Client);
            Assert.Empty(empty.Tools);

            var deniedReview = await ReviewActionPolicyAsync(card, card.WriterServices);
            Assert.Equal(revoked.Revision, deniedReview.Basis.PolicyRevision);
            Assert.Equal(rule.Generation, ObservedRule(deniedReview, PolicyReading).Generation);
            var restored = await SaveActionPolicyAsync(card, card.WriterServices, new(deniedReview.Basis,
                Guid.NewGuid(), MemberActionMode.Restricted, [rule]));
            Assert.NotEqual(committed.Revision, restored.Revision);
            Assert.NotEqual(revoked.Revision, restored.Revision);

            // Same admitted execution and definition, but a new decision revision.
            // A new context can start a fresh request; the old ticket stays denied.
            var freshLive = ReaderLive(card, await ReaderDigestAsync(card));
            var auditBefore = await EmployeeReaderAuditSequencesAsync(witness);
            Assert.Equivalent(denied, await ReaderRecheckAsync(card, freshLive, PolicyReading, pending.Ticket), strict: true);
            var fresh = await ReaderSelectAsync(card, freshLive, PolicyReading);
            Assert.Equal(MemberActionClient.Selected, fresh.Client);
            Assert.NotNull(fresh.Ticket);
            Assert.Equal(MemberActionClient.Selected,
                (await ReaderRecheckAsync(card, freshLive, PolicyReading, fresh.Ticket, host: card.WriterServices)).Client);
            Assert.Equivalent(denied, await ReaderRecheckAsync(card, freshLive, PolicyPublishing, fresh.Ticket), strict: true);
            Assert.Equal(PolicyReading, Assert.Single((await ReaderListAsync(card, freshLive)).Tools)
                .GetProperty("name").GetString());
            Assert.Equal(auditBefore, await EmployeeReaderAuditSequencesAsync(witness));
            Assert.Equal(3, (await ActionPolicyAuditsAsync(witness)).Length);
            Assert.Equal(3, await witness.Set<MemberActionDecisionReceipt>().CountAsync());
            Assert.Equal(restored.Revision, (await ReadActionPolicyRecordAsync(witness, card)).Revision);
        }, initial: PolicyListing, reviewSeconds: 3600);

    private static Task<long[]> EmployeeReaderAuditSequencesAsync(KoratDbContext db) => db.AuditEvents.AsNoTracking()
        .OrderBy(e => e.Seq).Select(e => e.Seq).ToArrayAsync();
}
