using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task RemovalIssuancesPageCountsAndFinalStatusIncludeTheOldestApproval() =>
        WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            const int pageSize = 20;
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(reader, "employee");
            using var browser = ConsentBrowser(reader, employee);
            using var exchange = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var service = await AddSourceAsync(writer, space.SpaceId);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, service.Id.Value);

            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var ct = deadline.Token;
            await using var scope = reader.Services.CreateAsyncScope();
            var worker = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var queue = new MemberInvalidationQueue(reader.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            var ids = new List<Guid>(pageSize + 1);
            MemberInvalidationProgress? oldestClaim = null;
            for (var i = 0; i <= pageSize; i++)
            {
                clock.Now += TimeSpan.FromSeconds(2);
                var request = await RequestRenewalApprovalAsync(browser, owner, employee, publication, offline: true);
                var tokens = await ExchangeRenewalCodeAsync(exchange, await ConfirmRenewalAsync(browser, request));
                AssertRenewalSuccess(tokens, offline: true);
                var binding = await ValidateRenewalMemberAsync(reader, tokens.Access!, request, accessOffline: true);
                var id = binding.Key.ActivationId;
                ids.Add(id);
                Assert.Equal(NoContent, await ActOnRequestAsync(employee, request, "withdraw"));

                // Keep a live claim on the oldest retirement while the other
                // retirements commit, so the only pending row is on page two.
                var claim = Assert.IsType<MemberInvalidationProgress>(await queue.ClaimAsync(TimeSpan.FromMinutes(3), ct));
                Assert.Equal(id, claim.ActivationId);
                Assert.True(await worker.PrepareMemberInvalidationAsync(claim, ct));
                if (oldestClaim is null) oldestClaim = claim;
                else Assert.True(await worker.TryCompleteMemberInvalidationAsync(claim, ct));
            }

            // Complete setup and read history under a fresh synthetic owner session.
            using var readingOwner = await SignInAsync(writer, "owner");
            clock.Now += TimeSpan.FromSeconds(2);
            await CloseRegisteredAssignmentAsync(readingOwner, assignment);
            await using var db = Database(reader);
            var issued = await db.Set<MemberActivation>().AsNoTracking().Where(a => a.AssignmentId == assignment)
                .OrderByDescending(a => a.IssuedAt).ToArrayAsync(ct);
            Assert.Equal(ids.AsEnumerable().Reverse(), issued.Select(a => a.Id));
            Assert.All(issued.Take(pageSize), a => Assert.NotNull(a.InvalidationCompletedAt));
            Assert.Null(issued[^1].InvalidationCompletedAt);

            var first = await IssuedRemovalReadAsync<IssuedRemovalDetail>(readingOwner, space, assignment);
            Assert.Equal((assignment, pageSize + 1, 1, "pending", null), (first.Summary.AssignmentId,
                first.Summary.IssuanceCount, first.Summary.ServiceCount, first.Summary.Status, first.Summary.CompletedAt));
            var cursor = Assert.IsType<string>(first.Next);
            var second = await IssuedRemovalReadAsync<IssuedRemovalDetail>(readingOwner, space, assignment, cursor);
            Assert.Equal(first.Summary, second.Summary);
            Assert.Null(second.Next);
            Assert.Equal(issued.Take(pageSize).Select(a => new IssuedRemovalEntry(SourceName, "Synthetic editor", a.IssuedAt,
                "completed", a.InvalidationCompletedAt, a.InvalidationCompletedAt, null)), first.Items);
            Assert.Equal(new IssuedRemovalEntry(SourceName, "Synthetic editor", issued[^1].IssuedAt, "pending", null, null, null),
                Assert.Single(second.Items));

            await WithdrawStaleAsync(readingOwner, publication);
            var other = await InviteAsync(readingOwner, space, employee);
            var nextPublication = await PublishForRenewalAsync(readingOwner, reviewer, review, other, service.Id.Value);
            clock.Now += TimeSpan.FromSeconds(2);
            await IssueOwnerTransactionActivationAsync(reader, readingOwner, employee, browser, exchange, nextPublication);
            await CloseRegisteredAssignmentAsync(readingOwner, other);
            var otherDetail = await IssuedRemovalReadAsync<IssuedRemovalDetail>(readingOwner, space, other);
            Assert.Equal(other, otherDetail.Summary.AssignmentId);
            Assert.Single(otherDetail.Items);
            using var wrong = await readingOwner.Client.GetAsync(IssuedRemovalPath(readingOwner, space, other, cursor));
            Assert.Equal(NotFound, wrong.StatusCode);

            Assert.NotNull(oldestClaim);
            Assert.True(await worker.TryCompleteMemberInvalidationAsync(oldestClaim, ct));
            var complete = await db.Set<MemberActivation>().AsNoTracking().Where(a => a.AssignmentId == assignment)
                .ToDictionaryAsync(a => a.Id, a => a.InvalidationCompletedAt, ct);
            Assert.All(complete.Values, completedAt => Assert.NotNull(completedAt));
            var readyFirst = await IssuedRemovalReadAsync<IssuedRemovalDetail>(readingOwner, space, assignment);
            var readySecond = await IssuedRemovalReadAsync<IssuedRemovalDetail>(readingOwner, space, assignment, cursor);
            Assert.Equal(first.Summary with { Status = "completed", CompletedAt = complete.Values.Max() }, readyFirst.Summary);
            Assert.Equal(readyFirst.Summary, readySecond.Summary);
            Assert.Equal(cursor, readyFirst.Next);
            Assert.Equal(first.Items, readyFirst.Items);
            Assert.Null(readySecond.Next);
            var completedAt = complete[ids[0]];
            Assert.Equal(Assert.Single(second.Items) with { Status = "completed", CheckedAt = completedAt, CompletedAt = completedAt },
                Assert.Single(readySecond.Items));
        });
}
