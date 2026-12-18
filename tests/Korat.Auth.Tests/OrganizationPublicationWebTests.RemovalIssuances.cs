using System.Text.Json;
using System.Text.Json.Serialization;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.EntityFrameworkCore.Models;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task RemovalIssuancesKeepTheOriginalSetAcrossWithdrawalReissueAndReinvite() =>
        WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            const string firstName = "Release instructions";
            const string otherName = "Deployment handbook";
            const string clientName = "Synthetic editor";
            const string recipientName = "Anna Example";
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(reader, "employee");
            using var browser = ConsentBrowser(reader, employee);
            using var exchange = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            await using var db = Database(reader);
            Assert.Equal(1, await db.Users.Where(u => u.Id == new UserId(employee.Id))
                .ExecuteUpdateAsync(update => update.SetProperty(u => u.DisplayName, recipientName)));
            var assignment = await InviteAsync(owner, space, employee);
            var first = await AddSourceAsync(writer, space.SpaceId, name: firstName);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, first.Id.Value);
            var withdrawn = await IssueOwnerTransactionActivationAsync(reader, owner, employee, browser, exchange, publication);
            var request = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            Assert.Equal(NoContent, await ActOnRequestAsync(employee, request, "withdraw"));

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = deadline.Token;
            await using var scope = reader.Services.CreateAsyncScope();
            var worker = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var databases = reader.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            var queue = new MemberInvalidationQueue(databases);
            var activations = db.Set<MemberActivation>().AsNoTracking();
            Task<MemberActivation> FindIssuedAsync(Guid id) => activations.SingleAsync(a => a.Id == id, ct);

            var firstClaim = Assert.IsType<MemberInvalidationProgress>(await queue.ClaimAsync(TimeSpan.FromMinutes(1), ct));
            Assert.Equal(withdrawn.Id, firstClaim.ActivationId);
            Assert.True(await worker.PrepareMemberInvalidationAsync(firstClaim, ct));
            Assert.True(await worker.TryCompleteMemberInvalidationAsync(firstClaim, ct));
            var retired = await FindIssuedAsync(withdrawn.Id);
            Assert.Equal("withdrawn", retired.RevocationReason);
            Assert.NotNull(retired.InvalidationCompletedAt);
            Assert.Empty((await IssuedRemovalReadAsync<IssuedRemovalList>(owner, space)).Items);

            clock.Now += TimeSpan.FromSeconds(2);
            var reissued = await IssueOwnerTransactionActivationAsync(reader, owner, employee, browser, exchange, publication);
            var sibling = await AddSourceAsync(writer, space.SpaceId, name: otherName);
            var siblingPublication = await PublishForRenewalAsync(owner, reviewer, review, assignment, sibling.Id.Value);
            clock.Now += TimeSpan.FromSeconds(2);
            var other = await IssueOwnerTransactionActivationAsync(reader, owner, employee, browser, exchange, siblingPublication);
            clock.Now += TimeSpan.FromSeconds(2);
            await CloseRegisteredAssignmentAsync(owner, assignment);
            var closedAt = await ReadOwnerAssignmentCloseAsync(db, assignment);
            Assert.NotNull(closedAt);

            var pending = await IssuedRemovalReadAsync<IssuedRemovalDetail>(owner, space, assignment);
            Assert.Equal(new IssuedRemovalSummary(assignment, recipientName, closedAt.Value, "pending", 3, 2, null), pending.Summary);
            Assert.Null(pending.Next);
            var expected = new[]
            {
                new IssuedRemovalEntry(otherName, clientName, (await FindIssuedAsync(other.Id)).IssuedAt, "pending", null, null, null),
                new IssuedRemovalEntry(firstName, clientName, (await FindIssuedAsync(reissued.Id)).IssuedAt, "pending", null, null, null),
                new IssuedRemovalEntry(firstName, clientName, retired.IssuedAt, "completed", retired.InvalidationCompletedAt,
                    retired.InvalidationCompletedAt, null)
            };
            Assert.Equal(expected, pending.Items);

            await WithdrawStaleAsync(owner, publication);
            var newAssignment = await InviteAsync(owner, space, employee);
            var replacement = await PublishForRenewalAsync(owner, reviewer, review, newAssignment, first.Id.Value);
            var current = await IssueOwnerTransactionActivationAsync(reader, owner, employee, browser, exchange, replacement);
            var active = await FindIssuedAsync(current.Id);
            Assert.Equal(newAssignment, active.AssignmentId);
            Assert.Null(active.RevokedAt);
            var list = await IssuedRemovalReadAsync<IssuedRemovalList>(owner, space);
            Assert.Equal(pending.Summary, Assert.Single(list.Items));
            Assert.Null(list.Next);
            var afterReinvite = await IssuedRemovalReadAsync<IssuedRemovalDetail>(owner, space, assignment);
            Assert.Equal(pending.Summary, afterReinvite.Summary);
            Assert.Equal(expected, afterReinvite.Items);

            var remaining = new HashSet<Guid> { reissued.Id, other.Id };
            for (var i = 0; i < 2; i++)
            {
                var claim = Assert.IsType<MemberInvalidationProgress>(await queue.ClaimAsync(TimeSpan.FromMinutes(1), ct));
                Assert.True(remaining.Remove(claim.ActivationId));
                Assert.True(await worker.PrepareMemberInvalidationAsync(claim, ct));
                Assert.True(await worker.TryCompleteMemberInvalidationAsync(claim, ct));
            }
            Assert.Empty(remaining);
            var completions = await activations.Where(a => a.AssignmentId == assignment)
                .ToDictionaryAsync(a => a.IssuedAt, a => a.InvalidationCompletedAt, ct);
            Assert.Equal(expected.Select(e => e.IssuedAt).Order(), completions.Keys.Order());
            Assert.All(completions.Values, time => Assert.NotNull(time));
            var completed = await IssuedRemovalReadAsync<IssuedRemovalDetail>(owner, space, assignment);
            Assert.Equal(pending.Summary with { Status = "completed", CompletedAt = completions.Values.Max() }, completed.Summary);
            var entries = expected.Select(e => e with
            {
                Status = "completed", CheckedAt = completions[e.IssuedAt], CompletedAt = completions[e.IssuedAt]
            }).ToArray();
            Assert.Equal(entries, completed.Items);
            Assert.Equal(completed.Summary, Assert.Single((await IssuedRemovalReadAsync<IssuedRemovalList>(owner, space)).Items));
            Assert.Null((await FindIssuedAsync(current.Id)).RevokedAt);

            clock.Now += TimeSpan.FromSeconds(2);
            await CloseRegisteredAssignmentAsync(owner, newAssignment);
            var nextClose = await ReadOwnerAssignmentCloseAsync(db, newAssignment);
            Assert.NotNull(nextClose);
            var nextSummary = new IssuedRemovalSummary(newAssignment, recipientName, nextClose.Value, "pending", 1, 1, null);
            var both = await IssuedRemovalReadAsync<IssuedRemovalList>(owner, space);
            Assert.Equal(new[] { nextSummary, completed.Summary }, both.Items);
            var nextDetail = await IssuedRemovalReadAsync<IssuedRemovalDetail>(owner, space, newAssignment);
            Assert.Equal(nextSummary, nextDetail.Summary);
            Assert.Equal(new IssuedRemovalEntry(firstName, clientName, active.IssuedAt, "pending", null, null, null),
                Assert.Single(nextDetail.Items));

            var repository = new EfMetadataRepository(databases);
            sibling.DisplayName = "Replacement service name";
            sibling.RemoteUrl = SourceUrl + "-changed";
            await repository.UpsertMcpServerAsync(sibling);
            entries[0] = entries[0] with { ServiceName = null };
            var changedService = await IssuedRemovalReadAsync<IssuedRemovalDetail>(owner, space, assignment);
            Assert.Equal(completed.Summary, changedService.Summary);
            Assert.Equal(entries, changedService.Items);

            var registrations = db.Set<OpenIddictEntityFrameworkCoreApplication>().Where(a => a.ClientId == ConsentClientId);
            var newVersion = Guid.NewGuid().ToString("N");
            Assert.Equal(1, await registrations.ExecuteUpdateAsync(update => update
                .SetProperty(a => a.ConcurrencyToken, newVersion)
                .SetProperty(a => a.DisplayName, "Replacement client name"), ct));
            var changedRegistration = await IssuedRemovalReadAsync<IssuedRemovalDetail>(owner, space, assignment);
            Assert.Equal(completed.Summary, changedRegistration.Summary);
            Assert.Equal(entries.Select(e => e with { ClientName = null }).ToArray(), changedRegistration.Items);

            Assert.Equal(1, await db.Users.Where(u => u.Id == new UserId(employee.Id))
                .ExecuteUpdateAsync(update => update.SetProperty(u => u.DisplayName, "employee@example.test"), ct));
            var unsafeName = await IssuedRemovalReadAsync<IssuedRemovalList>(owner, space);
            Assert.Equal(new[] { nextSummary with { RecipientName = null }, completed.Summary with { RecipientName = null } },
                unsafeName.Items);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RemovalIssuancesShowOnlyCommittedWorkerChecksAndCompletion(bool legacyExecution) =>
        WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(reader, "employee");
            using var client = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var source = await AddSourceAsync(writer, space.SpaceId, name: AdmissionSourceName);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
            var approved = await ApproveRegisteredRunbookAsync(writer, reader, client, owner, employee, publication, clock,
                () => CloseRegisteredAssignmentAsync(owner, assignment));
            var opening = approved.Opening;
            var id = opening.Pin.ActivationId;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = deadline.Token;
            var handle = MintIntentHandle();
            var receiver = await ReserveReceiverAsync(opening, handle, ct);
            Assert.True(await receiver.StartAsync(ct));
            if (legacyExecution)
            {
                // An earlier HTTP writer could not attest to an exact zero.
                var sessionId = SessionId.New();
                Assert.True(await opening.BackendAsync(handle, sessionId, ct));
                var session = ReceiverRequest(opening, handle, sessionId);
                session.Status = SessionStatus.Active;
                var store = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority, new MemberHttpCoverage(false));
                Assert.Equal(SessionAdmissionKind.Member, await store.CreateSessionAsync(session, ct));
                await receiver.ConfirmAsync(ct);
                Assert.Equal(SessionStatus.Closed,
                    (await store.EndSessionAsync(sessionId, session, SessionCloseReason.Revoked, ct))?.Status);
            }
            await opening.Withdraw();

            await using var db = Database(reader);
            var pending = await IssuedRemovalReadAsync<IssuedRemovalDetail>(owner, space, assignment);
            var item = Assert.Single(pending.Items);
            Assert.Equal("pending", pending.Summary.Status);
            Assert.Null(pending.Summary.CompletedAt);
            Assert.Equal(("pending", null, null, null), (item.Status, item.CheckedAt, item.CompletedAt, item.Reason));
            Assert.False(await db.Set<MemberInvalidationObservation>().AnyAsync(ct));

            Assert.False((await RunObservationPassAsync(opening, ct)).Completed);
            var observation = await db.Set<MemberInvalidationObservation>().AsNoTracking().SingleAsync(ct);
            Assert.Equal(id, observation.ActivationId);
            if (legacyExecution)
            {
                Assert.True(observation.HistoryIncomplete);
                var gap = await IssuedRemovalReadAsync<IssuedRemovalDetail>(owner, space, assignment);
                Assert.Equal(pending.Summary with { Status = "incomplete" }, gap.Summary);
                Assert.Equal(gap.Summary, Assert.Single((await IssuedRemovalReadAsync<IssuedRemovalList>(owner, space)).Items));
                Assert.Equal(item with { Status = "incomplete", Reason = "history", CheckedAt = observation.CheckedAt },
                    Assert.Single(gap.Items));
                return;
            }
            Assert.Equal("confirmation", observation.Reason);
            var afterCheck = await IssuedRemovalReadAsync<IssuedRemovalDetail>(owner, space, assignment);
            Assert.Equal(pending.Summary, afterCheck.Summary);
            Assert.Equal(item with { CheckedAt = observation.CheckedAt, Reason = "confirmation" }, Assert.Single(afterCheck.Items));

            await receiver.ConfirmAsync(ct);
            await MakeInvalidationDueAsync(opening.Databases, id);
            Assert.True((await RunObservationPassAsync(opening, ct)).Completed);
            var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == id, ct);
            Assert.NotNull(activation.InvalidationCompletedAt);
            Assert.True(activation.InvalidationCompletedAt > observation.CheckedAt);
            var completed = await IssuedRemovalReadAsync<IssuedRemovalDetail>(owner, space, assignment);
            Assert.Equal(pending.Summary with { Status = "completed", CompletedAt = activation.InvalidationCompletedAt }, completed.Summary);
            Assert.Equal(item with
            {
                Status = "completed", CheckedAt = activation.InvalidationCompletedAt, CompletedAt = activation.InvalidationCompletedAt
            }, Assert.Single(completed.Items));
        });

    private static string IssuedRemovalPath(Account owner, SharingSpace space, Guid? assignment, string? after = null)
    {
        var path = $"{Sharing}/removals/{space.BindingId}";
        if (assignment.HasValue) path += $"/{assignment}";
        path += $"?accountId={owner.Id}&organizationId={space.OrganizationId}&spaceId={space.SpaceId}";
        return after is null ? path : path + $"&after={Uri.EscapeDataString(after)}";
    }

    private static async Task<T> IssuedRemovalReadAsync<T>(Account owner, SharingSpace space, Guid? assignment = null,
        string? after = null)
    {
        using var response = await owner.Client.GetAsync(IssuedRemovalPath(owner, space, assignment, after));
        Assert.Equal(OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(response.Headers.CacheControl?.Private);
        var json = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(SourceUrl, json);
        Assert.DoesNotContain(ConsentClientId, json);
        Assert.DoesNotContain("employee@example.test", json);
        return Assert.IsType<T>(JsonSerializer.Deserialize<T>(json, WebJson));
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record IssuedRemovalList(IssuedRemovalSummary[] Items, string? Next);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record IssuedRemovalDetail(IssuedRemovalSummary Summary, IssuedRemovalEntry[] Items, string? Next);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record IssuedRemovalSummary(Guid AssignmentId, string? RecipientName, DateTimeOffset ClosedAt, string Status,
        int IssuanceCount, int ServiceCount, DateTimeOffset? CompletedAt);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record IssuedRemovalEntry(string? ServiceName, string? ClientName, DateTimeOffset IssuedAt, string Status,
        DateTimeOffset? CheckedAt, DateTimeOffset? CompletedAt, string? Reason);
}
