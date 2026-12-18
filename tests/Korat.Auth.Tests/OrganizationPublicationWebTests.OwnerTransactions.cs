using System.Net;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OwnerAssignmentCloseRollsBackFailedProgressWriteOrCommit(bool atCommit) =>
        WithRegisteredEntryAsync(async (writer, reader, _, _) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var otherOwner = await SignInAsync(writer, "other-owner");
            using var employeeBrowser = ConsentBrowser(writer, employee);
            using var colleagueBrowser = ConsentBrowser(writer, colleague);
            using var tokens = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var independent = await InviteAsync(owner, space, colleague);

            var first = await AddSourceAsync(writer, space.SpaceId, name: "Synthetic release rollback");
            var firstPublication = await PublishForRenewalAsync(owner, reviewer, review, assignment, first.Id.Value);
            var firstIssue = await IssueOwnerTransactionActivationAsync(reader, owner, employee, employeeBrowser, tokens, firstPublication);
            var siblingPublication = await PublishForRenewalAsync(owner, reviewer, review, independent, first.Id.Value);
            var siblingIssue = await IssueOwnerTransactionActivationAsync(reader, owner, colleague, colleagueBrowser, tokens, siblingPublication);
            var other = await AddSourceAsync(writer, space.SpaceId, name: "Synthetic service restoration");
            var otherPublication = await PublishForRenewalAsync(owner, reviewer, review, assignment, other.Id.Value);
            var otherIssue = await IssueOwnerTransactionActivationAsync(reader, owner, employee, employeeBrowser, tokens, otherPublication);
            var otherSpace = await EnableAsync(otherOwner, "Operations");
            var otherReview = await InviteAsync(otherOwner, otherSpace, reviewer);
            var otherAssignment = await InviteAsync(otherOwner, otherSpace, employee);
            var otherSpaceSource = await AddSourceAsync(writer, otherSpace.SpaceId, name: "Synthetic operations handbook");
            var otherSpacePublication = await PublishForRenewalAsync(otherOwner, reviewer, otherReview, otherAssignment,
                otherSpaceSource.Id.Value);
            var otherSpaceIssue = await IssueOwnerTransactionActivationAsync(reader, otherOwner, employee, employeeBrowser,
                tokens, otherSpacePublication);

            Guid[] affected = [firstIssue.Id, otherIssue.Id];
            Guid[] allActivations = [.. affected, siblingIssue.Id, otherSpaceIssue.Id];
            var organization = space.OrganizationId!.Value;
            var command = new Operation(owner.Id, Guid.NewGuid());
            await using var control = Database(writer);
            await using (var before = Database(reader))
            {
                Assert.Null(await ReadOwnerAssignmentCloseAsync(before, assignment));
                Assert.Empty(await ReadOwnerCloseOperationsAsync(before, assignment));
                Assert.False(await before.Set<MemberInvalidationSchedule>().AnyAsync());
                await AssertOwnerTransactionActivationsAsync(before, allActivations);
            }

            // The second row fails only after the schedule and the first row are
            // visible in the transaction. The deferred variant fails at COMMIT.
            await control.Database.ExecuteSqlRawAsync("""
                CREATE FUNCTION reject_owner_close_work() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "MemberInvalidationSchedules" WHERE "OrganizationId" = NEW."OrganizationId")
                       AND EXISTS (SELECT 1 FROM "MemberInvalidationProgress"
                                   WHERE "OrganizationId" = NEW."OrganizationId" AND "ActivationId" <> NEW."ActivationId") THEN
                        RAISE EXCEPTION 'synthetic owner close failure'
                            USING ERRCODE = '23514', CONSTRAINT = 'reject_owner_close_work';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                """);
            await control.Database.ExecuteSqlRawAsync(atCommit ? """
                CREATE CONSTRAINT TRIGGER reject_owner_close_work AFTER INSERT ON "MemberInvalidationProgress"
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION reject_owner_close_work();
                """ : """
                CREATE TRIGGER reject_owner_close_work BEFORE INSERT ON "MemberInvalidationProgress"
                FOR EACH ROW EXECUTE FUNCTION reject_owner_close_work();
                """);

            var error = await Record.ExceptionAsync(() => PostOwnerAssignmentCloseAsync(owner, assignment, command));
            Assert.NotNull(error);
            var postgres = Assert.IsType<PostgresException>(error.GetBaseException());
            Assert.Equal(PostgresErrorCodes.CheckViolation, postgres.SqlState);
            Assert.Equal("reject_owner_close_work", postgres.ConstraintName);
            await using (var afterFailure = Database(reader))
            {
                Assert.Null(await ReadOwnerAssignmentCloseAsync(afterFailure, assignment));
                Assert.Null(await ReadOwnerAssignmentCloseAsync(afterFailure, independent));
                Assert.Null(await ReadOwnerAssignmentCloseAsync(afterFailure, otherAssignment));
                Assert.Empty(await ReadOwnerCloseOperationsAsync(afterFailure, assignment));
                Assert.False(await afterFailure.Set<MemberInvalidationSchedule>().AnyAsync());
                Assert.False(await afterFailure.Set<MemberInvalidationProgress>().AnyAsync());
                await AssertOwnerTransactionActivationsAsync(afterFailure, allActivations);
            }
            await AssertEntryStatusAsync(reader, firstIssue.Tokens.Access, BadRequest);
            await AssertEntryStatusAsync(reader, otherIssue.Tokens.Access, BadRequest);
            await AssertEntryStatusAsync(reader, siblingIssue.Tokens.Access, BadRequest);
            await AssertEntryStatusAsync(reader, otherSpaceIssue.Tokens.Access, BadRequest);

            await control.Database.ExecuteSqlRawAsync("DROP FUNCTION reject_owner_close_work() CASCADE");
            Assert.Equal(NoContent, await PostOwnerAssignmentCloseAsync(owner, assignment, command));
            await using (var afterRetry = Database(reader))
            {
                Assert.NotNull(await ReadOwnerAssignmentCloseAsync(afterRetry, assignment));
                Assert.Null(await ReadOwnerAssignmentCloseAsync(afterRetry, independent));
                Assert.Null(await ReadOwnerAssignmentCloseAsync(afterRetry, otherAssignment));
                Assert.Equal(command.OperationId, Assert.Single(await ReadOwnerCloseOperationsAsync(afterRetry, assignment)));
                Assert.Equal(organization,
                    Assert.Single(await afterRetry.Set<MemberInvalidationSchedule>().AsNoTracking().ToListAsync()).OrganizationId);
                var work = await afterRetry.Set<MemberInvalidationProgress>().AsNoTracking().ToListAsync();
                Assert.Equal(affected.Order(), work.Select(item => item.ActivationId).Order());
                Assert.All(work, item => Assert.Equal(organization, item.OrganizationId));
                await AssertOwnerTransactionActivationsAsync(afterRetry, allActivations);
            }
            await AssertEntryStatusAsync(reader, firstIssue.Tokens.Access, NotFound);
            await AssertEntryStatusAsync(reader, otherIssue.Tokens.Access, NotFound);
            await AssertEntryStatusAsync(reader, siblingIssue.Tokens.Access, BadRequest);
            await AssertEntryStatusAsync(reader, otherSpaceIssue.Tokens.Access, BadRequest);
        });

    [Fact]
    public Task OwnerAssignmentCloseCanFollowCommittedConfirmationFromAFasterClock() =>
        WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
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
            var approval = await RequestRenewalApprovalAsync(browser, owner, employee, publication, offline: true);

            // Host times differ. The authorization commits before the owner acts.
            clock.Now += TimeSpan.FromSeconds(2);
            var tokens = await ExchangeRenewalCodeAsync(exchange, await ConfirmRenewalAsync(browser, approval));
            AssertRenewalSuccess(tokens, offline: true);
            var binding = await ValidateRenewalMemberAsync(reader, tokens.Access!, approval, accessOffline: true);
            var dbs = reader.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            var recovery = new MemberOpeningRecovery(dbs);
            var organization = space.OrganizationId!.Value;
            await using var check = Database(reader);
            var original = await check.Set<MemberActivation>().AsNoTracking().SingleAsync();
            Assert.Equal(binding.Key.ActivationId, original.Id);
            Assert.Null(await recovery.ReadAsync(organization, original.Id, original.GrantId));

            clock.Now -= TimeSpan.FromSeconds(1);
            Assert.Equal(NoContent, await PostOwnerAssignmentCloseAsync(owner, assignment, new Operation(owner.Id, Guid.NewGuid())));
            var closedAt = await ReadOwnerAssignmentCloseAsync(check, assignment);
            Assert.True(clock.Now < original.IssuedAt);
            Assert.Equal(original.IssuedAt, closedAt);
            var pending = await check.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync();
            Assert.Equal((organization, original.Id), (pending.OrganizationId, pending.ActivationId));
            var page = Assert.IsType<MemberOpeningRecovery.Page>(
                await recovery.ReadAsync(organization, original.Id, original.GrantId));
            Assert.Empty(page.Items);
            clock.Now += TimeSpan.FromSeconds(2);
            await AssertEntryStatusAsync(reader, tokens.Access, NotFound);
            await WithdrawStaleAsync(owner, publication);
            var next = await InviteAsync(owner, space, employee);
            var updated = await PublishForRenewalAsync(owner, reviewer, review, next, source.Id.Value);
            var replacement = await IssueOwnerTransactionActivationAsync(reader, owner, employee, browser, exchange, updated);
            Assert.NotEqual(original.Id, replacement.Id);
            await AssertEntryStatusAsync(reader, replacement.Tokens.Access, BadRequest);
            Assert.Equal("assignment_closed", await check.Set<MemberActivation>().Where(a => a.Id == original.Id)
                .Select(a => a.RevocationReason).SingleAsync());
            Assert.Equal(original.Id, await check.Set<MemberInvalidationProgress>().Select(i => i.ActivationId).SingleAsync());
        });

    [Fact]
    public Task OwnerAssignmentCloseReplayKeepsProgressAndReplacementRestartsOnlyTheOldApproval() =>
        WithRegisteredEntryAsync(async (writer, reader, _, _) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, employee);
            using var tokens = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var source = await AddSourceAsync(writer, space.SpaceId);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
            var original = await IssueOwnerTransactionActivationAsync(reader, owner, employee, browser, tokens, publication);
            var command = new Operation(owner.Id, Guid.NewGuid());
            Assert.Equal(NoContent, await PostOwnerAssignmentCloseAsync(owner, assignment, command));
            var organization = space.OrganizationId!.Value;

            var dbs = reader.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            var queue = new MemberInvalidationQueue(dbs);
            var first = Assert.IsType<MemberInvalidationProgress>(await queue.ClaimAsync(TimeSpan.FromMinutes(5), default));
            Assert.Equal(original.Id, first.ActivationId);
            first.RegistryGeneration = Guid.NewGuid();
            first.RegistryAfter = 2;
            first.RegistryThrough = 4;
            first.BackendNext = true;
            first.BackendAfter = "session-2";
            first.BackendThrough = "session-4";
            Assert.True(await queue.SaveAsync(first, TimeSpan.Zero, default));
            var claim = Assert.IsType<MemberInvalidationProgress>(await queue.ClaimAsync(TimeSpan.FromMinutes(5), default));
            Assert.Equal(original.Id, claim.ActivationId);
            Assert.NotNull(claim.ClaimId);
            Assert.NotEqual(first.ClaimId, claim.ClaimId);
            var closedAt = await ReadOwnerTransactionCloseTimeAsync(reader, assignment);
            Assert.NotNull(closedAt);

            await AssertReplayAsync();
            await AssertOriginalOwnerTransactionClaimAsync(reader, claim);

            // Reconfirm the same client and source on a newly accepted assignment.
            // Retirement keeps the old job but fences its pre-retirement page.
            await WithdrawStaleAsync(owner, publication);
            var replacementAssignment = await InviteAsync(owner, space, employee);
            Assert.NotEqual(assignment, replacementAssignment);
            var replacementPublication = await PublishForRenewalAsync(owner, reviewer, review, replacementAssignment, source.Id.Value);
            var replacement = await IssueOwnerTransactionActivationAsync(reader, owner, employee, browser, tokens, replacementPublication);
            Assert.NotEqual(original.Id, replacement.Id);
            Assert.False(await queue.SaveAsync(claim, TimeSpan.FromMinutes(5), default));
            var fresh = await AssignmentRetirementClaimAsync(reader, original.Id);
            Assert.NotEqual(claim.ClaimId, fresh.ClaimId);
            AssertFreshAssignmentScan(fresh);
            var resumed = await SaveAssignmentScanAsync(reader, queue, fresh, default);
            await AssertReplayAsync();
            await AssertOriginalOwnerTransactionClaimAsync(reader, resumed);
            await using (var read = Database(reader))
            {
                var old = await read.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == original.Id);
                Assert.Equal("assignment_closed", old.RevocationReason);
                var current = await read.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == replacement.Id);
                Assert.Equal(replacementAssignment, current.AssignmentId);
                Assert.Null(current.RevokedAt);
                Assert.Null(await ReadOwnerAssignmentCloseAsync(read, replacementAssignment));
                Assert.Equal(organization,
                    Assert.Single(await read.Set<MemberInvalidationSchedule>().AsNoTracking().ToListAsync()).OrganizationId);
            }
            await AssertEntryStatusAsync(reader, replacement.Tokens.Access, BadRequest);
            Assert.Null(await queue.ClaimAsync(TimeSpan.FromMinutes(5), default));
            resumed.RegistryAfter++;
            Assert.True(await queue.SaveAsync(resumed, TimeSpan.FromMinutes(5), default));

            async Task AssertReplayAsync()
            {
                Assert.Equal(NoContent, await PostOwnerAssignmentCloseAsync(owner, assignment, command));
                Assert.Equal(Conflict, await PostOwnerAssignmentCloseAsync(owner, assignment, command with { OperationId = Guid.NewGuid() }));
                await using var read = Database(reader);
                Assert.Equal(closedAt, await ReadOwnerAssignmentCloseAsync(read, assignment));
                Assert.Equal(command.OperationId, Assert.Single(await ReadOwnerCloseOperationsAsync(read, assignment)));
            }
        });

    private static Task<HttpStatusCode> PostOwnerAssignmentCloseAsync(Account owner, Guid assignment, Operation command) =>
        PostAsync(owner.Client, $"{Sharing}/invitations/{assignment}/revoke", command);

    private static async Task<(Guid Id, RenewalResponse Tokens)> IssueOwnerTransactionActivationAsync(WebApplication reader,
        Account owner, Account member, HttpClient browser, HttpClient exchange, Guid publication)
    {
        var approval = await RequestRenewalApprovalAsync(browser, owner, member, publication, offline: true);
        var tokens = await ExchangeRenewalCodeAsync(exchange, await ConfirmRenewalAsync(browser, approval));
        AssertRenewalSuccess(tokens, offline: true);
        var binding = await ValidateRenewalMemberAsync(reader, tokens.Access!, approval, accessOffline: true);
        return (binding.Key.ActivationId, tokens);
    }

    private static async Task<DateTimeOffset?> ReadOwnerTransactionCloseTimeAsync(WebApplication host, Guid assignment)
    {
        await using var db = Database(host);
        return await ReadOwnerAssignmentCloseAsync(db, assignment);
    }

    private static Task<DateTimeOffset?> ReadOwnerAssignmentCloseAsync(KoratDbContext db, Guid assignment) =>
        db.Database.SqlQuery<DateTimeOffset?>($"""
            SELECT "ClosedAt" AS "Value" FROM "OrganizationSpaceInvitations" WHERE "Id" = {assignment}
            """).SingleAsync();

    private static Task<Guid[]> ReadOwnerCloseOperationsAsync(KoratDbContext db, Guid assignment) =>
        db.Database.SqlQuery<Guid>($"""
            SELECT "OperationId" AS "Value" FROM "OrganizationSharingChanges"
            WHERE "InvitationId" = {assignment} AND "Action" = 'revoke'
            """).ToArrayAsync();

    private static async Task AssertOwnerTransactionActivationsAsync(KoratDbContext db, Guid[] expected)
    {
        var activations = await db.Set<MemberActivation>().AsNoTracking().ToListAsync();
        Assert.Equal(expected.Order(), activations.Select(a => a.Id).Order());
        Assert.All(activations, activation => Assert.Null(activation.RevokedAt));
        var grants = await db.Grants.AsNoTracking().Where(g => g.MemberActivationId != null).ToListAsync();
        Assert.Equal(expected.Order(), grants.Select(g => g.MemberActivationId!.Value).Order());
        Assert.All(grants, grant => Assert.Equal(GrantStatus.Active, grant.Status));
    }

    private static async Task AssertOriginalOwnerTransactionClaimAsync(WebApplication host, MemberInvalidationProgress expected)
    {
        await using var db = Database(host);
        var actual = Assert.Single(await db.Set<MemberInvalidationProgress>().AsNoTracking().ToListAsync());
        Assert.Equal(expected.ActivationId, actual.ActivationId);
        Assert.Equal(expected.OrganizationId, actual.OrganizationId);
        Assert.Equal(expected.ClaimId, actual.ClaimId);
        Assert.Equal(expected.DueAt, actual.DueAt);
        Assert.Equal(expected.RegistryGeneration, actual.RegistryGeneration);
        Assert.Equal(2, actual.RegistryAfter);
        Assert.Equal(4, actual.RegistryThrough);
        Assert.True(actual.BackendNext);
        Assert.Equal("session-2", actual.BackendAfter);
        Assert.Equal("session-4", actual.BackendThrough);
    }
}
