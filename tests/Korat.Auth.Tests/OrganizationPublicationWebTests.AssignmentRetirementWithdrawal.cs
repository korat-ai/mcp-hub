using System.Net;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task AssignmentRetirementPreservesTheWinnerOfOwnerCloseAndEmployeeWithdrawal(bool ownerFirst) =>
        WithRegisteredEntryAsync(async (writer, reader, _, _) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(reader, "employee");
            using var browser = ConsentBrowser(reader, employee);
            using var exchange = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var source = await AddSourceAsync(writer, space.SpaceId);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
            var original = await IssueOwnerTransactionActivationAsync(reader, owner, employee, browser, exchange, publication);
            var request = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            var command = new Operation(owner.Id, Guid.NewGuid());

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;
            await using var control = Database(writer);
            await using var observer = Database(reader);
            if (ownerFirst)
                await InstallOwnerCloseCommitGateAsync(control, onInvitation: true, ct);
            else
                await HoldRetirementCommitAsync(control, ct);
            await using var gate = await control.Database.BeginTransactionAsync(ct);
            await control.Database.ExecuteSqlRawAsync(ownerFirst
                ? "SELECT pg_advisory_xact_lock(21079)" : "SELECT pg_advisory_xact_lock(21001)", ct);

            Task<HttpStatusCode> Close() => PostOwnerAssignmentCloseAsync(owner, assignment, command);
            Task<HttpStatusCode> Withdraw() => ActOnRequestAsync(employee, request, "withdraw");
            var winner = ownerFirst ? Close() : Withdraw();
            Task<HttpStatusCode> loser;
            try
            {
                await WaitForActivationLockAsync(observer, 1, ct, winner);
                loser = ownerFirst ? Withdraw() : Close();
                await WaitForActivationLockAsync(observer, 2, ct, winner, loser);
            }
            finally { await gate.CommitAsync(); }
            Assert.Equal(NoContent, await winner);
            var second = await loser;
            if (!ownerFirst && second == Conflict)
            {
                Assert.Null(await ReadOwnerAssignmentCloseAsync(observer, assignment));
                Assert.Empty(await ReadOwnerCloseOperationsAsync(observer, assignment));
                command = new Operation(owner.Id, Guid.NewGuid());
                Assert.Equal(NoContent, await Close());
            }
            else
                Assert.Equal(ownerFirst ? NotFound : NoContent, second);

            Assert.NotNull(await ReadOwnerAssignmentCloseAsync(observer, assignment));
            Assert.Equal(command.OperationId, Assert.Single(await ReadOwnerCloseOperationsAsync(observer, assignment)));
            var claim = await AssignmentRetirementClaimAsync(reader, original.Id);
            var before = await observer.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == original.Id, ct);
            Assert.Equal(ownerFirst ? null : "withdrawn", before.RevocationReason);
            Assert.Equal(ownerFirst, before.RevokedAt is null);
            Assert.Equal(ownerFirst ? 0 : 1, await observer.AuditEvents.CountAsync(e =>
                e.Action == AuditActions.MemberActivationRevoked, ct));

            await using var scope = reader.Services.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            Assert.True(await service.PrepareMemberInvalidationAsync(claim, ct));
            await AssignmentRetirementAssertWinnerAsync(observer, original.Id, ownerFirst ? "assignment_closed" : "withdrawn",
                ownerFirst ? "member-assignment" : employee.Id.ToString("N"), ct);
            var after = await observer.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == original.Id, ct);
            if (!ownerFirst)
            {
                Assert.Equal(before.RevokedAt, after.RevokedAt);
                Assert.Equal(before.Version, after.Version);
            }
            var stored = await observer.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(r => r.Id == request.Id, ct);
            Assert.Equal(ownerFirst ? "approved" : "withdrawn", stored.Status);
            Assert.Equal(ownerFirst, stored.WithdrawnAt is null);
            await AssertEntryStatusAsync(reader, original.Tokens.Access, Unauthorized);
        });
}
