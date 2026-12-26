using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task EmployeeActionReaderKeepsTwoEmployeesOnTheSameServiceIndependent() =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            await using var setup = await start(true);
            await using var db = Database(setup);
            var known = await db.AuthSessions.Select(s => s.Id).ToListAsync();
            using var owner = await SignInAsync(setup, "owner");
            var session = Assert.Single((await db.AuthSessions.Select(s => s.Id).ToListAsync()).Except(known));
            using var reviewer = await SignInAsync(setup, "reviewer");
            using var anna = await SignInAsync(setup, "employee");
            using var boris = await SignInAsync(setup, "second-employee");
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var annaAssignment = await InviteAsync(owner, space, anna);
            var borisAssignment = await InviteAsync(owner, space, boris);
            var source = await AddSourceAsync(setup, space.SpaceId);
            var first = await ActivateActionPolicyAsync(setup, db, clock, anna, owner, session,
                await PublishForRenewalAsync(owner, reviewer, review, annaAssignment, source.Id.Value));
            var peer = await ActivateActionPolicyAsync(setup, db, clock, boris, owner, session,
                await PublishForRenewalAsync(owner, reviewer, review, borisAssignment, source.Id.Value));
            Assert.Equal(first.Scope.Pin.ServerId, peer.Scope.Pin.ServerId);
            Assert.Equal(first.Scope.Pin.SpaceId, peer.Scope.Pin.SpaceId);
            Assert.Equal(first.Scope.Pin.ClientId, peer.Scope.Pin.ClientId);
            Assert.NotEqual(first.Scope.Pin.AccountId, peer.Scope.Pin.AccountId);
            Assert.NotEqual(first.Scope.Consumer, peer.Scope.Consumer);

            await using var editor = await start(true);
            // Open a second real reservation for Anna's existing grant without
            // installing a catalog there. Both sessions are eligible under
            // the ordinary policy. Only the first observed the listing.
            var (_, siblingScope, bind) = await PrepareEmployeeListScopeAsync(setup, first.Opening, stream: true);
            var ordinary = await ReviewActionPolicyAsync(first, editor.Services);
            var sibling = ReaderAdmission(first with { Scope = siblingScope, Reads = bind(ordinary.Observation.Reading) });
            Assert.Equal(first.Scope.Pin, sibling.Pin);
            Assert.NotEqual(first.Scope.SessionId, sibling.SessionId);
            var active = ReaderLive(first, ordinary.Basis.SnapshotDigest);
            Assert.Equal(MemberActionClient.UseServiceRoute, (await ReaderListAsync(first, active, sibling)).Client);
            Assert.Equal(MemberActionClient.UseServiceRoute, (await ReaderListAsync(first, active)).Client);
            var read = await RestrictEmployeeReaderAsync(first, editor.Services, PolicyReading);
            var publish = await RestrictEmployeeReaderAsync(peer, editor.Services, PolicyPublishing);
            var audits = await EmployeeReaderAuditSequencesAsync(db);
            var ticket = await AssertEmployeeReaderChoiceAsync(first, read, PolicyReading, PolicyPublishing);
            // Even the exact matching local and worker callbacks from Anna's
            // first session cannot substitute for the second session's evidence.
            AssertReaderWithheld(await ReaderListAsync(first, read, sibling));
            AssertReaderWithheld(await ReaderSelectAsync(first, read, PolicyReading, sibling));
            AssertReaderWithheld(await ReaderRecheckAsync(first, read, PolicyReading, ticket, sibling));
            Assert.Equal(MemberActionClient.Selected, (await ReaderRecheckAsync(first, read, PolicyReading, ticket)).Client);
            var peerTicket = await AssertEmployeeReaderChoiceAsync(peer, publish, PolicyPublishing, PolicyReading);
            var wrongWitness = await ReaderSelectAsync(first, publish, PolicyReading);
            Assert.Equal(MemberActionClient.Unavailable, wrongWitness.Client);
            Assert.Null(wrongWitness.Ticket);
            Assert.Equal(audits, await EmployeeReaderAuditSequencesAsync(db));

            // Removing one employee's original approved access must not affect
            // an independently authorized employee using the same app and service.
            await first.Withdraw();
            var afterWithdrawal = await EmployeeReaderAuditSequencesAsync(db);
            var removed = await ReaderListAsync(first, read);
            Assert.Equal(MemberActionClient.Unavailable, removed.Client);
            Assert.Empty(removed.Tools);
            Assert.Equal(MemberActionClient.Unavailable, (await ReaderSelectAsync(first, read, PolicyReading)).Client);
            Assert.Equal(MemberActionClient.Unavailable, (await ReaderRecheckAsync(first, read, PolicyReading, ticket)).Client);
            Assert.Equal(MemberActionClient.Selected, (await ReaderRecheckAsync(peer, publish, PolicyPublishing, peerTicket)).Client);
            await AssertEmployeeReaderChoiceAsync(peer, publish, PolicyPublishing, PolicyReading);
            Assert.Equal(afterWithdrawal, await EmployeeReaderAuditSequencesAsync(db));
            Assert.Equal(2, (await ActionPolicyAuditsAsync(db)).Length);
            Assert.Equal(2, await db.Set<MemberActionDecisionReceipt>().CountAsync());
            AssertNoClusterCalls(setup);
            AssertNoClusterCalls(editor);
        }, dcr: false, memberHttpCoverage: true, configureStartup: settings =>
        {
            settings["Organizations:MemberToolObservationsEnabled"] = "true";
            settings["Organizations:MemberToolReviewMaxAgeSeconds:Default"] = "3600";
        });

    [Fact]
    public Task EmployeeActionReaderKeepsOtherOrganizationAppAndReplacementAdmissionIndependent() =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            await using var setup = await start(true);
            await using var db = Database(setup);
            const string secondClient = "synthetic-reader-editor";
            await RegisterConsentClientAsync(setup, secondClient);
            using var reviewer = await SignInAsync(setup, "reviewer");
            using var employee = await SignInAsync(setup, "employee");
            var known = await db.AuthSessions.Select(s => s.Id).ToListAsync();
            using var north = await SignInAsync(setup, "owner");
            var northSession = Assert.Single((await db.AuthSessions.Select(s => s.Id).ToListAsync()).Except(known));
            known.Add(northSession);
            using var south = await SignInAsync(setup, "other-owner");
            var southSession = Assert.Single((await db.AuthSessions.Select(s => s.Id).ToListAsync()).Except(known));
            var service = await PrepareEmployeeGrantPublicationAsync(setup, north, reviewer, employee,
                await EnableAsync(north, "North"));
            var first = await ActivateActionPolicyAsync(setup, db, clock, employee, north, northSession, service);
            var second = await ActivateActionPolicyAsync(setup, db, clock, employee, north, northSession, service, secondClient);
            var other = await ActivateActionPolicyAsync(setup, db, clock, employee, south, southSession,
                await PrepareEmployeeGrantPublicationAsync(setup, south, reviewer, employee, await EnableAsync(south, "South")));
            Assert.Equal(first.Scope.Pin.ServerId, second.Scope.Pin.ServerId);
            Assert.NotEqual(first.Scope.Pin.ClientId, second.Scope.Pin.ClientId);
            Assert.Equal(first.Scope.Pin.ClientId, other.Scope.Pin.ClientId);
            Assert.Equal(first.Scope.Pin.AccountId, other.Scope.Pin.AccountId);

            await using var editor = await start(true);
            var firstReview = await ReviewActionPolicyAsync(first, editor.Services);
            var otherReview = await ReviewActionPolicyAsync(other, editor.Services);
            Assert.NotEqual(firstReview.Basis.Scope.Organization, otherReview.Basis.Scope.Organization);
            var firstLive = await RestrictEmployeeReaderAsync(first, editor.Services, PolicyReading);
            var secondLive = await RestrictEmployeeReaderAsync(second, editor.Services, PolicyPublishing, PolicyReading);
            var otherLive = await RestrictEmployeeReaderAsync(other, editor.Services, PolicyPublishing, PolicyReading);
            var earlyAudits = await EmployeeReaderAuditSequencesAsync(db);
            var oldTicket = await AssertEmployeeReaderChoiceAsync(first, firstLive, PolicyReading, PolicyPublishing);
            const string absent = "synthetic_missing_action";
            var alternateTicket = await AssertEmployeeReaderChoiceAsync(second, secondLive, PolicyPublishing, absent,
                additional: [PolicyReading]);
            var otherTicket = await AssertEmployeeReaderChoiceAsync(other, otherLive, PolicyPublishing, absent,
                additional: [PolicyReading]);
            // The same name is permitted in these contexts. Alter one app or
            // one organization's admission, with the same employee, and keep
            // the original ticket; neither substitute authorizes that request.
            Assert.Equal(MemberActionClient.Selected, (await ReaderSelectAsync(second, secondLive, PolicyReading)).Client);
            Assert.Equal(MemberActionClient.Selected, (await ReaderSelectAsync(other, otherLive, PolicyReading)).Client);
            Assert.Equal(MemberActionClient.Unavailable,
                (await ReaderRecheckAsync(second, secondLive, PolicyReading, oldTicket)).Client);
            Assert.Equal(MemberActionClient.Unavailable,
                (await ReaderRecheckAsync(other, otherLive, PolicyReading, oldTicket)).Client);
            Assert.Equal(MemberActionClient.Unavailable,
                (await ReaderRecheckAsync(other, otherLive, PolicyPublishing, alternateTicket)).Client);
            Assert.Equal(MemberActionClient.Unavailable,
                (await ReaderRecheckAsync(second, secondLive, PolicyPublishing, otherTicket)).Client);
            Assert.Equal(earlyAudits, await EmployeeReaderAuditSequencesAsync(db));

            var secondRecord = await ReadActionPolicyRecordAsync(db, second);
            var otherRecord = await ReadActionPolicyRecordAsync(db, other);
            await first.Withdraw();
            var replacement = await ActivateActionPolicyAsync(setup, db, clock, employee, north, northSession, service);
            Assert.Equal(first.Scope.Pin.ClientId, replacement.Scope.Pin.ClientId);
            Assert.Equal(first.Scope.Pin.ServerId, replacement.Scope.Pin.ServerId);
            Assert.NotEqual(first.Scope.Pin.GrantId, replacement.Scope.Pin.GrantId);
            Assert.NotEqual(first.Scope.Pin.ActivationId, replacement.Scope.Pin.ActivationId);
            var freshReview = await ReviewActionPolicyAsync(replacement, editor.Services);
            Assert.Equal(MemberActionMode.ServiceWide, freshReview.Mode);
            var compatibility = await ReaderListAsync(replacement, ReaderLive(replacement, freshReview.Basis.SnapshotDigest));
            Assert.Equal(MemberActionClient.UseServiceRoute, compatibility.Client);
            Assert.Empty(compatibility.Tools);
            var replacementLive = await RestrictEmployeeReaderAsync(replacement, editor.Services, PolicyReading);

            await using var restarted = await start(true);
            var auditBefore = await EmployeeReaderAuditSequencesAsync(db);
            var denied = await ReaderRecheckAsync(replacement, replacementLive, PolicyReading, oldTicket,
                host: restarted.Services);
            Assert.Equal(MemberActionClient.Unavailable, denied.Client);
            Assert.Null(denied.Ticket);
            Assert.Equal(MemberActionClient.Unavailable,
                (await ReaderSelectAsync(first, firstLive, PolicyReading, host: restarted.Services)).Client);
            Assert.Equal(MemberActionClient.Unavailable, (await ReaderListAsync(first, firstLive, host: restarted.Services)).Client);
            Assert.Equal(MemberActionClient.Selected,
                (await ReaderRecheckAsync(second, secondLive, PolicyPublishing, alternateTicket, host: restarted.Services)).Client);
            Assert.Equal(MemberActionClient.Selected,
                (await ReaderRecheckAsync(other, otherLive, PolicyPublishing, otherTicket, host: restarted.Services)).Client);
            await AssertEmployeeReaderChoiceAsync(replacement, replacementLive, PolicyReading, PolicyPublishing, restarted.Services);
            await AssertEmployeeReaderChoiceAsync(second, secondLive, PolicyPublishing, absent, restarted.Services,
                PolicyReading);
            await AssertEmployeeReaderChoiceAsync(other, otherLive, PolicyPublishing, absent, restarted.Services,
                PolicyReading);
            Assert.Equivalent(secondRecord, await ReadActionPolicyRecordAsync(db, second), strict: true);
            Assert.Equivalent(otherRecord, await ReadActionPolicyRecordAsync(db, other), strict: true);
            Assert.Equal(auditBefore, await EmployeeReaderAuditSequencesAsync(db));
            Assert.Equal(4, (await ActionPolicyAuditsAsync(db)).Length);
            Assert.Equal(4, await db.Set<MemberActionDecisionReceipt>().CountAsync());
            AssertNoClusterCalls(setup);
            AssertNoClusterCalls(editor);
            AssertNoClusterCalls(restarted);
        }, dcr: false, memberHttpCoverage: true, configureStartup: settings =>
        {
            settings["Organizations:MemberToolObservationsEnabled"] = "true";
            settings["Organizations:MemberToolReviewMaxAgeSeconds:Default"] = "3600";
        });

    private static async Task<MemberActionLive> RestrictEmployeeReaderAsync(EmployeeListCard card, IServiceProvider editor,
        params string[] names)
    {
        var review = await ReviewActionPolicyAsync(card, editor);
        await SaveActionPolicyAsync(card, editor, new(review.Basis, Guid.NewGuid(), MemberActionMode.Restricted,
            names.Select(name => ObservedRule(review, name)).ToArray()));
        return ReaderLive(card, review.Basis.SnapshotDigest);
    }

    private static async Task<MemberActionTicket> AssertEmployeeReaderChoiceAsync(EmployeeListCard card, MemberActionLive live,
        string allowed, string withheld, IServiceProvider? host = null, params string[] additional)
    {
        var selected = await ReaderSelectAsync(card, live, allowed, host: host);
        Assert.Equal(MemberActionClient.Selected, selected.Client);
        var denied = await ReaderSelectAsync(card, live, withheld, host: host);
        Assert.Equal(MemberActionClient.Unavailable, denied.Client);
        Assert.Null(denied.Ticket);
        var catalog = await ReaderListAsync(card, live, host: host);
        Assert.Equal(MemberActionClient.Selected, catalog.Client);
        Assert.Equal(additional.Append(allowed).Order(StringComparer.Ordinal),
            catalog.Tools.Select(tool => tool.GetProperty("name").GetString()).Order(StringComparer.Ordinal));
        return Assert.IsType<MemberActionTicket>(selected.Ticket);
    }
}
