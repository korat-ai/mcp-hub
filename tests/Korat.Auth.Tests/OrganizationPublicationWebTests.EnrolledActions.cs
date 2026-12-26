using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Spaces;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task EnrolledActionsRequireTheStoredApprovalForBothReadersAndOwnerReplay()
    {
        var fault = new EmployeePolicyFault();
        return WithEmployeeListStatusAsync(async card =>
        {
            var host = card.WriterServices;
            var initial = await ReviewActionPolicyAsync(card, card.ReaderServices);
            var choice = new MemberActionChange(initial.Basis, Guid.NewGuid(), MemberActionMode.Restricted,
                [ObservedRule(initial, PolicyReading)]);
            var saved = await SaveActionPolicyAsync(card, card.ReaderServices, choice);
            var live = ReaderLive(card, initial.Basis.SnapshotDigest);
            // A compatible admission cannot turn missing evidence into permission.
            var allowed = await ReaderSelectAsync(card, live, PolicyReading, host: host);
            Assert.Equal(MemberActionClient.Selected, allowed.Client);
            Assert.NotNull(allowed.Ticket);
            var current = await ReviewActionPolicyAsync(card, host);
            var clear = new MemberActionChange(current.Basis, Guid.NewGuid(), MemberActionMode.Restricted, []);

            // Change only the second enrollment read after the worker wait.
            fault.Mode = "changed-approval";
            AssertReaderWithheld(await ReaderRecheckAsync(card, live, PolicyReading, allowed.Ticket, host: host));
            Assert.Equal(2, fault.EnrollmentReads);
            Assert.Equal(1, fault.Hits);
            foreach (var mode in new[] { "no-approval", "unknown-approval", "wide-copy" })
            {
                fault.Mode = mode;
                var before = fault.Hits;
                AssertReaderWithheld(await ReaderListAsync(card, live, host: host));
                AssertReaderWithheld(await ReaderSelectAsync(card, live, PolicyReading, host: host));
                await AssertActionPolicyRejectionAsync(SharingFailure.Unavailable, () => ReviewActionPolicyAsync(card, host));
                await AssertActionPolicyRejectionAsync(SharingFailure.Unavailable, () => SaveActionPolicyAsync(card, host, clear));
                Assert.Equal(before + 4, fault.Hits);
                // Idempotent replay reads the original receipt and approval, not today's policy.
                if (mode == "wide-copy") continue;
                await AssertActionPolicyRejectionAsync(SharingFailure.Unavailable, () => SaveActionPolicyAsync(card, host, choice));
                Assert.Equal(before + 5, fault.Hits);
            }

            fault.Mode = null;
            Assert.Equal(new MemberActionSaved(saved.Revision, true), await SaveActionPolicyAsync(card, host, choice));
            Assert.Equal(saved.Revision, (await ReviewActionPolicyAsync(card, host)).Basis.PolicyRevision);
            Assert.Equal(PolicyReading, Assert.Single((await ReaderListAsync(card, live, host: host)).Tools)
                .GetProperty("name").GetString());
            AssertReaderWithheld(await ReaderSelectAsync(card, live, PolicyPublishing, host: host));
            Assert.Single(await ActionPolicyAuditsAsync(card.Db));
            Assert.Equal(1, await card.Db.Set<MemberActionDecisionReceipt>().CountAsync());
        }, initial: PolicyListing, reviewSeconds: 3600, writerInterceptor: fault, restrictedEnrollment: true);
    }

    [Fact]
    public Task EnrolledActionsFirstChoiceAndWithdrawalRemainRestrictedAcrossHosts() =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            await using var issuer = await start(true);
            await using var reader = await start(true);
            await using var db = Database(issuer);
            await using var witness = await OpenActionPolicyDatabaseAsync(reader.Services);
            var existing = await db.AuthSessions.Select(s => s.Id).ToListAsync();
            using var owner = await SignInAsync(issuer, "owner");
            var session = Assert.Single((await db.AuthSessions.Select(s => s.Id).ToListAsync()).Except(existing));
            using var reviewer = await SignInAsync(issuer, "reviewer");
            using var employee = await SignInAsync(issuer, "employee");
            var space = await EnableAsync(owner);
            var publication = await PrepareEmployeeGrantPublicationAsync(issuer, owner, reviewer, employee, space);

            MemberActionPolicyRecord? beforeCatalog = null;
            var card = await ActivateActionPolicyAsync(issuer, db, clock, employee, owner, session, publication,
                approve: request => ApproveEnrolledActionRequestAsync(issuer.Services, owner, request),
                beforeObservation: async pending =>
                {
                    Assert.False(await witness.Set<MemberToolObservation>().AnyAsync());
                    beforeCatalog = await AssertEnrolledInitialRowAsync(witness, pending);
                    Assert.Empty(await ActionPolicyAuditsAsync(witness));
                    Assert.False(await witness.Set<MemberActionDecisionReceipt>().AnyAsync());
                    await AssertActionPolicyRejectionAsync(SharingFailure.Unavailable,
                        () => ReviewActionPolicyAsync(pending, reader.Services));
                    var probes = 0;
                    var live = ReaderLive(pending, "") with
                    {
                        ReadLocal = _ => { probes++; return null; },
                        ReadWorker = _ => { probes++; return Task.FromResult<MemberToolWorkerStamp?>(null); }
                    };
                    foreach (var enrollment in new[] { MemberActionEnrollment.Restricted, MemberActionEnrollment.Compatible })
                    {
                        var admission = ReaderAdmission(pending, enrollment);
                        AssertReaderWithheld(await ReaderListAsync(pending, live, admission, reader.Services));
                        AssertReaderWithheld(await ReaderSelectAsync(pending, live, PolicyReading, admission, reader.Services));
                    }
                    Assert.Equal(0, probes);
                });
            card = card with { ReaderServices = reader.Services };
            var initialRow = await AssertEnrolledInitialRowAsync(witness, card);
            Assert.Equivalent(Assert.IsType<MemberActionPolicyRecord>(beforeCatalog), initialRow, strict: true);
            var initial = await ReviewActionPolicyAsync(card, reader.Services);
            Assert.Equal(MemberActionMode.Restricted, initial.Mode);
            Assert.Equal(initialRow.Revision, initial.Basis.PolicyRevision);
            AssertActionPolicyRecord(card, initial, initialRow, "restricted");
            Assert.Equal(MemberActionReason.NotSelected, EvaluateAction(initial, PolicyReading).Reason);
            Assert.Equal(MemberActionReason.NotSelected, EvaluateAction(initial, PolicyPublishing).Reason);
            var installed = ReaderLive(card, initial.Basis.SnapshotDigest);
            await AssertEnrolledEmptyActionsAsync(card, installed);
            await AssertActionPolicyRejectionAsync(SharingFailure.Conflict, () => SaveActionPolicyAsync(card,
                issuer.Services, new(initial.Basis, Guid.NewGuid(), MemberActionMode.ServiceWide, [])));
            Assert.Equivalent(initialRow, await ReadActionPolicyRecordAsync(witness, card), strict: true);
            Assert.Empty(await ActionPolicyAuditsAsync(witness));
            Assert.False(await witness.Set<MemberActionDecisionReceipt>().AnyAsync());

            var first = new MemberActionChange(initial.Basis, Guid.NewGuid(), MemberActionMode.Restricted,
                [ObservedRule(initial, PolicyReading)]);
            // The owner loses the first reply; history is read on the other host before retrying.
            _ = await SaveActionPolicyAsync(card, issuer.Services, first);
            var stored = await ReadActionPolicyRecordAsync(witness, card);
            Assert.NotEqual(initialRow.Revision, stored.Revision);
            var replay = await SaveActionPolicyAsync(card, reader.Services, first);
            Assert.True(replay.Replayed);
            Assert.Equal(stored.Revision, replay.Revision);
            var audit = Assert.Single(await ActionPolicyAuditsAsync(witness));
            AssertActionPolicyAudit(card, first, replay.Revision, audit);
            await AssertActionPolicyReceiptAsync(witness, card, first, replay.Revision);

            var admissionAfterChoice = ReaderAdmission(card, MemberActionEnrollment.Restricted);
            var selection = await ReaderSelectAsync(card, installed, PolicyReading, admissionAfterChoice);
            Assert.Equal(MemberActionClient.Selected, selection.Client);
            Assert.NotNull(selection.Ticket);
            Assert.Equal(MemberActionClient.Selected, (await ReaderRecheckAsync(card, installed, PolicyReading,
                selection.Ticket, admissionAfterChoice, issuer.Services)).Client);
            foreach (var enrollment in new[] { MemberActionEnrollment.Restricted, MemberActionEnrollment.Compatible })
            {
                var admission = ReaderAdmission(card, enrollment);
                var list = await ReaderListAsync(card, installed, admission);
                Assert.Equal(MemberActionClient.Selected, list.Client);
                Assert.Equal(PolicyReading, Assert.Single(list.Tools).GetProperty("name").GetString());
                AssertReaderWithheld(await ReaderSelectAsync(card, installed, PolicyPublishing, admission));
            }
            await AssertActionPolicyRejectionAsync(SharingFailure.Conflict, () => SaveActionPolicyAsync(card,
                reader.Services, new(initial.Basis, Guid.NewGuid(), MemberActionMode.Restricted,
                    [ObservedRule(initial, PolicyPublishing)])));
            var selected = await ReviewActionPolicyAsync(card, reader.Services);
            Assert.Equal(stored.Revision, selected.Basis.PolicyRevision);
            await AssertActionPolicyRejectionAsync(SharingFailure.Conflict, () => SaveActionPolicyAsync(card,
                reader.Services, new(selected.Basis, Guid.NewGuid(), MemberActionMode.ServiceWide, [])));
            var clear = new MemberActionChange(selected.Basis, Guid.NewGuid(), MemberActionMode.Restricted, []);
            var cleared = await SaveActionPolicyAsync(card, reader.Services, clear);
            Assert.False(cleared.Replayed);
            Assert.NotEqual(stored.Revision, cleared.Revision);
            AssertReaderWithheld(await ReaderRecheckAsync(card, installed, PolicyReading, selection.Ticket, admissionAfterChoice));
            await AssertEnrolledEmptyActionsAsync(card, installed);
            var clearedRow = await ReadActionPolicyRecordAsync(witness, card);
            Assert.Equal(cleared.Revision, clearedRow.Revision);
            Assert.Equal("restricted", clearedRow.Mode);
            Assert.Equal(initialRow.Stamp, clearedRow.Stamp);
            Assert.Equal(new byte[4], clearedRow.Rules);
            var oldReplay = await SaveActionPolicyAsync(card, issuer.Services, first);
            Assert.Equal(new MemberActionSaved(stored.Revision, true), oldReplay);
            Assert.Equivalent(clearedRow, await ReadActionPolicyRecordAsync(witness, card), strict: true);
            await AssertEnrolledEmptyActionsAsync(card, installed);
            Assert.Equal(2, await witness.Set<MemberActionDecisionReceipt>().CountAsync());
            await AssertActionPolicyReceiptAsync(witness, card, clear, cleared.Revision);
            var audits = await ActionPolicyAuditsAsync(witness);
            Assert.Equal(2, audits.Length);
            Assert.Equal(audit.Seq, audits[0].Seq);
            AssertActionPolicyAudit(card, clear, cleared.Revision, audits[1]);
            Assert.True((await new AuditVerifier(card.Opening.Databases).VerifyAsync()).Ok);
            AssertNoClusterCalls(issuer);
            AssertNoClusterCalls(reader);
        }, dcr: false, memberHttpCoverage: true, configureStartup: EnrolledActionSettings);

    [Fact]
    public Task EnrolledActionsReissueStartsEmptyAndPreservesColleagueAndOtherOrganization() =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            await using var issuer = await start(true);
            await using var reader = await start(true);
            await using var db = Database(issuer);
            await using var witness = await OpenActionPolicyDatabaseAsync(reader.Services);
            var existing = await db.AuthSessions.Select(s => s.Id).ToListAsync();
            using var north = await SignInAsync(issuer, "owner");
            var northSession = Assert.Single((await db.AuthSessions.Select(s => s.Id).ToListAsync()).Except(existing));
            using var reviewer = await SignInAsync(issuer, "reviewer");
            using var anna = await SignInAsync(issuer, "employee");
            using var boris = await SignInAsync(issuer, "second-employee");
            var knownSessions = await db.AuthSessions.Select(s => s.Id).ToListAsync();
            using var south = await SignInAsync(issuer, "other-owner");
            var southSession = Assert.Single((await db.AuthSessions.Select(s => s.Id).ToListAsync()).Except(knownSessions));
            var northSpace = await EnableAsync(north, "North");
            var review = await InviteAsync(north, northSpace, reviewer);
            var annaAssignment = await InviteAsync(north, northSpace, anna);
            var borisAssignment = await InviteAsync(north, northSpace, boris);
            var source = await AddSourceAsync(issuer, northSpace.SpaceId);
            var annaPublication = await PublishForRenewalAsync(north, reviewer, review, annaAssignment, source.Id.Value);
            var borisPublication = await PublishForRenewalAsync(north, reviewer, review, borisAssignment, source.Id.Value);

            async Task<EmployeeListCard> ActivateAnna() => (await ActivateActionPolicyAsync(issuer, db, clock, anna, north,
                northSession, annaPublication, approve: request => ApproveEnrolledActionRequestAsync(issuer.Services, north, request)))
                with { ReaderServices = reader.Services };
            var first = await ActivateAnna();
            var peer = (await ActivateActionPolicyAsync(issuer, db, clock, boris, north, northSession, borisPublication))
                with { ReaderServices = reader.Services };
            var other = (await ActivateActionPolicyAsync(issuer, db, clock, anna, south, southSession,
                await PrepareEmployeeGrantPublicationAsync(issuer, south, reviewer, anna, await EnableAsync(south, "South"))))
                with { ReaderServices = reader.Services };
            Assert.Equal(first.Scope.Pin.ClientId, peer.Scope.Pin.ClientId);
            Assert.Equal(first.Scope.Pin.ServerId, peer.Scope.Pin.ServerId);
            Assert.Equal(first.Scope.Pin.SpaceId, peer.Scope.Pin.SpaceId);
            Assert.NotEqual(first.Scope.Pin.AccountId, peer.Scope.Pin.AccountId);
            Assert.Equal(first.Scope.Pin.AccountId, other.Scope.Pin.AccountId);
            Assert.Equal(first.Scope.Pin.ClientId, other.Scope.Pin.ClientId);
            var peerRow = await ReadActionPolicyRecordAsync(witness, peer);
            var otherRow = await ReadActionPolicyRecordAsync(witness, other);
            Assert.NotEqual(peerRow.OrganizationId, otherRow.OrganizationId);
            Assert.Equal("serviceWide", peerRow.Mode);
            Assert.Equal("serviceWide", otherRow.Mode);
            var initial = await ReviewActionPolicyAsync(first, reader.Services);
            var choose = new MemberActionChange(initial.Basis, Guid.NewGuid(), MemberActionMode.Restricted,
                [ObservedRule(initial, PolicyReading)]);
            var chosen = await SaveActionPolicyAsync(first, issuer.Services, choose);
            Assert.False(chosen.Replayed);
            var firstLive = ReaderLive(first, initial.Basis.SnapshotDigest);
            var firstAdmission = ReaderAdmission(first, MemberActionEnrollment.Restricted);
            var selection = await ReaderSelectAsync(first, firstLive, PolicyReading, firstAdmission);
            Assert.Equal(MemberActionClient.Selected, selection.Client);
            Assert.NotNull(selection.Ticket);
            var history = await ReadActionPolicyRecordAsync(witness, first);
            await first.Withdraw();
            AssertReaderWithheld(await ReaderRecheckAsync(first, firstLive, PolicyReading, selection.Ticket, firstAdmission));
            var replacement = await ActivateAnna();
            Assert.Equal(first.Scope.Pin.AccountId, replacement.Scope.Pin.AccountId);
            Assert.Equal(first.Scope.Pin.ClientId, replacement.Scope.Pin.ClientId);
            Assert.Equal(first.Scope.Pin.ServerId, replacement.Scope.Pin.ServerId);
            Assert.Equal(first.Scope.Consumer, replacement.Scope.Consumer);
            Assert.NotEqual(first.Scope.Pin.GrantId, replacement.Scope.Pin.GrantId);
            Assert.NotEqual(first.Scope.Pin.ActivationId, replacement.Scope.Pin.ActivationId);
            var fresh = await AssertEnrolledInitialRowAsync(witness, replacement);
            Assert.NotEqual(history.Revision, fresh.Revision);
            var reviewed = await ReviewActionPolicyAsync(replacement, reader.Services);
            Assert.Equal(MemberActionMode.Restricted, reviewed.Mode);
            Assert.Equal(fresh.Revision, reviewed.Basis.PolicyRevision);
            await AssertEnrolledEmptyActionsAsync(replacement, ReaderLive(replacement, reviewed.Basis.SnapshotDigest));
            await AssertActionPolicyRejectionAsync(SharingFailure.Unavailable, () => SaveActionPolicyAsync(first,
                reader.Services, choose));
            Assert.Equivalent(history, await ReadActionPolicyRecordAsync(witness, first), strict: true);
            await AssertActionPolicyReceiptAsync(witness, first, choose, chosen.Revision);
            AssertActionPolicyAudit(first, choose, chosen.Revision, Assert.Single(await ActionPolicyAuditsAsync(witness)));
            Assert.Equal(1, await witness.Set<MemberActionDecisionReceipt>().CountAsync());
            Assert.Equal(4, await witness.Set<MemberActionPolicyRecord>().CountAsync());
            foreach (var (independent, original) in new[] { (peer, peerRow), (other, otherRow) })
            {
                Assert.Equivalent(original, await ReadActionPolicyRecordAsync(witness, independent), strict: true);
                var independentReview = await ReviewActionPolicyAsync(independent, reader.Services);
                Assert.Equal(MemberActionMode.ServiceWide, independentReview.Mode);
                Assert.Equal(MemberActionClient.UseServiceRoute, (await ReaderSelectAsync(independent,
                    ReaderLive(independent, independentReview.Basis.SnapshotDigest), PolicyReading)).Client);
            }
            Assert.True((await new AuditVerifier(first.Opening.Databases).VerifyAsync()).Ok);
            AssertNoClusterCalls(issuer);
            AssertNoClusterCalls(reader);
        }, dcr: false, memberHttpCoverage: true, configureStartup: EnrolledActionSettings);

    private static void EnrolledActionSettings(IConfiguration settings)
    {
        settings["Organizations:MemberToolObservationsEnabled"] = "true";
        settings["Organizations:MemberToolReviewMaxAgeSeconds:Default"] = "3600";
    }

    private static async Task ApproveEnrolledActionRequestAsync(IServiceProvider host, Account owner, RequestRow request)
    {
        await using var scope = host.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Headers.Cookie = owner.Client.DefaultRequestHeaders.GetValues("Cookie").Single();
        var actor = Assert.IsType<SharingActor>(await services.GetRequiredService<OrganizationSsoProof>().ResolveAsync(context, default));
        Assert.Equal(owner.Id, actor.Identity.User.Value);
        await services.GetRequiredService<OrganizationPublications>().ApproveRestrictedRequestAsync(actor, request.Id, request.Version, default);
        await using var db = await OpenActionPolicyDatabaseAsync(host);
        var approved = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(r => r.Id == request.Id);
        Assert.Equal("approved", approved.Status);
        Assert.NotEqual(request.Version, approved.Version);
        Assert.Equal(request.Version, approved.ReviewedVersion);
        Assert.Equal("restricted", await db.Database.SqlQuery<string>($"""
            SELECT "ActionEnrollment" AS "Value" FROM "MemberServiceRequests"
            WHERE "Id" = {approved.Id} AND "Version" = {approved.Version}
            """).SingleAsync());
        Assert.False(await db.Set<MemberActivation>().AnyAsync(a => a.RequestId == approved.Id));
    }

    private static async Task<MemberActionPolicyRecord> AssertEnrolledInitialRowAsync(KoratDbContext db, EmployeeListCard card)
    {
        var row = await ReadActionPolicyRecordAsync(db, card);
        var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == row.ActivationId);
        var enrollment = await db.Database.SqlQuery<string>($"""
            SELECT "ActionEnrollment" AS "Value" FROM "MemberServiceRequests"
            WHERE "Id" = {activation.RequestId} AND "Version" = {activation.ApprovedVersion}
            """).SingleAsync();
        Assert.Equal("restricted", enrollment);
        Assert.Equal("restricted", row.Mode);
        Assert.Equal(1, row.FormatVersion);
        Assert.Equal(new byte[4], row.Rules);
        Assert.Equal(card.Scope.Pin.Stamp, row.Stamp);
        Assert.Equal(card.Scope.Pin.GrantId, row.GrantId);
        Assert.NotEqual(Guid.Empty, row.Revision);
        Assert.True(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.MemberActivation &&
            e.TargetId == activation.Id.ToString("N")));
        return row;
    }

    private static async Task AssertEnrolledEmptyActionsAsync(EmployeeListCard card, MemberActionLive installed)
    {
        foreach (var enrollment in new[] { MemberActionEnrollment.Restricted, MemberActionEnrollment.Compatible })
        {
            var admission = ReaderAdmission(card, enrollment);
            var catalog = await ReaderListAsync(card, installed, admission);
            Assert.Equal(MemberActionClient.Selected, catalog.Client);
            Assert.Empty(catalog.Tools);
            AssertReaderWithheld(await ReaderSelectAsync(card, installed, PolicyReading, admission));
            AssertReaderWithheld(await ReaderSelectAsync(card, installed, PolicyPublishing, admission));
        }
    }
}
