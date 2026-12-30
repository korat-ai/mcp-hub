using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    // An employee's connection carries one approval. When the owner disables its service, the whole
    // connection ends. The approval of another service keeps working, also for a new connection.
    [Fact]
    public Task DisabledServiceEndsTheEmployeesConnectionAndLeavesTheOtherApprovalAlone() =>
        WithRenewalHostsAsync(async (writer, reader, _) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var member = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, member);
            using var tokenClient = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var reviewerAssignment = await InviteAsync(owner, space, reviewer);
            var memberAssignment = await InviteAsync(owner, space, member);
            var repository = new EfMetadataRepository(writer.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            var policy = reader.Services.GetRequiredService<IMemberServicePolicy>();

            async Task<(McpServer Server, string Access, SpaceMcpPrincipal Principal)> ApproveAsync(string name)
            {
                var server = await AddSourceAsync(writer, space.SpaceId, name: name);
                var publication = await PublishForRenewalAsync(owner, reviewer, reviewerAssignment, memberAssignment, server.Id.Value);
                var approval = await RequestRenewalApprovalAsync(browser, owner, member, publication, offline: true);
                var tokens = await ExchangeRenewalCodeAsync(tokenClient, await ConfirmRenewalAsync(browser, approval));
                AssertRenewalSuccess(tokens, offline: true);
                var binding = await ValidateRenewalMemberAsync(reader, tokens.Access!, approval, accessOffline: true);
                return (server, tokens.Access!, await AssertMemberEntryAsync(reader, tokens.Access!, binding, owner.Id));
            }

            async Task<(SpaceMcpAggregatorGrain Session, string Handle)> ConnectAsync(SpaceMcpPrincipal principal, string result) =>
                (await MemberCatalogTests.RunbookFixtureAsync(principal, policy, _ => Task.FromResult(result)),
                    await ReserveFixtureHandleAsync(policy, principal));

            var service = await ApproveAsync(AdmissionSourceName);
            var neighbour = await ApproveAsync(AdmissionSourceName + " neighbour");
            var (session, handle) = await ConnectAsync(service.Principal, RunbookResult);
            var (open, openHandle) = await ConnectAsync(neighbour.Principal, AlternateRunbookResult);
            AssertRunbook(await DispatchFixtureAsync(reader, session, handle, service.Access, ReadRunbook));

            service.Server.Status = McpServerStatus.Disabled;
            await repository.UpsertMcpServerAsync(service.Server);
            await session.OnDeliveryAsync("synthetic-backend", [], 0, nameof(SessionCloseReason.ServerDisabled));

            Assert.Null(await session.GetBindingAsync());
            Assert.Equal((404, ""), await DispatchFixtureAsync(reader, session, handle, service.Access, ReadRunbook));
            AssertRunbook(await DispatchFixtureAsync(reader, open, openHandle, neighbour.Access, ReadRunbook), alternate: true);
            var (again, newHandle) = await ConnectAsync(neighbour.Principal, AlternateRunbookResult);
            AssertRunbook(await DispatchFixtureAsync(reader, again, newHandle, neighbour.Access, ReadRunbook), alternate: true);

            // Enabling does not bring the ended connection back. Employees were approved for a
            // publication, and a publication does not survive a change of its service.
            service.Server.Status = McpServerStatus.Published;
            await repository.UpsertMcpServerAsync(service.Server);
            Assert.Null(await session.GetBindingAsync());
            var pin = service.Principal.Member!;
            Assert.Null(await policy.ResolveAsync(pin, service.Principal.ConsumerIdentity, service.Principal.SpaceId, service.Server.Id, default));
            Assert.Null((await CheckAdmissionAsync(reader, service.Access)).Principal);
            Assert.NotNull((await CheckAdmissionAsync(reader, neighbour.Access)).Principal);
        }, EnableServiceEntry);
}
