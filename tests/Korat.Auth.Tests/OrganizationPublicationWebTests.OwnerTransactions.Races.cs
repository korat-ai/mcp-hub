using System.Net.Http.Json;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore.Models;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OwnerAssignmentCloseAndEmployeeConfirmationSerializeInBothOrders(bool closeFirst) =>
        WithRegisteredEntryAsync(async (writer, reader, _, _) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(reader, "employee");
            using var browser = ConsentBrowser(reader, employee);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var service = await AddSourceAsync(writer, space.SpaceId);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, service.Id.Value);
            var approval = await RequestRenewalApprovalAsync(browser, owner, employee, publication, offline: true);
            var (url, verifier) = BeginRenewalAuthorization(approval.Resource, approval.OfflineAccess);
            var form = await ConfirmationFormAsync(browser, url);
            var command = new Operation(owner.Id, Guid.NewGuid());
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;

            await using var control = Database(writer);
            await InstallOwnerCloseCommitGateAsync(control, onInvitation: closeFirst, ct);
            await using var observer = Database(reader);
            await using var heldGate = await control.Database.BeginTransactionAsync(ct);
            await control.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(21079)", ct);

            Task<HttpResponseMessage> CloseAsync() => owner.Client.PostAsJsonAsync(
                $"{Sharing}/invitations/{assignment}/revoke", command, ct);
            Task<HttpResponseMessage> ConfirmAsync() => browser.PostAsync(ConsentEndpoint,
                new FormUrlEncodedContent(form.Submit("member_activate", null)), ct);

            var winner = closeFirst ? CloseAsync() : ConfirmAsync();
            Task<HttpResponseMessage> loser;
            try
            {
                await WaitForActivationLockAsync(observer, 1, ct, winner);
                loser = closeFirst ? ConfirmAsync() : CloseAsync();
                await WaitForActivationLockAsync(observer, 2, ct, winner, loser);
            }
            finally
            {
                await heldGate.CommitAsync();
            }
            using var first = await winner;
            using var second = await loser;
            var closed = closeFirst ? first : second;
            var confirmation = closeFirst ? second : first;
            Assert.Equal(NoContent, closed.StatusCode);
            await using var fresh = Database(reader);
            Assert.NotNull(await ReadOwnerAssignmentCloseAsync(fresh, assignment));
            Assert.Equal(command.OperationId, Assert.Single(await ReadOwnerCloseOperationsAsync(fresh, assignment)));
            var activations = await fresh.Set<MemberActivation>().AsNoTracking().ToListAsync(ct);
            var schedules = await fresh.Set<MemberInvalidationSchedule>().AsNoTracking().ToListAsync(ct);
            var work = await fresh.Set<MemberInvalidationProgress>().AsNoTracking().ToListAsync(ct);
            if (closeFirst)
            {
                Assert.Equal(Conflict, confirmation.StatusCode);
                Assert.Null(confirmation.Headers.Location);
                Assert.Empty(activations);
                Assert.Empty(work);
                Assert.Empty(schedules);
                Assert.False(await fresh.Set<OpenIddictEntityFrameworkCoreAuthorization>().AnyAsync(ct));
                Assert.False(await fresh.Set<OpenIddictEntityFrameworkCoreToken>().AnyAsync(ct));
                Assert.False(await fresh.Grants.AnyAsync(ct));
            }
            else
            {
                var code = ReadRenewalCode(confirmation, form, verifier);
                await AssertConfirmationCommittedAsync(reader.Services, approval, code.Value);
                var activation = Assert.Single(activations);
                Assert.Equal(approval.Id, activation.RequestId);
                Assert.Equal(assignment, activation.AssignmentId);
                Assert.Null(activation.RevokedAt);
                Assert.Equal(activation.Id, Assert.Single(work).ActivationId);
                Assert.Equal(space.OrganizationId!.Value, Assert.Single(schedules).OrganizationId);
            }
        });

    [Fact]
    public Task OwnerAssignmentCloseConcurrentReplayCommitsOneMutationAndOneWorkItem() =>
        WithRegisteredEntryAsync(async (writer, reader, _, _) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var secondOwner = await SignInAsync(reader, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, employee);
            using var tokens = CreateRenewalClient(reader);
            Assert.Equal(owner.Id, secondOwner.Id);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var service = await AddSourceAsync(writer, space.SpaceId);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, service.Id.Value);
            var original = await IssueOwnerTransactionActivationAsync(reader, owner, employee, browser, tokens, publication);
            var command = new Operation(owner.Id, Guid.NewGuid());
            var path = $"{Sharing}/invitations/{assignment}/revoke";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;
            await using var control = Database(writer);
            await InstallOwnerCloseCommitGateAsync(control, onInvitation: true, ct);
            await using var observer = Database(reader);
            await using var heldGate = await control.Database.BeginTransactionAsync(ct);
            await control.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(21079)", ct);
            var first = owner.Client.PostAsJsonAsync(path, command, ct);
            Task<HttpResponseMessage> second;
            try
            {
                await WaitForActivationLockAsync(observer, 1, ct, first);
                second = secondOwner.Client.PostAsJsonAsync(path, command, ct);
                await WaitForActivationLockAsync(observer, 2, ct, first, second);
            }
            finally
            {
                await heldGate.CommitAsync();
            }
            using var firstResponse = await first;
            using var secondResponse = await second;
            Assert.Equal(NoContent, firstResponse.StatusCode);
            Assert.Equal(NoContent, secondResponse.StatusCode);
            await using var fresh = Database(reader);
            Assert.NotNull(await ReadOwnerAssignmentCloseAsync(fresh, assignment));
            Assert.Equal(command.OperationId, Assert.Single(await ReadOwnerCloseOperationsAsync(fresh, assignment)));
            Assert.Equal(original.Id,
                Assert.Single(await fresh.Set<MemberInvalidationProgress>().AsNoTracking().ToListAsync(ct)).ActivationId);
            Assert.Equal(space.OrganizationId!.Value,
                Assert.Single(await fresh.Set<MemberInvalidationSchedule>().AsNoTracking().ToListAsync(ct)).OrganizationId);
        });

    private static async Task InstallOwnerCloseCommitGateAsync(KoratDbContext db, bool onInvitation, CancellationToken ct)
    {
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION wait_for_owner_close_commit() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                PERFORM pg_advisory_xact_lock(21079);
                RETURN NEW;
            END;
            $$;
            """, ct);
        await db.Database.ExecuteSqlRawAsync(onInvitation ? """
            CREATE CONSTRAINT TRIGGER wait_for_owner_close_commit AFTER UPDATE ON "OrganizationSpaceInvitations"
            DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
            WHEN (OLD."ClosedAt" IS NULL AND NEW."ClosedAt" IS NOT NULL)
            EXECUTE FUNCTION wait_for_owner_close_commit();
            """ : """
            CREATE CONSTRAINT TRIGGER wait_for_owner_close_commit AFTER INSERT ON "MemberActivations"
            DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION wait_for_owner_close_commit();
            """, ct);
    }
}
