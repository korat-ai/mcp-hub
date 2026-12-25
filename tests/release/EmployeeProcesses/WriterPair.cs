using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const int CapacitySeconds = 120;

    // Each process mints its own live observer after opening the authorized session.
    private sealed record WriterEndpoint(MemberServicePin Pin, ConsumerId Consumer, string SessionId, string ConnectionId)
    {
        internal MemberToolScope NewScope() => new(Pin, Consumer, SessionId, Guid.NewGuid());
    }

    private sealed record WriterPair(StartRegisteredHost Start, WebApplication Setup, ReviewClock Clock,
        KoratDbContext Database, Guid Organization, Guid OtherOrganization,
        WriterEndpoint Local, WriterEndpoint Remote, WriterEndpoint Neighbor);

    private static Task WithWriterPairAsync(bool sameGrant, bool capacity, Func<WriterPair, Task> run,
        bool capture = true, IInterceptor? observer = null) =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            await using var setup = await start(true, observer: observer);
            const string alternate = "synthetic-budget-editor";
            await RegisterConsentClientAsync(setup, alternate);
            using var north = await SignInAsync(setup, "owner");
            using var south = await SignInAsync(setup, "other-owner");
            using var reviewer = await SignInAsync(setup, "reviewer");
            using var employee = await SignInAsync(setup, "employee");
            using var colleague = capacity && !sameGrant ? await SignInAsync(setup, "colleague") : null;
            using var tokenClient = CreateRenewalClient(setup);
            await using var db = Database(setup);

            async Task<ApprovedOpening> Approve(Account owner, Account member, Guid publication, string client = ConsentClientId)
            {
                using var browser = ConsentBrowser(setup, member);
                var request = await RequestRenewalApprovalAsync(browser, owner, member, publication,
                    offline: true, clientId: client);
                Assert.Equal(member.Id, request.EmployeeId);
                var tokens = await ExchangeRenewalCodeAsync(tokenClient, await ConfirmRenewalAsync(browser, request), client);
                AssertRenewalSuccess(tokens, offline: true);
                var binding = await ValidateRenewalMemberAsync(setup, tokens.Access!, request, accessOffline: true);
                var principal = await AssertMemberEntryAsync(setup, tokens.Access!, binding, owner.Id);
                async Task Withdraw() => Assert.Equal(NoContent, await ActOnRequestAsync(member, request, "withdraw"));
                return await RegisteredOwnerRecoveryOpeningAsync(setup, principal, clock, Withdraw);
            }

            static async Task<WriterEndpoint> Open(ApprovedOpening opening)
            {
                var session = await OpenHttpDispatchSessionAsync(opening);
                return new(opening.Pin, opening.Consumer, session.Id.Value, session.AgentConnectionId.Value);
            }

            Task<Guid> OriginalOrganization(WriterEndpoint scope) => (
                from activation in db.Set<MemberActivation>().AsNoTracking()
                join request in db.Set<MemberServiceRequest>().AsNoTracking() on activation.RequestId equals request.Id
                where activation.Id == scope.Pin.ActivationId && activation.GrantId == scope.Pin.GrantId
                    && request.EmployeeId == scope.Pin.AccountId
                select request.OrganizationId).SingleAsync();

            var space = await EnableAsync(north, "North");
            var review = await InviteAsync(north, space, reviewer);
            var assignment = await InviteAsync(north, space, employee);
            var source = await AddSourceAsync(setup, space.SpaceId);
            var publication = await PublishForRenewalAsync(north, reviewer, review, assignment, source.Id.Value);
            var approval = await Approve(north, employee, publication);
            var local = await Open(approval);
            // The byte-limit exercise retains its two OAuth clients. For capacity,
            // distinct grants belong to two employees sharing the same source.
            var second = approval;
            if (colleague is not null)
            {
                var assigned = await InviteAsync(north, space, colleague);
                var shared = await PublishForRenewalAsync(north, reviewer, review, assigned, source.Id.Value);
                second = await Approve(north, colleague, shared);
            }
            else if (!sameGrant) second = await Approve(north, employee, publication, alternate);
            var remote = await Open(second);
            Assert.Equal(local.Pin.ServerId, remote.Pin.ServerId);
            Assert.Equal(capacity && !sameGrant, local.Pin.AccountId != remote.Pin.AccountId);
            Assert.NotEqual(local.SessionId, remote.SessionId);
            Assert.NotEqual(local.ConnectionId, remote.ConnectionId);
            Assert.Equal(sameGrant, local.Pin.GrantId == remote.Pin.GrantId);
            Assert.Equal(sameGrant, local.Pin.ActivationId == remote.Pin.ActivationId);
            var neighbor = await Open(await Approve(south, employee, await PrepareEmployeeGrantPublicationAsync(setup, south, reviewer, employee,
                await EnableAsync(south, "South"))));
            var org = await OriginalOrganization(local);
            Assert.Equal(org, await OriginalOrganization(remote));
            var other = await OriginalOrganization(neighbor);
            Assert.NotEqual(org, other);

            await run(new(start, setup, clock, db, org, other, local, remote, neighbor));
            AssertNoClusterCalls(setup);
        }, dcr: false, memberHttpCoverage: true, configureStartup: config =>
        {
            config["Organizations:MemberToolObservationsEnabled"] = capture.ToString();
            config[$"{MemberToolReviewLimits.Section}:Default"] = (capacity ? CapacitySeconds : RehearsalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }, maintenance: true, budget: true, capacity: capacity);
}
