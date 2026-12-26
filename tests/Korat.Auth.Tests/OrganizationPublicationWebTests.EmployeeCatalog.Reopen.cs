using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task EmployeeCatalogIdleReopenRequiresItsOwnOrdinaryRegistration() =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            await using var setup = await start(true);
            await using var db = Database(setup);
            var existing = await db.AuthSessions.Select(s => s.Id).ToListAsync();
            using var owner = await SignInAsync(setup, "owner");
            var session = Assert.Single((await db.AuthSessions.Select(s => s.Id).ToListAsync()).Except(existing));
            using var reviewer = await SignInAsync(setup, "reviewer");
            using var anna = await SignInAsync(setup, "employee");
            using var boris = await SignInAsync(setup, "second-employee");
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var a = await InviteAsync(owner, space, anna);
            var b = await InviteAsync(owner, space, boris);
            var server = await AddSourceAsync(setup, space.SpaceId);
            var first = await ActivateActionPolicyAsync(setup, db, clock, anna, owner, session,
                await PublishForRenewalAsync(owner, reviewer, review, a, server.Id.Value));
            var peer = await ActivateActionPolicyAsync(setup, db, clock, boris, owner, session,
                await PublishForRenewalAsync(owner, reviewer, review, b, server.Id.Value));

            await WithInstalledConnectionAsync(first, async one =>
            {
                var firstOffers = new EmployeeCatalogOffers(one);
                var access = Assert.IsAssignableFrom<IMemberActionAccess>(one.Card.Opening.Policy);
                var live = EmployeeCatalogLiveContext(one);
                var ordinary = await access.SelectAsync(live, EmployeeCatalogRead, one.Token);
                Assert.Equal(MemberActionClient.UseServiceRoute, ordinary.Client);
                var old = Assert.IsType<MemberActionTicket>(ordinary.Ticket);
                Assert.Equal(MemberActionEnrollment.Compatible, old.Admission.Enrollment);
                Assert.Null(old.Selection);
                Assert.Null(await access.AllowReopenAsync(live, one.Token));
                await one.CloseForIdleAsync();

                var idle = live with { SessionId = null };
                var reopened = Assert.IsType<MemberActionReopen>(await access.AllowReopenAsync(idle, one.Token));
                var row = await ReadActionPolicyRecordAsync(db, first);
                Assert.Equal("serviceWide", row.Mode);
                Assert.Equal(row.Revision, reopened.Revision);
                Assert.Equal(old.Scope, reopened.Scope);
                Assert.Equal(old.Revision, reopened.Revision);
                Assert.Equal(MemberActionClient.UseServiceRoute, (await access.ListAsync(idle, one.Token)).Client);
                AssertReaderWithheld(await access.SelectAsync(idle, EmployeeCatalogRead, one.Token));
                AssertReaderWithheld(await access.SelectAsync(live, EmployeeCatalogRead, one.Token));
                AssertReaderWithheld(await access.RecheckAsync(live, EmployeeCatalogRead, old, one.Token));
                Assert.Null(await access.AllowReopenAsync(live, one.Token));

                await WithInstalledConnectionAsync(peer, async two =>
                {
                    var secondOffers = new EmployeeCatalogOffers(two);
                    var peerAccess = Assert.IsAssignableFrom<IMemberActionAccess>(two.Card.Opening.Policy);
                    Assert.Equal(one.Admission.Pin.ServerId, two.Admission.Pin.ServerId);
                    Assert.Equal(one.Admission.Pin.ClientId, two.Admission.Pin.ClientId);
                    Assert.NotEqual(one.Admission.Consumer, two.Admission.Consumer);
                    var peerLive = EmployeeCatalogLiveContext(two);
                    var current = await peerAccess.SelectAsync(peerLive, EmployeeCatalogRead, two.Token);
                    Assert.Equal(MemberActionClient.UseServiceRoute, current.Client);
                    await two.CloseForIdleAsync();
                    var peerIdle = peerLive with { SessionId = null };
                    var peerBasis = Assert.IsType<MemberActionReopen>(
                        await peerAccess.AllowReopenAsync(peerIdle, two.Token));
                    Assert.Equal(Assert.IsType<MemberActionTicket>(current.Ticket).Scope, peerBasis.Scope);

                    // A complete, independently proven receiver and synthetic connection
                    // from the same service and app do not belong to this consumer.
                    var other = idle with { Receiver = peerIdle.Receiver, ConnectionId = peerIdle.ConnectionId };
                    var wrongReceiver = idle with
                    {
                        Receiver = idle.Receiver! with { ReceiverId = peerIdle.Receiver!.ReceiverId }
                    };
                    var wrongConnection = idle with { ConnectionId = peerIdle.ConnectionId };
                    foreach (var wrong in new[] { other, wrongReceiver, wrongConnection, idle with { Receiver = null } })
                    {
                        Assert.Null(await access.AllowReopenAsync(wrong, one.Token));
                        AssertReaderWithheld(await access.SelectAsync(wrong, EmployeeCatalogRead, one.Token));
                    }

                    Assert.Equal(reopened, await access.AllowReopenAsync(idle, one.Token));
                    await one.Receiver.CloseIndexAsync(one.Token);
                    Assert.False(await one.Receiver.IsIndexedAsync(one.Token));
                    Assert.Null(await access.AllowReopenAsync(idle, one.Token));
                    AssertReaderWithheld(await access.SelectAsync(idle, EmployeeCatalogRead, one.Token));
                    Assert.Equal(peerBasis, await peerAccess.AllowReopenAsync(peerIdle, two.Token));
                    Assert.Equal(row.Revision, (await ReadActionPolicyRecordAsync(db, first)).Revision);
                    secondOffers.AssertNone();
                });
                firstOffers.AssertNone();
            });
            AssertNoClusterCalls(setup);
        }, dcr: false, memberHttpCoverage: true, configureStartup: EnrolledActionSettings);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task EmployeeCatalogIdleReopenRejectsExplicitEnrollmentAndRestrictedChoiceOnCompatibleApproval(bool enrolled) =>
        WithEmployeeListStatusAsync(seed => WithInstalledConnectionAsync(seed, async source =>
        {
            var offers = new EmployeeCatalogOffers(source);
            var access = Assert.IsAssignableFrom<IMemberActionAccess>(source.Card.Opening.Policy);
            if (enrolled) await AssertEnrolledInitialRowAsync(source.Card.Db, source.Card);
            else Assert.Equal("serviceWide", (await ReadActionPolicyRecordAsync(seed.Db, seed)).Mode);

            // Both enrollment routes lead to a real selected action while
            // the exact installed backend and confirmation are still live.
            await source.AllowAsync();
            var live = EmployeeCatalogLiveContext(source);
            var selection = await access.SelectAsync(live, EmployeeCatalogRead, source.Token);
            Assert.Equal(MemberActionClient.Selected, selection.Client);
            var ticket = Assert.IsType<MemberActionTicket>(selection.Ticket);
            Assert.NotNull(ticket.Selection);
            Assert.Equal(enrolled ? MemberActionEnrollment.Restricted : MemberActionEnrollment.Compatible,
                ticket.Admission.Enrollment);
            var row = await ReadActionPolicyRecordAsync(source.Card.Db, source.Card);
            Assert.Equal("restricted", row.Mode);

            await source.CloseForIdleAsync();
            var idle = live with { SessionId = null };
            Assert.Null(await access.AllowReopenAsync(idle, source.Token));
            AssertReaderWithheld(await access.SelectAsync(idle, EmployeeCatalogRead, source.Token));
            AssertReaderWithheld(await access.SelectAsync(live, EmployeeCatalogRead, source.Token));
            AssertReaderWithheld(await access.RecheckAsync(live, EmployeeCatalogRead, ticket, source.Token));
            AssertReaderWithheld(await access.ListAsync(idle, source.Token));
            Assert.Equal(row.Revision, (await ReadActionPolicyRecordAsync(source.Card.Db, source.Card)).Revision);
            offers.AssertNone();
        }), reviewSeconds: 3600, restrictedEnrollment: enrolled);

    private static MemberActionContext EmployeeCatalogLiveContext(InstalledConnection source) =>
        new(source.Admission.Pin, source.Admission.Consumer, source.Receiver.TransferTarget, source.Admission.ConnectionId,
            source.Admission.SessionId, source.Grain.BindMemberActionLive);
}
