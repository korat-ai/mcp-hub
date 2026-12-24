using Microsoft.AspNetCore.Builder;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private sealed record QueuedRemovalAccounts(Guid Organization, RegisteredRunbookApproval Member,
        RegisteredRunbookApproval Peer, Func<Task> Revoke, Func<Task<RegisteredRunbookApproval>> Reapprove);

    private static async Task<QueuedRemovalAccounts> OpenQueuedRemovalAccountsAsync(WebApplication writer,
        WebApplication reader, HttpClient client, Account owner, Account reviewer, Account employee,
        Account colleague, ReviewClock clock, bool self)
    {
        var space = await EnableAsync(owner);
        var review = await InviteAsync(owner, space, reviewer);
        var assignment = await InviteAsync(owner, space, employee);
        var peerAssignment = await InviteAsync(owner, space, colleague);
        var source = await AddSourceAsync(writer, space.SpaceId, name: AdmissionSourceName);
        var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
        var peerPublication = await PublishForRenewalAsync(owner, reviewer, review, peerAssignment, source.Id.Value);

        async Task<(RegisteredRunbookApproval Approval, RequestRow Request)> ApproveEmployeeAsync(Guid membership,
            Guid published)
        {
            RequestRow? request = null;
            async Task RevokeApprovalAsync()
            {
                if (self)
                {
                    var current = Assert.Single((await ReadRequestsAsync(employee)).Sent, row => row.Id == request!.Id);
                    Assert.Equal("approved", current.Status);
                    Assert.Equal(NoContent, await ActOnRequestAsync(employee, current, "withdraw"));
                }
                else
                    await CloseRegisteredAssignmentAsync(owner, membership);
            }

            var approval = await ApproveRegisteredRunbookAsync(writer, reader, client, owner, employee,
                published, clock, RevokeApprovalAsync);
            request = Assert.Single((await ReadRequestsAsync(employee)).Sent,
                row => row.PublicationId == published && row.Status == "approved");
            return (approval, request);
        }

        var (member, originalRequest) = await ApproveEmployeeAsync(assignment, publication);
        var peer = await ApproveRegisteredRunbookAsync(writer, reader, client, owner, colleague,
            peerPublication, clock, () => CloseRegisteredAssignmentAsync(owner, peerAssignment));
        var peerRequest = Assert.Single((await ReadRequestsAsync(colleague)).Sent);
        Assert.Equal("approved", peerRequest.Status);
        Assert.NotEqual(originalRequest.Id, peerRequest.Id);
        Assert.Equal((employee.Id, space.SpaceId, source.Id.Value),
            (member.Opening.Pin.AccountId, member.Opening.Pin.SpaceId, member.Opening.Pin.ServerId));
        Assert.Equal((colleague.Id, space.SpaceId, source.Id.Value),
            (peer.Opening.Pin.AccountId, peer.Opening.Pin.SpaceId, peer.Opening.Pin.ServerId));
        Assert.NotEqual(member.Opening.Pin.ActivationId, peer.Opening.Pin.ActivationId);
        Assert.NotEqual(member.Opening.Pin.GrantId, peer.Opening.Pin.GrantId);

        async Task AssertMembershipAsync(Guid? currentAssignment)
        {
            var members = Assert.Single((await ReadServicesAsync(owner)).Managed).Members;
            Assert.Contains(new Member(peerAssignment, colleague.Id), members);
            if (currentAssignment.HasValue)
                Assert.Equal(new Member(currentAssignment.Value, employee.Id),
                    Assert.Single(members, item => item.AccountId == employee.Id));
            else
                Assert.DoesNotContain(members, item => item.AccountId == employee.Id);
        }

        async Task AssertPeerAsync()
        {
            var entry = Assert.Single((await ReadServicesAsync(colleague)).Catalog);
            Assert.Equal((peerPublication, AdmissionSourceName), (entry.Id, entry.Name));
            var current = Assert.Single((await ReadRequestsAsync(colleague)).Sent);
            Assert.Equal((peerRequest.Id, "approved"), (current.Id, current.Status));
            Assert.True(await peer.Principal.CanDeliverAsync(default));
        }

        await AssertMembershipAsync(assignment);
        await AssertPeerAsync();

        async Task RevokeAsync()
        {
            await member.Opening.Withdraw();
            await AssertMembershipAsync(self ? assignment : null);
            if (self)
            {
                var request = Assert.Single((await ReadRequestsAsync(employee)).Sent, row => row.Id == originalRequest.Id);
                Assert.Equal("withdrawn", request.Status);
                Assert.Equal(publication, Assert.Single((await ReadServicesAsync(employee)).Catalog).Id);
            }
            else
                Assert.Empty((await ReadServicesAsync(employee)).Catalog);
            Assert.False(await member.Principal.CanDeliverAsync(default));
            await AssertPeerAsync();
        }

        async Task<RegisteredRunbookApproval> ReapproveAsync()
        {
            var nextAssignment = assignment;
            var nextPublication = publication;
            if (!self)
            {
                await WithdrawStaleAsync(owner, publication);
                nextAssignment = await InviteAsync(owner, space, employee);
                Assert.NotEqual(assignment, nextAssignment);
                nextPublication = await PublishForRenewalAsync(owner, reviewer, review, nextAssignment, source.Id.Value);
                Assert.NotEqual(publication, nextPublication);
            }

            var (fresh, freshRequest) = await ApproveEmployeeAsync(nextAssignment, nextPublication);
            Assert.NotEqual(originalRequest.Id, freshRequest.Id);
            Assert.NotEqual(peerRequest.Id, freshRequest.Id);
            Assert.Equal(member.Opening.Pin.AccountId, fresh.Opening.Pin.AccountId);
            Assert.Equal(member.Opening.Pin.ServerId, fresh.Opening.Pin.ServerId);
            Assert.Equal(member.Opening.Pin.SpaceId, fresh.Opening.Pin.SpaceId);
            Assert.NotEqual(member.Opening.Pin.ActivationId, fresh.Opening.Pin.ActivationId);
            Assert.NotEqual(peer.Opening.Pin.ActivationId, fresh.Opening.Pin.ActivationId);
            Assert.NotEqual(member.Opening.Pin.GrantId, fresh.Opening.Pin.GrantId);
            Assert.NotEqual(peer.Opening.Pin.GrantId, fresh.Opening.Pin.GrantId);
            await AssertMembershipAsync(nextAssignment);
            Assert.Equal(nextPublication, Assert.Single((await ReadServicesAsync(employee)).Catalog).Id);
            Assert.True(await fresh.Principal.CanDeliverAsync(default));
            Assert.False(await member.Principal.CanDeliverAsync(default));
            await AssertPeerAsync();
            return fresh;
        }

        return new(space.OrganizationId!.Value, member, peer, RevokeAsync, ReapproveAsync);
    }
}
