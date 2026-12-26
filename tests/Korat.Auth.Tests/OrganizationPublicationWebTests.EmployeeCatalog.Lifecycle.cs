using System.Text.Json.Nodes;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Mcp;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task EmployeeCatalogSelectionCannotSurviveAChangedDecisionDuringWorkerWait(bool attributed) =>
        WithRestrictedEmployeeCatalogAsync(async source =>
        {
            var offers = new EmployeeCatalogOffers(source);
            await source.AllowAsync();
            var card = source.Card;
            var before = await ReviewActionPolicyAsync(card, card.WriterServices, ct: source.Token);
            var clear = new MemberActionChange(before.Basis, Guid.NewGuid(), MemberActionMode.Restricted, []);
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            source.BeforeStampReturn = ct => { reached.TrySetResult(); return release.Task.WaitAsync(ct); };
            var pending = EmployeeCatalogDispatchAsync(source, EmployeeCatalogRead, attributed);
            try
            {
                Assert.Same(reached.Task, await Task.WhenAny(reached.Task, pending).WaitAsync(source.Token));
                source.BeforeStampReturn = null;
                var saved = await SaveActionPolicyAsync(card, card.WriterServices, clear, ct: source.Token);
                Assert.NotEqual(before.Basis.PolicyRevision, saved.Revision);
                Assert.Equal(saved.Revision, (await ReadActionPolicyRecordAsync(card.Db, card)).Revision);
                Assert.False(pending.IsCompleted);
            }
            finally { release.TrySetResult(); }
            AssertEmployeeCatalogPendingUnknown(await pending.WaitAsync(source.Token), attributed);
            Assert.Empty(await EmployeeCatalogListAsync(source));
            await AssertEmployeeCatalogUnknownAsync(source, EmployeeCatalogRead);
            await source.AllowAsync();
            await AssertEmployeeCatalogSelectedAsync(source, EmployeeCatalogRead);
            offers.AssertNone();
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task EmployeeCatalogSelectionCannotSurviveLostConfirmationDuringWait(bool attributed, bool list) =>
        WithRestrictedEmployeeCatalogAsync(async source =>
        {
            var offers = new EmployeeCatalogOffers(source);
            await source.AllowAsync();
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            source.BeforeStampReturn = ct => { reached.TrySetResult(); return release.Task.WaitAsync(ct); };
            if (list)
            {
                var pending = EmployeeCatalogListEnvelopeAsync(source);
                try
                {
                    Assert.Same(reached.Task, await Task.WhenAny(reached.Task, pending).WaitAsync(source.Token));
                    source.Card.Scope.Forget(source.Card.Reads.Key.Revision);
                    source.BeforeStampReturn = null;
                    Assert.False(pending.IsCompleted);
                }
                finally { release.TrySetResult(); }
                AssertEmployeeCatalogError(await pending, 11, -32000, "Server unavailable.");
            }
            else
            {
                var pending = EmployeeCatalogDispatchAsync(source, EmployeeCatalogRead, attributed);
                try
                {
                    Assert.Same(reached.Task, await Task.WhenAny(reached.Task, pending).WaitAsync(source.Token));
                    source.Card.Scope.Forget(source.Card.Reads.Key.Revision);
                    source.BeforeStampReturn = null;
                    Assert.False(pending.IsCompleted);
                }
                finally { release.TrySetResult(); }
                AssertEmployeeCatalogPendingUnknown(await pending.WaitAsync(source.Token), attributed);
            }

            await AssertEmployeeCatalogUnavailableAsync(source);
            await AssertEmployeeCatalogUnknownAsync(source, EmployeeCatalogRead);
            offers.AssertNone();
        });

    [Fact]
    public Task EmployeeCatalogWorkerChangePrecedesAggregatorNotification() =>
        WithRestrictedEmployeeCatalogAsync(async source =>
        {
            var offers = new EmployeeCatalogOffers(source);
            await source.AllowAsync();
            await AssertEmployeeCatalogSelectedAsync(source, EmployeeCatalogRead);
            var original = Assert.IsType<MemberActionTicket>((await source.SelectAsync()).Ticket);
            var live = source.Live;
            var key = source.Card.Reads.Key;
            var deliver = await source.HoldNotificationAsync();
            Assert.Equal(original.Witness, live.ReadLocal(key));

            // The worker already retired its stamp, while the aggregator
            // still sees the installed witness and has received no notification.
            await AssertEmployeeCatalogUnavailableAsync(source);
            await AssertEmployeeCatalogUnknownAsync(source, EmployeeCatalogRead);
            await deliver();
            await source.RefreshAsync();
            await source.AllowAsync();
            await AssertEmployeeCatalogSelectedAsync(source, EmployeeCatalogRead);
            offers.AssertNone();
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task EmployeeCatalogChangedDefinitionOrRenameMustBeApprovedAgain(bool rename) =>
        WithRestrictedEmployeeCatalogAsync(async source =>
        {
            var offers = new EmployeeCatalogOffers(source);
            await source.AllowAsync();
            await AssertEmployeeCatalogSelectedAsync(source, EmployeeCatalogRead);
            var first = Assert.IsType<MemberActionTicket>((await source.SelectAsync()).Ticket);
            var input = JsonNode.Parse(InstalledListing())!;
            const string newName = "get_release_guide";
            const string newDescription = "Updated synthetic guide";
            var tool = input["tools"]![0]!;
            var current = rename ? newName : EmployeeCatalogRead;
            if (rename) tool["name"] = newName;
            else tool["description"] = newDescription;
            source.Listing = _ => input.ToJsonString();
            await source.NotifyAsync();
            await source.RefreshAsync();

            Assert.Empty(await EmployeeCatalogListAsync(source));
            await AssertEmployeeCatalogUnknownAsync(source, EmployeeCatalogRead);
            await AssertEmployeeCatalogUnknownAsync(source, current);
            await AssertEmployeeCatalogUnknownAsync(source, InstalledHidden);
            await SaveEmployeeCatalogChoicesAsync(source, current);
            await AssertEmployeeCatalogSelectedAsync(source, current);
            var replacement = Assert.IsType<MemberActionTicket>((await source.SelectAsync(current)).Ticket);
            Assert.NotEqual(first.Witness!.SnapshotDigest, replacement.Witness!.SnapshotDigest);
            Assert.NotEqual(first.Selection!.Generation, replacement.Selection!.Generation);
            var visible = Assert.Single(await EmployeeCatalogListAsync(source))!;
            Assert.Equal(EmployeeCatalogPublicName(current), visible["name"]!.GetValue<string>());
            if (rename) await AssertEmployeeCatalogUnknownAsync(source, EmployeeCatalogRead);
            else Assert.EndsWith(newDescription, visible["description"]!.GetValue<string>(), StringComparison.Ordinal);
            offers.AssertNone();
        });

    [Fact]
    public Task EmployeeCatalogReconnectUsesFreshConfirmationForTheSameGrant() =>
        WithRestrictedEmployeeCatalogAsync(async first =>
        {
            var firstOffers = new EmployeeCatalogOffers(first);
            await first.AllowAsync();
            await AssertEmployeeCatalogSelectedAsync(first, EmployeeCatalogRead);
            var old = Assert.IsType<MemberActionTicket>((await first.SelectAsync()).Ticket);
            await WithInstalledConnectionAsync(first.Card, async second =>
            {
                var secondOffers = new EmployeeCatalogOffers(second);
                Assert.Equal(first.Admission.Pin, second.Admission.Pin);
                Assert.NotEqual(first.Admission.ReceiverId, second.Admission.ReceiverId);
                Assert.NotEqual(first.Admission.SessionId, second.Admission.SessionId);
                await AssertEmployeeCatalogUnavailableAsync(first);
                await AssertEmployeeCatalogUnknownAsync(first, EmployeeCatalogRead);
                // A new source may preserve or regenerate the definition generation,
                // but the previous session's ticket cannot authorize it.
                AssertReaderWithheld(await second.RecheckAsync(old));
                await second.AllowAsync();
                var fresh = Assert.IsType<MemberActionTicket>((await second.SelectAsync()).Ticket);
                Assert.NotEqual(old.Admission.SessionId, fresh.Admission.SessionId);
                await AssertEmployeeCatalogSelectedAsync(second, EmployeeCatalogRead);
                Assert.Equal(EmployeeCatalogPublicName(EmployeeCatalogRead),
                    Assert.Single(await EmployeeCatalogListAsync(second))!["name"]!.GetValue<string>());
                await AssertEmployeeCatalogUnavailableAsync(first);
                await AssertEmployeeCatalogUnknownAsync(first, EmployeeCatalogRead);
                secondOffers.AssertNone();
            });
            firstOffers.AssertNone();
        });

    [Fact]
    public Task EmployeeCatalogWithdrawalAndReapprovalPreserveIndependentColleagueAndOrganization() =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            await using var setup = await start(true);
            await using var db = Database(setup);
            var known = await db.AuthSessions.Select(s => s.Id).ToListAsync();
            using var north = await SignInAsync(setup, "owner");
            var northSession = Assert.Single((await db.AuthSessions.Select(s => s.Id).ToListAsync()).Except(known));
            using var reviewer = await SignInAsync(setup, "reviewer");
            using var anna = await SignInAsync(setup, "employee");
            using var boris = await SignInAsync(setup, "second-employee");
            var sessions = await db.AuthSessions.Select(s => s.Id).ToListAsync();
            using var south = await SignInAsync(setup, "other-owner");
            var southSession = Assert.Single((await db.AuthSessions.Select(s => s.Id).ToListAsync()).Except(sessions));

            var space = await EnableAsync(north, "North");
            var review = await InviteAsync(north, space, reviewer);
            var a = await InviteAsync(north, space, anna);
            var b = await InviteAsync(north, space, boris);
            var server = await AddSourceAsync(setup, space.SpaceId);
            var annaPublication = await PublishForRenewalAsync(north, reviewer, review, a, server.Id.Value);
            var borisPublication = await PublishForRenewalAsync(north, reviewer, review, b, server.Id.Value);
            Task<EmployeeListCard> ActivateAnna() => ActivateActionPolicyAsync(setup, db, clock, anna, north,
                northSession, annaPublication, approve: request => ApproveEnrolledActionRequestAsync(setup.Services, north, request));

            var first = await ActivateAnna();
            var peer = await ActivateActionPolicyAsync(setup, db, clock, boris, north, northSession, borisPublication,
                approve: request => ApproveEnrolledActionRequestAsync(setup.Services, north, request));
            var other = await ActivateActionPolicyAsync(setup, db, clock, anna, south, southSession,
                await PrepareEmployeeGrantPublicationAsync(setup, south, reviewer, anna, await EnableAsync(south, "South")),
                approve: request => ApproveEnrolledActionRequestAsync(setup.Services, south, request));

            await WithInstalledConnectionAsync(first, async one =>
            {
                var oneOffers = new EmployeeCatalogOffers(one);
                await one.AllowAsync();
                await AssertEmployeeCatalogSelectedAsync(one, EmployeeCatalogRead);
                await WithInstalledConnectionAsync(peer, async two =>
                {
                    var twoOffers = new EmployeeCatalogOffers(two);
                    Assert.Equal(one.Admission.Pin.ServerId, two.Admission.Pin.ServerId);
                    Assert.Equal(one.Admission.Pin.ClientId, two.Admission.Pin.ClientId);
                    Assert.NotEqual(one.Admission.Consumer, two.Admission.Consumer);
                    await SaveEmployeeCatalogChoicesAsync(two, InstalledHidden);
                    await WithInstalledConnectionAsync(other, async three =>
                    {
                        var threeOffers = new EmployeeCatalogOffers(three);
                        Assert.Equal(one.Admission.Pin.AccountId, three.Admission.Pin.AccountId);
                        Assert.NotEqual(one.Admission.Pin.SpaceId, three.Admission.Pin.SpaceId);
                        await three.AllowAsync();

                        await AssertIndependentChoices();
                        var peerRow = await ReadActionPolicyRecordAsync(db, peer);
                        var otherRow = await ReadActionPolicyRecordAsync(db, other);

                        await first.Withdraw();
                        await AssertEmployeeCatalogUnavailableAsync(one);
                        var denied = await EmployeeCatalogDispatchAsync(one, EmployeeCatalogRead, attributed: true);
                        AssertEmployeeCatalogError(JsonNode.Parse(denied.Response!)!, 7, -32000, "Server unavailable.");
                        Assert.Equal(SpaceMcpToolCallReason.GrantUnavailable, denied.Reason);
                        Assert.Null(denied.ServerId);
                        Assert.Null(denied.ToolId);
                        var legacy = await EmployeeCatalogDispatchAsync(one, EmployeeCatalogRead, attributed: false);
                        Assert.Equal(denied.Response, legacy.Response);
                        // The silent renewal of the original HTTP notification worker
                        // must retire its transport and persist the exact terminal receipt.
                        await one.ExpectWorkerClosedAsync();
                        await AssertIndependentChoices();

                        var replacement = await ActivateAnna();
                        Assert.NotEqual(first.Scope.Pin.ActivationId, replacement.Scope.Pin.ActivationId);
                        Assert.NotEqual(first.Scope.Pin.GrantId, replacement.Scope.Pin.GrantId);
                        Assert.Equal(first.Scope.Consumer, replacement.Scope.Consumer);

                        await WithInstalledConnectionAsync(replacement, async fresh =>
                        {
                            var freshOffers = new EmployeeCatalogOffers(fresh);
                            await AssertEnrolledInitialRowAsync(db, replacement);
                            Assert.Empty(await EmployeeCatalogListAsync(fresh));
                            await AssertEmployeeCatalogUnknownAsync(fresh, EmployeeCatalogRead);
                            await fresh.AllowAsync();
                            await AssertEmployeeCatalogSelectedAsync(fresh, EmployeeCatalogRead);
                            await AssertEmployeeCatalogUnavailableAsync(one);
                            freshOffers.AssertNone();
                        });
                        await AssertIndependentChoices();
                        Assert.Equivalent(peerRow, await ReadActionPolicyRecordAsync(db, peer), strict: true);
                        Assert.Equivalent(otherRow, await ReadActionPolicyRecordAsync(db, other), strict: true);
                        threeOffers.AssertNone();

                        async Task AssertIndependentChoices()
                        {
                            Assert.Equal(EmployeeCatalogPublicName(InstalledHidden),
                                Assert.Single(await EmployeeCatalogListAsync(two))!["name"]!.GetValue<string>());
                            await AssertEmployeeCatalogSelectedAsync(two, InstalledHidden);
                            await AssertEmployeeCatalogUnknownAsync(two, EmployeeCatalogRead);
                            Assert.Equal(EmployeeCatalogPublicName(EmployeeCatalogRead),
                                Assert.Single(await EmployeeCatalogListAsync(three))!["name"]!.GetValue<string>());
                            await AssertEmployeeCatalogSelectedAsync(three, EmployeeCatalogRead);
                            await AssertEmployeeCatalogUnknownAsync(three, InstalledHidden);
                        }
                    });
                    twoOffers.AssertNone();
                });
                oneOffers.AssertNone();
            });
            AssertNoClusterCalls(setup);
        }, dcr: false, memberHttpCoverage: true, configureStartup: EnrolledActionSettings);

    [Fact]
    public Task EmployeeCatalogTwoApplicationsForOneEmployeeKeepIndependentChoices() =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            await using var setup = await start(true);
            await using var db = Database(setup);
            const string secondClient = "synthetic-catalog-editor";
            await RegisterConsentClientAsync(setup, secondClient);
            var known = await db.AuthSessions.Select(s => s.Id).ToListAsync();
            using var owner = await SignInAsync(setup, "owner");
            var session = Assert.Single((await db.AuthSessions.Select(s => s.Id).ToListAsync()).Except(known));
            using var reviewer = await SignInAsync(setup, "reviewer");
            using var anna = await SignInAsync(setup, "employee");
            var publication = await PrepareEmployeeGrantPublicationAsync(setup, owner, reviewer, anna,
                await EnableAsync(owner));
            var first = await ActivateActionPolicyAsync(setup, db, clock, anna, owner, session, publication,
                approve: request => ApproveEnrolledActionRequestAsync(setup.Services, owner, request));
            var second = await ActivateActionPolicyAsync(setup, db, clock, anna, owner, session, publication, secondClient,
                approve: request => ApproveEnrolledActionRequestAsync(setup.Services, owner, request));

            await WithInstalledConnectionAsync(first, async one =>
            {
                var firstOffers = new EmployeeCatalogOffers(one);
                await WithInstalledConnectionAsync(second, async two =>
                {
                    var secondOffers = new EmployeeCatalogOffers(two);
                    Assert.Equal(one.Admission.Pin.AccountId, two.Admission.Pin.AccountId);
                    Assert.Equal(one.Admission.Pin.SpaceId, two.Admission.Pin.SpaceId);
                    Assert.Equal(one.Admission.Pin.ServerId, two.Admission.Pin.ServerId);
                    Assert.Equal(ConsentClientId, one.Admission.Pin.ClientId);
                    Assert.Equal(secondClient, two.Admission.Pin.ClientId);
                    Assert.NotEqual(one.Admission.Pin.ApplicationId, two.Admission.Pin.ApplicationId);
                    Assert.NotEqual(one.Admission.Pin.GrantId, two.Admission.Pin.GrantId);
                    Assert.NotEqual(one.Admission.Pin.ActivationId, two.Admission.Pin.ActivationId);
                    Assert.NotEqual(one.Admission.Consumer, two.Admission.Consumer);

                    var firstInitial = await AssertEnrolledInitialRowAsync(db, first);
                    var secondInitial = await AssertEnrolledInitialRowAsync(db, second);
                    Assert.Empty(await EmployeeCatalogListAsync(one));
                    Assert.Empty(await EmployeeCatalogListAsync(two));
                    await AssertEmployeeCatalogUnknownAsync(one, EmployeeCatalogRead);
                    await AssertEmployeeCatalogUnknownAsync(two, EmployeeCatalogRead);

                    await one.AllowAsync();
                    var firstChoice = await ReadActionPolicyRecordAsync(db, first);
                    Assert.NotEqual(firstInitial.Revision, firstChoice.Revision);
                    var definition = Assert.Single(await EmployeeCatalogListAsync(one))!;
                    Assert.Equal(EmployeeCatalogPublicName(EmployeeCatalogRead), definition["name"]!.GetValue<string>());
                    await AssertEmployeeCatalogSelectedAsync(one, EmployeeCatalogRead);
                    await AssertEmployeeCatalogUnknownAsync(one, InstalledHidden);
                    Assert.Empty(await EmployeeCatalogListAsync(two));
                    Assert.Equal(await AssertEmployeeCatalogUnknownAsync(two, EmployeeCatalogAbsent),
                        await AssertEmployeeCatalogUnknownAsync(two, EmployeeCatalogRead));
                    Assert.Equivalent(secondInitial, await ReadActionPolicyRecordAsync(db, second), strict: true);

                    await first.Withdraw();
                    await AssertEmployeeCatalogUnavailableAsync(one);
                    var denied = await EmployeeCatalogDispatchAsync(one, EmployeeCatalogRead, attributed: true);
                    AssertEmployeeCatalogError(JsonNode.Parse(denied.Response!)!, 7, -32000, "Server unavailable.");
                    Assert.Equal(SpaceMcpToolCallReason.GrantUnavailable, denied.Reason);
                    Assert.Null(denied.ServerId);
                    Assert.Null(denied.ToolId);
                    Assert.Equal(denied.Response,
                        (await EmployeeCatalogDispatchAsync(one, EmployeeCatalogRead, attributed: false)).Response);
                    await one.ExpectWorkerClosedAsync();

                    Assert.Empty(await EmployeeCatalogListAsync(two));
                    await AssertEmployeeCatalogUnknownAsync(two, EmployeeCatalogRead);
                    Assert.Equivalent(secondInitial, await ReadActionPolicyRecordAsync(db, second), strict: true);
                    await two.AllowAsync();
                    Assert.True(JsonNode.DeepEquals(definition, Assert.Single(await EmployeeCatalogListAsync(two))));
                    await AssertEmployeeCatalogSelectedAsync(two, EmployeeCatalogRead);
                    await AssertEmployeeCatalogUnknownAsync(two, InstalledHidden);
                    Assert.NotEqual(secondInitial.Revision, (await ReadActionPolicyRecordAsync(db, second)).Revision);
                    Assert.Equivalent(firstChoice, await ReadActionPolicyRecordAsync(db, first), strict: true);
                    // Permission in another application cannot revive the original revoked session.
                    await AssertEmployeeCatalogUnavailableAsync(one);
                    Assert.Equal(denied, await EmployeeCatalogDispatchAsync(one, EmployeeCatalogRead, attributed: true));
                    Assert.Equal(denied.Response,
                        (await EmployeeCatalogDispatchAsync(one, EmployeeCatalogRead, attributed: false)).Response);
                    secondOffers.AssertNone();
                });
                firstOffers.AssertNone();
            });
            AssertNoClusterCalls(setup);
        }, dcr: false, memberHttpCoverage: true, configureStartup: EnrolledActionSettings);

    private static async Task SaveEmployeeCatalogChoicesAsync(InstalledConnection source, string name)
    {
        var card = source.Card;
        var review = await ReviewActionPolicyAsync(card, card.WriterServices, ct: source.Token);
        await SaveActionPolicyAsync(card, card.WriterServices, new(review.Basis, Guid.NewGuid(),
            MemberActionMode.Restricted, [ObservedRule(review, name)]), ct: source.Token);
    }

    private static async Task<SpaceMcpToolCallResult> EmployeeCatalogDispatchAsync(InstalledConnection source, string name,
        bool attributed)
    {
        var request = EmployeeCatalogCallRequest(name);
        return attributed
            ? await source.Grain.DispatchToolCallAsync(request).WaitAsync(source.Token)
            : new(await source.Grain.DispatchAsync(request).WaitAsync(source.Token), default);
    }

    private static void AssertEmployeeCatalogPendingUnknown(SpaceMcpToolCallResult result, bool attributed)
    {
        AssertEmployeeCatalogError(JsonNode.Parse(result.Response!)!, 7, -32601, "unknown tool");
        if (attributed) Assert.Equal(SpaceMcpToolCallReason.UnresolvedTool, result.Reason);
        Assert.Null(result.ServerId);
        Assert.Null(result.ToolId);
    }
}
