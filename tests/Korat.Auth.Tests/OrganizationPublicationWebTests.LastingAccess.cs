using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.EntityFrameworkCore.Models;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static readonly TimeSpan Month = TimeSpan.FromDays(30);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ConfirmedAccessOutlivesItsRequestButALateConfirmationIsRefused(bool inTime) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var deadline = (await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync()).ExpiresAt;
            clock.Now = inTime ? deadline.AddTicks(-10) : deadline; // PostgreSQL stores microseconds.
            member = member with { ProofExpiresAt = clock.Now.AddMinutes(10) };
            command = command with { Consent = FreshActivationConsent(consent, clock) };
            if (!inTime)
            {
                var late = await Assert.ThrowsAsync<SharingRejected>(() => CommitActivationAsync(first, member, command));
                Assert.Equal(SharingFailure.Conflict, late.Reason);
                Assert.False(await db.Set<MemberActivation>().AnyAsync());
                await NoCredentialsAsync(db);
                return;
            }

            await CommitActivationAsync(first, member, command);
            var (key, issued, _) = await ReadLiveBindingKeyAsync(db, command);
            Assert.Equal(MemberActivation.UntilRevoked, issued.ExpiresAt);
            foreach (var later in new[] { deadline, deadline.AddTicks(10), deadline + Month })
            {
                clock.Now = later;
                Assert.Equal(0, await service.RetireExpiredActivationsAsync(new(), 64));
                Assert.Equal(MemberActivation.UntilRevoked,
                    Assert.IsType<LiveMemberBinding>(await ResolveLiveBindingForTestAsync(second, key)).ExpiresAt);
            }
        });

    [Theory]
    [InlineData("owner")]
    [InlineData("employee")]
    public Task AccessUsedForAMonthEndsOnlyForThePersonWhoseApprovalIsRevoked(string by) =>
        WithRenewalHostsAsync(async (first, second, clock) =>
        {
            using var client = CreateRenewalClient(second);
            var (anna, boris, south) = await ConnectThreeEmployeesAsync(first, client);
            for (var step = 0; step < 3; step++)
            {
                clock.Now += Month / 3;
                foreach (var person in new[] { anna, boris, south }) await person.RenewAsync(first, client);
            }

            await using var db = Database(first);
            var (owner, employee) = (await SignInAsync(first, "owner"), await SignInAsync(first, anna.Name));
            using (owner.Client)
            using (employee.Client)
            {
                var received = (await ReadRequestsAsync(owner)).Received;
                Assert.Equal(2, received.Length);
                Assert.All(received, row => Assert.Equal(("approved", (bool?)true), (row.Status, row.AccessUntilRevoked)));
                await AssertRevocationOfferAsync(owner, "received", anna.Approval.Id, true);
                var row = Assert.Single((await ReadRequestsAsync(employee)).Sent);
                Assert.Equal((anna.Approval.Id, "approved", (bool?)true), (row.Id, row.Status, row.AccessUntilRevoked));
                Assert.True(row.ExpiresAt < clock.Now);

                Assert.Equal(NoContent, by == "owner"
                    ? await ActOnRequestAsync(owner, Assert.Single(received, r => r.Id == row.Id), "revoke")
                    : await ActOnRequestAsync(employee, row, "withdraw"));
                var closed = Assert.Single((await ReadRequestsAsync(employee)).Sent);
                Assert.Equal(("withdrawn", (bool?)null), (closed.Status, closed.AccessUntilRevoked));
            }

            Assert.Equal(clock.Now, (await db.Set<MemberServiceRequest>().AsNoTracking()
                .SingleAsync(r => r.Id == anna.Approval.Id)).WithdrawnAt!.Value, TimeSpan.FromMilliseconds(1));
            AssertRenewalDenied(await RotateRenewalAsync(client, anna.Tokens.Refresh!));
            Assert.Null(await ResolveLiveBindingForTestAsync(second.Services, anna.Binding.Key));
            await AssertRenewalGrantStatusAsync(second, anna.Binding.Key.ActivationId, GrantStatus.Revoked);
            await boris.RenewAsync(first, client);
            await south.RenewAsync(first, client);
        });

    [Fact]
    public Task AccessSurvivesAMonthWithoutUseButTheAppNeedsANewApproval() =>
        WithRenewalHostsAsync(async (first, second, clock) =>
        {
            using var client = CreateRenewalClient(second);
            var (anna, _, _) = await ConnectThreeEmployeesAsync(first, client);
            clock.Now += Month;
            AssertRenewalDenied(await RotateRenewalAsync(client, anna.Tokens.Refresh!));
            await using (var scope = first.Services.CreateAsyncScope())
                Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<OrganizationPublications>()
                    .RetireExpiredActivationsAsync(new(), 64));
            Assert.Equal(anna.Binding, await ResolveLiveBindingForTestAsync(second.Services, anna.Binding.Key));

            using var owner = await SignInAsync(first, "owner");
            using var employee = await SignInAsync(first, anna.Name);
            using var browser = ConsentBrowser(first, employee);
            var used = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            var page = await ReadReturnPageAsync(browser, BeginRenewalAuthorization(AdmissionResource, offline: true).Url);
            AssertReturnRow(page, used with { Status = "consumed" }, "This approval has already been used.");
            Assert.DoesNotContain("member_activate", page);
            Assert.DoesNotContain("member_request", page);

            Assert.Equal(NoContent, await ActOnRequestAsync(employee, used, "withdraw"));
            var again = await RequestRenewalApprovalAsync(browser, owner, employee, used.PublicationId, offline: true);
            Assert.NotEqual(used.Id, again.Id);
            Assert.Null(again.AccessUntilRevoked);
            var tokens = await ExchangeRenewalCodeAsync(client, await ConfirmRenewalAsync(browser, again));
            AssertRenewalSuccess(tokens, offline: true);
            var binding = await ValidateRenewalMemberAsync(first, tokens.Access!, again, accessOffline: true);
            Assert.NotEqual(anna.Binding.Key.ActivationId, binding.Key.ActivationId);
            Assert.Null(await ResolveLiveBindingForTestAsync(second.Services, anna.Binding.Key));
        });

    [Theory]
    [InlineData("publication withdrawn")]
    [InlineData("service changed")]
    [InlineData("assignment closed")]
    [InlineData("member paused")]
    [InlineData("registration changed")]
    public Task AccessUntilRevokedStillEndsWithWhatItWasApprovedFor(string change) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            await CommitActivationAsync(first, member, command);
            var (key, _, request) = await ReadLiveBindingKeyAsync(db, command);
            clock.Now += Month;
            Assert.NotNull(await ResolveLiveBindingForTestAsync(second, key));
            owner = await ReturnAfterAsync(db, owner, clock);
            await using var scope = second.CreateAsyncScope();
            var sharing = scope.ServiceProvider.GetRequiredService<EfOrganizationSharing>();
            switch (change)
            {
                case "publication withdrawn":
                    Assert.NotNull(await service.ApplyAsync(owner, Guid.NewGuid(), "withdraw", request.PublicationId, null,
                        await service.LoadReviewAsync(request.PublicationId, default), ("synthetic-withdrawal", "192.0.2.10"), default));
                    break;
                case "service changed":
                    Assert.Equal(1, await db.McpServers.Where(s => s.Id == request.ServerId)
                        .ExecuteUpdateAsync(update => update.SetProperty(s => s.RemoteUrl, SourceUrl + "/revised")));
                    break;
                case "assignment closed":
                    await sharing.ApplyAsync(owner, new RevokeInvitation(Guid.NewGuid(), request.AssignmentId));
                    break;
                case "member paused":
                    var access = await sharing.ReadMemberAccessAsync(owner, request.OrganizationId, request.EmployeeId, default);
                    var current = await sharing.ReadMemberVersionAsync(request.OrganizationId, request.EmployeeId, default);
                    Assert.NotNull(await sharing.SetMemberPauseAsync(owner, current, Guid.NewGuid(),
                        access.Version, pause: true, (_, _) => Task.FromResult<Action>(() => { }), default));
                    break;
                case "registration changed":
                    Assert.Equal(1, await db.Set<OpenIddictEntityFrameworkCoreApplication>().Where(a => a.Id == key.ApplicationId)
                        .ExecuteUpdateAsync(update => update.SetProperty(a => a.ConcurrencyToken, Guid.NewGuid().ToString())));
                    break;
            }
            Assert.Null(await ResolveLiveBindingForTestAsync(second, key));
        });

    [Fact]
    public Task ARepeatedRequestOrAnOldCommandCannotReplaceOrRestoreLastingAccess() =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            await CommitActivationAsync(first, member, command);
            var (key, issued, _) = await ReadLiveBindingKeyAsync(db, command);
            clock.Now += Month;
            (owner, member) = (await ReturnAfterAsync(db, owner, clock), await ReturnAfterAsync(db, member, clock));
            var repeated = await Assert.ThrowsAsync<SharingRejected>(() =>
                service.DecideConsentAsync(member, FreshActivationConsent(consent, clock), default));
            Assert.Equal(SharingFailure.Conflict, repeated.Reason);
            Assert.NotNull(await ResolveLiveBindingForTestAsync(second, key));

            await service.DecideRequestAsync(owner, command.RequestId, command.ApprovedVersion, "revoke", default);
            await AssertRetiredAsync(db, issued, "owner_revoked", owner.Identity.User.Value);
            Assert.Null(await ResolveLiveBindingForTestAsync(second, key));
            foreach (var old in new[] { command, command with { Consent = FreshActivationConsent(consent, clock) } })
                await Assert.ThrowsAsync<SharingRejected>(() => CommitActivationAsync(first, member, old));
            await Assert.ThrowsAsync<SharingRejected>(() =>
                service.DecideRequestAsync(owner, command.RequestId, command.ApprovedVersion, "approve", default));
            Assert.Equal(issued.Id, (await db.Set<MemberActivation>().AsNoTracking().SingleAsync()).Id);
            Assert.Null(await ResolveLiveBindingForTestAsync(second, key));
            await service.DecideConsentAsync(member, FreshActivationConsent(consent, clock), default);
            Assert.Equal(["pending", "withdrawn"], await db.Set<MemberServiceRequest>().Select(r => r.Status)
                .OrderBy(status => status).ToListAsync());
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TheExpirySweepEndsDatedAccessAndLeavesLastingAccessToItsOwner(bool revokedFirst) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            await CommitActivationAsync(first, member,
                await ApproveForActivationAsync(db, service, owner, member, consent, clock));
            await DateIssuedAccessAsync(db);
            var dated = await db.Set<MemberActivation>().AsNoTracking().SingleAsync();
            var other = Assert.Single((await service.ConsentOptionsAsync(member, default)).Publications,
                choice => choice.Listing.Id != consent.PublicationId);
            var command = await ApproveForActivationAsync(db, service, owner, member, FreshActivationConsent(consent, clock) with
            {
                PublicationId = other.Listing.Id, Fingerprint = OrganizationPublications.ConsentFingerprint(other)
            }, clock);
            await CommitActivationAsync(second, member, command);
            var (key, lasting, _) = await ReadLiveBindingKeyAsync(db, command);
            Assert.Equal(MemberActivation.UntilRevoked, lasting.ExpiresAt);

            clock.Now = dated.ExpiresAt.AddTicks(-10);
            Assert.Equal(0, await service.RetireExpiredActivationsAsync(new(), 64));
            if (revokedFirst)
            {
                // The owner acts just after the request itself would have expired.
                clock.Now = dated.ExpiresAt;
                (owner, member) = (await ReturnAfterAsync(db, owner, clock), await ReturnAfterAsync(db, member, clock));
                await service.DecideRequestAsync(owner, command.RequestId, command.ApprovedVersion, "revoke", default);
                await AssertRetiredAsync(db, lasting, "owner_revoked", owner.Identity.User.Value);
            }
            clock.Now += Month;
            Assert.Equal(1, await service.RetireExpiredActivationsAsync(new(), 64));
            await AssertSweptAsync(dated);
            Assert.Equal(0, await service.RetireExpiredActivationsAsync(new(), 64));
            Assert.Equal(!revokedFirst, await ResolveLiveBindingForTestAsync(second, key) is not null);
            if (revokedFirst) return;

            // Access without its own date still ends with the assignment.
            Assert.Equal(1, await db.Set<MemberActivation>().Where(a => a.Id == lasting.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(a => a.PathExpiresAt, clock.Now)));
            Assert.Null(await ResolveLiveBindingForTestAsync(second, key));
            Assert.Equal(1, await service.RetireExpiredActivationsAsync(new(), 64));
            await AssertSweptAsync(lasting);

            async Task AssertSweptAsync(MemberActivation ended)
            {
                var row = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == ended.Id);
                Assert.Equal((clock.Now, "expired"), (row.RevokedAt, row.RevocationReason));
                var grant = await db.Grants.AsNoTracking().SingleAsync(g => g.Id == ended.GrantId);
                Assert.Equal((GrantStatus.Revoked, null), (grant.Status, grant.RevokedByUserId));
            }
        }, secondService: true);

    // The same person signs in again on a later day.
    private static async Task<SharingActor> ReturnAfterAsync(KoratDbContext db, SharingActor actor, ReviewClock clock)
    {
        Assert.Equal(1, await db.AuthSessions.Where(s => s.Id == actor.SessionId).ExecuteUpdateAsync(update => update
            .SetProperty(s => s.ExpiresAt, clock.Now.AddHours(1)).SetProperty(s => s.AbsoluteExpiresAt, clock.Now.AddHours(1))));
        return actor with { ProofExpiresAt = clock.Now.AddMinutes(10) };
    }

    private sealed record ConnectedEmployee(string Name, RequestRow Approval, LiveMemberBinding Binding)
    {
        public RenewalResponse Tokens { get; set; } = null!;

        // The installed app refreshes on one host and reads through the other.
        public async Task RenewAsync(WebApplication reader, HttpClient client)
        {
            var renewed = await RotateRenewalAsync(client, Tokens.Refresh!);
            AssertRenewalSuccess(renewed, offline: true);
            Assert.Equal(Binding, await ValidateRenewalMemberAsync(reader, renewed.Access!, Approval, accessOffline: true));
            Tokens = renewed;
        }

        public override string ToString() => nameof(ConnectedEmployee);
    }

    // Two colleagues in one organization and one employee in another.
    private static async Task<(ConnectedEmployee Anna, ConnectedEmployee Boris, ConnectedEmployee South)>
        ConnectThreeEmployeesAsync(WebApplication app, HttpClient client)
    {
        using var owner = await SignInAsync(app, "owner");
        using var otherOwner = await SignInAsync(app, "other-owner");
        using var reviewer = await SignInAsync(app, "reviewer");
        var team = await TeamAsync(owner, "North");
        return (await ConnectAsync(team, "anna"), await ConnectAsync(team, "boris"),
            await ConnectAsync(await TeamAsync(otherOwner, "South"), "outsider"));

        async Task<(Account Owner, SharingSpace Space, Guid Review, string Server)> TeamAsync(Account lead, string name)
        {
            var space = await EnableAsync(lead, name);
            var review = await InviteAsync(lead, space, reviewer);
            return (lead, space, review, (await AddSourceAsync(app, space.SpaceId, name: "Runbooks")).Id.Value);
        }

        async Task<ConnectedEmployee> ConnectAsync((Account Owner, SharingSpace Space, Guid Review, string Server) to, string name)
        {
            using var employee = await SignInAsync(app, name);
            using var browser = ConsentBrowser(app, employee);
            var assignment = await InviteAsync(to.Owner, to.Space, employee);
            var publication = await PublishForRenewalAsync(to.Owner, reviewer, to.Review, assignment, to.Server);
            var approval = await RequestRenewalApprovalAsync(browser, to.Owner, employee, publication, offline: true);
            var tokens = await ExchangeRenewalCodeAsync(client, await ConfirmRenewalAsync(browser, approval));
            AssertRenewalSuccess(tokens, offline: true);
            var binding = await ValidateRenewalMemberAsync(app, tokens.Access!, approval, accessOffline: true);
            return new(name, approval, binding) { Tokens = tokens };
        }
    }
}
