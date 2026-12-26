using System.Data.Common;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static async Task<EmployeeListCard> ActivateActionPolicyAsync(WebApplication setup, KoratDbContext db,
        ReviewClock clock, Account employee, Account owner, Guid session, Guid publication, string client = ConsentClientId,
        Func<RequestRow, Task>? approve = null, Func<EmployeeListCard, Task>? beforeObservation = null)
    {
        using var browser = ConsentBrowser(setup, employee);
        using var tokenClient = CreateRenewalClient(setup);
        var request = await RequestRenewalApprovalAsync(browser, owner, employee, publication,
            offline: true, clientId: client, approve: approve);
        var tokens = await ExchangeRenewalCodeAsync(tokenClient, await ConfirmRenewalAsync(browser, request), client);
        AssertRenewalSuccess(tokens, offline: true);
        var binding = await ValidateRenewalMemberAsync(setup, tokens.Access!, request, accessOffline: true);
        var principal = await AssertMemberEntryAsync(setup, tokens.Access!, binding, owner.Id);
        async Task Withdraw() => Assert.Equal(NoContent, await ActOnRequestAsync(employee, request, "withdraw"));
        var opening = await RegisteredOwnerRecoveryOpeningAsync(setup, principal, clock, Withdraw);
        var (observer, scope, reads) = await PrepareEmployeeListScopeAsync(setup, opening, stream: true);
        if (beforeObservation is not null)
            await beforeObservation(new(owner, session, EmployeeGrantDetailPath(owner, binding), db,
                default, reads(MemberToolReading.Unavailable), Withdraw, observer, scope, clock,
                setup.Services, null, opening, setup.Services));
        var pending = await observer.BeginAsync(scope, default);
        Assert.Equal(MemberToolStatus.Pending, pending.Status);
        var current = await observer.CompleteAsync(scope, pending.Revision, ObserveDefinitions(PolicyListing), default);
        Assert.Equal(MemberToolStatus.Current, current.Status);
        var observation = await ReadToolObservationCompletionAsync(db, scope);
        var completed = Assert.IsType<DateTimeOffset>(observation.LastCompletedAt);
        // Keep issuance on or before the next database timestamp.
        // Advancing the shared clock into the future would make the
        // next grant newer than its own observation on fast hosts.
        var issued = await db.Set<MemberActivation>().AsNoTracking()
            .Where(a => a.Id == scope.Pin.ActivationId).Select(a => a.IssuedAt).SingleAsync();
        Assert.True(issued <= completed);
        if (clock.Now < completed) clock.Now = completed;
        return new(owner, session, EmployeeGrantDetailPath(owner, binding), db, completed, reads(current),
            Withdraw, observer, scope, clock, setup.Services, null, opening, setup.Services);
    }

    [Fact]
    public Task MemberActionPolicyWithdrawalPreservesAnotherEmployeeOnTheSameAppAndService() =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            await using var setup = await start(true);
            await using var db = Database(setup);
            var before = await db.AuthSessions.Select(s => s.Id).ToListAsync();
            using var owner = await SignInAsync(setup, "owner");
            var session = Assert.Single((await db.AuthSessions.Select(s => s.Id).ToListAsync()).Except(before));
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
            var pause = new BeforeActionLock(sql => sql.Contains("FROM \"AuthSession\"", StringComparison.Ordinal) &&
                sql.Contains("FOR SHARE", StringComparison.Ordinal));
            await using var editor = await start(true, observer: pause);
            var initial = await ReviewActionPolicyAsync(first, editor.Services);
            var edit = new MemberActionChange(initial.Basis, Guid.NewGuid(), MemberActionMode.Restricted,
                [ObservedRule(initial, PolicyReading)]);
            var read = await SaveActionPolicyAsync(first, editor.Services, edit);
            var separate = await ReviewActionPolicyAsync(peer, editor.Services);
            Assert.Equal(MemberActionMode.ServiceWide, separate.Mode);
            Assert.Equal(initial.Basis.Scope.Organization, separate.Basis.Scope.Organization);
            var publish = await SaveActionPolicyAsync(peer, editor.Services, new(separate.Basis, Guid.NewGuid(),
                MemberActionMode.Restricted, [ObservedRule(separate, PolicyPublishing)]));
            var selected = await ReviewActionPolicyAsync(first, setup.Services);
            Assert.Equal(read.Revision, selected.Basis.PolicyRevision);
            Assert.Equal(MemberActionClient.Unavailable, EvaluateAction(selected, PolicyPublishing).Client);
            Assert.Equal(MemberActionClient.Selected, EvaluateAction(selected, PolicyReading).Client);

            // Replace Anna's publication after both live checks, before
            // acquiring the first authority lock. Even the same assignment
            // and source cannot authorize the outstanding edit or its retry.
            var checks = NewActionPolicyReads(first);
            pause.Change = async () =>
            {
                Assert.Equal(4, checks.Calls.Count);
                var previous = selected.Basis.Scope.PublicationId;
                Assert.Equal(NoContent, await ActAsync(owner, previous, "withdraw"));
                var replacement = await PublishForRenewalAsync(owner, reviewer, review, annaAssignment, source.Id.Value);
                Assert.NotEqual(previous, replacement);
                Assert.Equal(replacement, Assert.Single((await ReadServicesAsync(anna)).Catalog).Id);
            };
            var inFlight = new MemberActionChange(selected.Basis, Guid.NewGuid(), MemberActionMode.Restricted, []);
            await AssertActionPolicyRejectionAsync(SharingFailure.Unavailable,
                () => SaveActionPolicyAsync(first, editor.Services, inFlight, checks));
            Assert.True(pause.Committed);
            Assert.Equal(read.Revision, (await ReadActionPolicyRecordAsync(db, first)).Revision);
            await AssertActionPolicyRejectionAsync(SharingFailure.Unavailable,
                () => ReviewActionPolicyAsync(first, editor.Services));
            await AssertActionPolicyRejectionAsync(SharingFailure.Unavailable,
                () => SaveActionPolicyAsync(first, editor.Services, edit));
            var remaining = await ReviewActionPolicyAsync(peer, setup.Services);
            Assert.Equal(publish.Revision, remaining.Basis.PolicyRevision);
            Assert.Equal(MemberActionClient.Selected, EvaluateAction(remaining, PolicyPublishing).Client);
            Assert.Equal(MemberActionClient.Unavailable, EvaluateAction(remaining, PolicyReading).Client);
            Assert.Equal(2, await db.Set<MemberActionDecisionReceipt>().CountAsync());
            Assert.Equal(2, (await ActionPolicyAuditsAsync(db)).Length);
            AssertNoClusterCalls(setup);
            AssertNoClusterCalls(editor);
        }, dcr: false, memberHttpCoverage: true, configureStartup: settings =>
        {
            settings["Organizations:MemberToolObservationsEnabled"] = "true";
            settings["Organizations:MemberToolReviewMaxAgeSeconds:Default"] = "3600";
        });

    [Fact]
    public Task MemberActionPolicyIsBoundToOneOrganizationAppAndGrantAcrossRestart() =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            await using var setup = await start(true);
            await using var db = Database(setup);
            const string secondClient = "synthetic-action-editor";
            await RegisterConsentClientAsync(setup, secondClient);
            using var reviewer = await SignInAsync(setup, "reviewer");
            using var employee = await SignInAsync(setup, "employee");
            var known = await db.AuthSessions.Select(s => s.Id).ToListAsync();
            using var north = await SignInAsync(setup, "owner");
            var northSession = Assert.Single((await db.AuthSessions.Select(s => s.Id).ToListAsync()).Except(known));
            known.Add(northSession);
            using var south = await SignInAsync(setup, "other-owner");
            var southSession = Assert.Single((await db.AuthSessions.Select(s => s.Id).ToListAsync()).Except(known));

            Task<EmployeeListCard> Activate(Account owner, Guid session, Guid publication, string client = ConsentClientId) =>
                ActivateActionPolicyAsync(setup, db, clock, employee, owner, session, publication, client);

            var service = await PrepareEmployeeGrantPublicationAsync(setup, north, reviewer, employee,
                await EnableAsync(north, "North"));
            var first = await Activate(north, northSession, service);
            var second = await Activate(north, northSession, service, secondClient);
            var other = await Activate(south, southSession, await PrepareEmployeeGrantPublicationAsync(
                setup, south, reviewer, employee, await EnableAsync(south, "South")));
            Assert.Equal(first.Scope.Pin.ServerId, second.Scope.Pin.ServerId);
            Assert.NotEqual(first.Scope.Pin.ClientId, second.Scope.Pin.ClientId);
            Assert.Equal(first.Scope.Pin.ClientId, other.Scope.Pin.ClientId);
            Assert.Equal(first.Scope.Pin.AccountId, other.Scope.Pin.AccountId);

            MemberActionChange edit;
            MemberActionSaved saved, neighbor;
            MemberActionReview untouched;
            await using (var editor = await start(true))
            {
                var initial = await ReviewActionPolicyAsync(first, editor.Services);
                untouched = await ReviewActionPolicyAsync(second, editor.Services);
                var separate = await ReviewActionPolicyAsync(other, editor.Services);
                Assert.NotEqual(initial.Basis.Scope.Organization, separate.Basis.Scope.Organization);
                edit = new(initial.Basis, Guid.NewGuid(), MemberActionMode.Restricted,
                    [ObservedRule(initial, PolicyReading)]);
                saved = await SaveActionPolicyAsync(first, editor.Services, edit);
                await AssertActionPolicyRejectionAsync(SharingFailure.Unavailable,
                    () => SaveActionPolicyAsync(other, editor.Services, edit));
                await AssertActionPolicyRejectionAsync(SharingFailure.Conflict, () =>
                    SaveActionPolicyAsync(second, editor.Services, new(untouched.Basis, edit.OperationId,
                        MemberActionMode.Restricted, [])));
                // The same operation ID in another organization is independent.
                neighbor = await SaveActionPolicyAsync(other, editor.Services, new(separate.Basis, edit.OperationId,
                    MemberActionMode.Restricted, [ObservedRule(separate, PolicyPublishing)]));
                Assert.NotEqual(saved.Revision, neighbor.Revision);
            }

            await using var restarted = await start(true);
            var host = restarted.Services;
            await using var witness = await OpenActionPolicyDatabaseAsync(host);
            var restored = await ReviewActionPolicyAsync(first, host);
            Assert.Equal(saved.Revision, restored.Basis.PolicyRevision);
            Assert.Equal(MemberActionClient.Selected, EvaluateAction(restored, PolicyReading).Client);
            Assert.Equal(MemberActionClient.Unavailable, EvaluateAction(restored, PolicyPublishing).Client);
            await first.Withdraw();
            var replacement = await Activate(north, northSession, service);
            Assert.Equal(first.Scope.Pin.ClientId, replacement.Scope.Pin.ClientId);
            Assert.Equal(first.Scope.Pin.ServerId, replacement.Scope.Pin.ServerId);
            Assert.NotEqual(first.Scope.Pin.GrantId, replacement.Scope.Pin.GrantId);
            Assert.NotEqual(first.Scope.Pin.ActivationId, replacement.Scope.Pin.ActivationId);
            var fresh = await ReviewActionPolicyAsync(replacement, host);
            Assert.Equal(MemberActionMode.ServiceWide, fresh.Mode);
            Assert.NotEqual(saved.Revision, fresh.Basis.PolicyRevision);
            Assert.NotEqual(edit.Expected.PolicyRevision, fresh.Basis.PolicyRevision);
            await AssertActionPolicyRejectionAsync(SharingFailure.Unavailable, () => SaveActionPolicyAsync(first, host, edit));
            var reapplied = await SaveActionPolicyAsync(replacement, host, new(fresh.Basis, Guid.NewGuid(),
                MemberActionMode.Restricted, [ObservedRule(fresh, PolicyReading)]));
            Assert.NotEqual(saved.Revision, reapplied.Revision);
            var unaffected = await ReviewActionPolicyAsync(second, host);
            Assert.Equal(MemberActionMode.ServiceWide, unaffected.Mode);
            Assert.Equal(untouched.Basis, unaffected.Basis);
            var independent = await ReviewActionPolicyAsync(other, host);
            Assert.Equal(neighbor.Revision, independent.Basis.PolicyRevision);
            Assert.Equal(MemberActionClient.Unavailable, EvaluateAction(independent, PolicyReading).Client);
            Assert.Equal(MemberActionClient.Selected, EvaluateAction(independent, PolicyPublishing).Client);
            var receipts = await witness.Set<MemberActionDecisionReceipt>().AsNoTracking().ToListAsync();
            Assert.Equal(3, receipts.Count);
            Assert.Equal(2, receipts.Where(r => r.OperationId == edit.OperationId).Select(r => r.OrganizationId).Distinct().Count());
            var audits = await ActionPolicyAuditsAsync(witness);
            Assert.Equal(3, audits.Length);
            Assert.Equal(new[] { first.Owner.Id, other.Owner.Id, replacement.Owner.Id },
                audits.Select(a => Guid.Parse(a.ActorId!)));
            AssertNoClusterCalls(setup);
            AssertNoClusterCalls(restarted);
        }, dcr: false, memberHttpCoverage: true, configureStartup: settings =>
        {
            settings["Organizations:MemberToolObservationsEnabled"] = "true";
            settings["Organizations:MemberToolReviewMaxAgeSeconds:Default"] = "3600";
        });

    [Fact]
    public async Task MemberActionPolicyDetectsAReadStartingDuringSave()
    {
        // Both markers start absent. Insert one on another connection after
        // the edit transaction has read authority but before it pins the parent.
        foreach (var gap in new[] { false, true })
        {
            var pause = new BeforeActionLock(sql =>
                sql.Contains("""FROM "MemberActivations" WHERE""", StringComparison.Ordinal) &&
                sql.Contains("FOR UPDATE", StringComparison.Ordinal));
            await WithEmployeeListStatusAsync(async card =>
            {
                var review = await ReviewActionPolicyAsync(card, card.ReaderServices);
                var edit = new MemberActionChange(review.Basis, Guid.NewGuid(), MemberActionMode.Restricted,
                    [ObservedRule(review, PolicyReading)]);
                await using var other = await OpenActionPolicyDatabaseAsync(card.ReaderServices);
                var original = await ReadActionPolicyRecordAsync(other, card);
                var key = card.Reads.Key;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                pause.Change = async () =>
                {
                    if (gap)
                        other.Add(new MemberToolStreamGap { SessionId = key.SessionId, StreamId = key.StreamId });
                    else
                        other.Add(new MemberToolReadHead { ActivationId = key.Pin.ActivationId,
                            GrantId = key.Pin.GrantId, Revision = Guid.NewGuid() });
                    Assert.Equal(1, await other.SaveChangesAsync(timeout.Token));
                };
                await AssertActionPolicyRejectionAsync(SharingFailure.Unavailable,
                    () => SaveActionPolicyAsync(card, card.WriterServices, edit, ct: timeout.Token));
                Assert.True(pause.Committed);
                Assert.Equivalent(original, await ReadActionPolicyRecordAsync(other, card), strict: true);
                Assert.False(await other.Set<MemberActionDecisionReceipt>().AnyAsync());
                Assert.Empty(await ActionPolicyAuditsAsync(other));
            }, initial: PolicyListing, reviewSeconds: 3600, writerInterceptor: pause);
        }
    }

    private sealed class BeforeActionLock(Func<string, bool> matches) : DbCommandInterceptor
    {
        internal Func<Task>? Change { get; set; }
        internal bool Committed { get; private set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Change is { } change && command.Transaction is not null && matches(command.CommandText))
            {
                Change = null;
                await change();
                Committed = true;
            }
            return result;
        }
    }
}
