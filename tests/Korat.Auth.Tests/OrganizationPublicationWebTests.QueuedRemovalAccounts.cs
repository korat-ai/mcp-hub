using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private sealed record QueuedRemovalAccounts(Guid Organization, SharingSpace Space, Guid Assignment,
        RegisteredRunbookApproval Member, RegisteredRunbookApproval Peer, Func<Task> Revoke,
        Func<Task<RegisteredRunbookApproval>> Reapprove, Func<Task> CheckReapproved,
        Func<HttpClient, Task<RegisteredRunbookApproval>>? ApproveSibling);

    private static async Task<QueuedRemovalAccounts> OpenQueuedRemovalAccountsAsync(WebApplication writer,
        WebApplication reader, HttpClient client, Account owner, Account reviewer, Account employee,
        Account colleague, ReviewClock clock, RemovalScope removal)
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
                if (removal == RemovalScope.OwnerRevocation)
                {
                    var current = Assert.Single((await ReadRequestsAsync(owner)).Received, row => row.Id == request!.Id);
                    Assert.Equal("approved", current.Status);
                    Assert.Equal(NoContent, await ActOnRequestAsync(owner, current, "revoke"));
                }
                else if (removal == RemovalScope.EmployeeWithdrawal)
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
                row => row.PublicationId == published && row.Status == "approved" && row.ClientId == ConsentClientId);
            Assert.Equal(approval.RequestId, request.Id);
            return (approval, request);
        }

        var (member, originalRequest) = await ApproveEmployeeAsync(assignment, publication);
        // Give the same service and client distinct issuance times on the test clock.
        clock.Now += TimeSpan.FromMilliseconds(10);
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
        var reapprovedAssignment = assignment;
        RequestRow? replacement = null;
        RegisteredRunbookApproval? sibling = null;
        const string siblingClient = "synthetic-other-receiver";

        async Task<RegisteredRunbookApproval> ApproveSiblingAsync(HttpClient otherClient)
        {
            Assert.Null(sibling);
            await RegisterConsentClientAsync(writer, siblingClient);
            clock.Now += TimeSpan.FromMilliseconds(10);
            sibling = await ApproveRegisteredRunbookAsync(writer, reader, otherClient, owner, employee,
                publication, clock, () => throw new InvalidOperationException("The other app stays open."),
                clientId: siblingClient);
            Assert.NotEqual(originalRequest.Id, sibling.RequestId);
            return sibling;
        }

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
            Assert.Equal((peerRequest.Id, "approved", peerPublication), (current.Id, current.Status, current.PublicationId));
            var received = Assert.Single((await ReadRequestsAsync(owner)).Received, row => row.EmployeeId == colleague.Id);
            Assert.Equal((peerRequest.Id, "approved", peerPublication), (received.Id, received.Status, received.PublicationId));
            Assert.True(await peer.Principal.CanDeliverAsync(default));
        }

        async Task AssertWithdrawalHistoryAsync()
        {
            if (removal == RemovalScope.Assignment) return;
            var expected = new List<(Guid Id, string Status, Guid PublicationId, string ClientId)>
            {
                (originalRequest.Id, "withdrawn", publication, ConsentClientId)
            };
            if (replacement is not null)
                expected.Add((replacement.Id, "approved", publication, ConsentClientId));
            if (sibling is not null)
                expected.Add((sibling.RequestId, "approved", publication, siblingClient));
            var sent = (await ReadRequestsAsync(employee)).Sent;
            var received = (await ReadRequestsAsync(owner)).Received.Where(row => row.EmployeeId == employee.Id);
            Assert.Equal(expected.OrderBy(row => row.Id),
                sent.Select(row => (row.Id, row.Status, row.PublicationId, row.ClientId)).OrderBy(row => row.Id));
            Assert.Equal(expected.OrderBy(row => row.Id),
                received.Select(row => (row.Id, row.Status, row.PublicationId, row.ClientId)).OrderBy(row => row.Id));
        }

        async Task CheckReapprovedAsync()
        {
            await AssertMembershipAsync(reapprovedAssignment);
            await AssertWithdrawalHistoryAsync();
            await AssertPeerAsync();
        }

        await AssertMembershipAsync(assignment);
        await AssertPeerAsync();
        Assert.Empty((await IssuedRemovalReadAsync<IssuedRemovalList>(owner, space)).Items);

        async Task RevokeAsync()
        {
            await member.Opening.Withdraw();
            await AssertMembershipAsync(removal == RemovalScope.Assignment ? null : assignment);
            if (removal != RemovalScope.Assignment)
            {
                await AssertWithdrawalHistoryAsync();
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
            if (removal == RemovalScope.Assignment)
            {
                await WithdrawStaleAsync(owner, publication);
                nextAssignment = await InviteAsync(owner, space, employee);
                Assert.NotEqual(assignment, nextAssignment);
                nextPublication = await PublishForRenewalAsync(owner, reviewer, review, nextAssignment, source.Id.Value);
                Assert.NotEqual(publication, nextPublication);
            }

            clock.Now += TimeSpan.FromMilliseconds(10);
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
            reapprovedAssignment = nextAssignment;
            replacement = freshRequest;
            await AssertMembershipAsync(nextAssignment);
            await AssertWithdrawalHistoryAsync();
            Assert.Equal(nextPublication, Assert.Single((await ReadServicesAsync(employee)).Catalog).Id);
            Assert.True(await fresh.Principal.CanDeliverAsync(default));
            Assert.False(await member.Principal.CanDeliverAsync(default));
            await AssertPeerAsync();
            return fresh;
        }

        return new(space.OrganizationId!.Value, space, assignment, member, peer, RevokeAsync, ReapproveAsync,
            CheckReapprovedAsync, removal == RemovalScope.OwnerRevocation ? ApproveSiblingAsync : null);
    }
}
