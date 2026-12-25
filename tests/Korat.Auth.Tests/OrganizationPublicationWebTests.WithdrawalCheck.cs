using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static async Task<RequestRow> AssertWithdrawalCheckAsync(Account owner, Account employee,
        Guid requestId, string? expected)
    {
        var sent = Assert.Single((await ReadRequestsAsync(employee)).Sent, row => row.Id == requestId);
        var received = Assert.Single((await ReadRequestsAsync(owner)).Received, row => row.Id == requestId);
        Assert.Equal(sent, received);
        Assert.Equal("withdrawn", sent.Status);
        Assert.Equal(expected, sent.WithdrawalCheck);
        return sent;
    }

    [Fact]
    public Task WithdrawalCheckKeepsTheInboxReadableAcrossHistoryUpgradeAndRollback() =>
        WithRenewalHostsAsync(async (writer, reader, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var employee = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, employee);
            using var exchange = CreateRenewalClient(reader);
            using var ownerOnReader = owner with { Client = ConsentBrowser(reader, owner) };
            using var employeeOnReader = employee with { Client = ConsentBrowser(reader, employee) };
            var initial = BeginRenewalAuthorization(AdmissionResource, offline: true);
            var approved = await ApproveConfirmationAsync(writer, owner, employee, browser, initial.Url);
            var tokens = await ExchangeRenewalCodeAsync(exchange, await ConfirmRenewalAsync(browser, approved));
            AssertRenewalSuccess(tokens, offline: true);
            Assert.Equal(NoContent, await ActOnRequestAsync(employee, approved, "withdraw"));

            async Task<RequestRow> CheckAsync(Guid requestId, string? expected)
            {
                var row = await AssertWithdrawalCheckAsync(owner, employee, requestId, expected);
                Assert.Equal(row, await AssertWithdrawalCheckAsync(ownerOnReader, employeeOnReader, requestId, expected));
                return row;
            }

            var original = await CheckAsync(approved.Id, null);
            await using var db = Database(reader);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(OpeningCoverageMigration);
            Assert.Equal(original, await CheckAsync(approved.Id, null));
            clock.Now += TimeSpan.FromMilliseconds(10);
            var next = await RequestRenewalApprovalAsync(browser, owner, employee, approved.PublicationId, offline: true);
            Assert.NotEqual(approved.Id, next.Id);
            Assert.Equal(NoContent, await ActOnRequestAsync(employee, next, "withdraw"));
            var unissued = await CheckAsync(next.Id, null);

            await migrator.MigrateAsync(RemovalHistoryMigration);
            Assert.Equal(original with { WithdrawalCheck = "incomplete" }, await CheckAsync(approved.Id, "incomplete"));
            Assert.Equal(unissued with { WithdrawalCheck = "no_grants" }, await CheckAsync(next.Id, "no_grants"));
            Assert.False(await db.Set<MemberInvalidationObservation>().AnyAsync());
            await migrator.MigrateAsync(OpeningCoverageMigration);
            Assert.Equal(original, await CheckAsync(approved.Id, null));
            Assert.Equal(unissued, await CheckAsync(next.Id, null));
        }, EnableServiceEntry, initialMigration: TransferMigration);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task WithdrawalCheckUsesOnlyTheOriginalRequestAndStoredDecisionOnBothHosts(bool legacyExecution) =>
        WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var ownerOnReader = owner with { Client = ConsentBrowser(reader, owner) };
            using var employeeOnReader = employee with { Client = ConsentBrowser(reader, employee) };
            using var browser = ConsentBrowser(reader, employee);
            using var exchange = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var source = await AddSourceAsync(writer, space.SpaceId);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = deadline.Token;
            await using var db = Database(reader);

            async Task<RequestRow> CheckAsync(Guid requestId, string expected)
            {
                var row = await AssertWithdrawalCheckAsync(owner, employee, requestId, expected);
                Assert.Equal(row, await AssertWithdrawalCheckAsync(ownerOnReader, employeeOnReader, requestId, expected));
                return row;
            }

            var unissued = await RequestRenewalApprovalAsync(browser, owner, employee, publication, offline: true);
            Assert.False(await db.Set<MemberActivation>().AnyAsync(ct));
            Assert.Equal(NoContent, await ActOnRequestAsync(employee, unissued, "withdraw"));
            var withdrawnWithoutGrant = await CheckAsync(unissued.Id, "no_grants");

            clock.Now += TimeSpan.FromMilliseconds(10);
            var approved = await RequestRenewalApprovalAsync(browser, owner, employee, publication, offline: true);
            Assert.NotEqual(unissued.Id, approved.Id);
            Assert.Equal(unissued.PublicationId, approved.PublicationId);
            var tokens = await ExchangeRenewalCodeAsync(exchange, await ConfirmRenewalAsync(browser, approved));
            AssertRenewalSuccess(tokens, offline: true);
            var identity = await ValidateRenewalAccessAsync(reader, tokens.Access!, employee.Id, approved.Resource, offline: true);
            var evidence = MemberAccessEvidence.Parse(identity, new Uri(ConsentOrigin), approved.Resource);
            Assert.NotNull(evidence);
            var policy = Assert.IsType<MemberServicePolicy>(reader.Services.GetRequiredService<IMemberServicePolicy>());
            var principal = await policy.AuthorizeAsync(evidence, ct);
            Assert.NotNull(principal);
            async Task WithdrawAsync()
            {
                var row = Assert.Single((await ReadRequestsAsync(employee)).Sent, row => row.Id == approved.Id);
                Assert.Equal(NoContent, await ActOnRequestAsync(employee, row, "withdraw"));
            }
            var opening = await RegisteredOwnerRecoveryOpeningAsync(reader, principal, clock, WithdrawAsync);
            var id = opening.Pin.ActivationId;
            Assert.Equal(approved.Id, (await db.Set<MemberActivation>().AsNoTracking().SingleAsync(ct)).RequestId);
            Assert.Equal(withdrawnWithoutGrant, await CheckAsync(unissued.Id, "no_grants"));

            var handle = MintIntentHandle();
            var receiver = await ReserveReceiverAsync(opening, handle, ct);
            Assert.True(await receiver.StartAsync(ct));
            if (legacyExecution)
            {
                // A legacy writer records a closed session without an exact HTTP execution count.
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
            Assert.Null(await ReadCheckAsync(opening, ct));
            var withdrawn = await CheckAsync(approved.Id, "pending");
            Assert.Null(await ReadCheckAsync(opening, ct));
            Assert.Null((await db.Set<MemberActivation>().AsNoTracking().SingleAsync(ct)).InvalidationCompletedAt);
            Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.MemberInvalidationCompleted, ct));

            Assert.False((await RunObservationPassAsync(opening, ct)).Completed);
            var observation = Assert.IsType<SavedCheck>(await ReadCheckAsync(opening, ct));
            Assert.Equal(legacyExecution ? "history" : "confirmation", observation.Reason);
            Assert.Equal(legacyExecution, observation.HistoryIncomplete);
            var expected = legacyExecution ? "incomplete" : "pending";
            Assert.Equal(withdrawn with { WithdrawalCheck = expected }, await CheckAsync(approved.Id, expected));
            Assert.Equal(withdrawn with { WithdrawalCheck = expected }, await CheckAsync(approved.Id, expected));
            Assert.Equal(observation, await ReadCheckAsync(opening, ct));
            Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.MemberInvalidationCompleted, ct));

            if (!legacyExecution)
            {
                await receiver.ConfirmAsync(ct);
                Assert.Equal(withdrawn, await CheckAsync(approved.Id, "pending"));
                await MakeInvalidationDueAsync(opening.Databases, id);
                Assert.True((await RunObservationPassAsync(opening, ct)).Completed);
                await AssertInvalidationCompletionAsync(db, id, ct);
                var completed = withdrawn with { WithdrawalCheck = "completed" };
                Assert.Equal(completed, await CheckAsync(approved.Id, "completed"));
                Assert.Equal(completed, await CheckAsync(approved.Id, "completed"));

                // A retained completion cannot fill gaps in the original request's history.
                // Vary only the archived references in this disposable database.
                var requests = db.Set<MemberServiceRequest>().Where(r => r.Id == approved.Id);
                var original = await requests.AsNoTracking().SingleAsync(ct);
                var issued = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(ct);
                var incomplete = withdrawn with { WithdrawalCheck = "incomplete" };
                Assert.Equal(1, await requests.ExecuteUpdateAsync(update =>
                    update.SetProperty(r => r.ReviewedVersion, issued.ApprovedVersion), ct));
                Assert.Equal(incomplete, await CheckAsync(approved.Id, "incomplete"));
                Assert.Equal(1, await requests.ExecuteUpdateAsync(update => update
                    .SetProperty(r => r.ReviewedVersion, original.ReviewedVersion)
                    .SetProperty(r => r.ConsentRevision, issued.ConsentRevision), ct));
                Assert.Equal(incomplete, await CheckAsync(approved.Id, "incomplete"));
                Assert.Equal(1, await requests.ExecuteUpdateAsync(update =>
                    update.SetProperty(r => r.ConsentRevision, Guid.NewGuid()), ct));
                Assert.Equal(incomplete, await CheckAsync(approved.Id, "incomplete"));
                Assert.Equal(1, await requests.ExecuteUpdateAsync(update =>
                    update.SetProperty(r => r.ConsentRevision, original.ConsentRevision), ct));
                Assert.Equal(completed, await CheckAsync(approved.Id, "completed"));
                await AssertInvalidationCompletionAsync(db, id, ct);
            }
            Assert.Equal(withdrawnWithoutGrant, await CheckAsync(unissued.Id, "no_grants"));
            Assert.Empty((await ReadRequestsAsync(reviewer)).Received);
            Assert.Empty((await ReadRequestsAsync(reviewer)).Sent);
        }, memberHttpCoverage: true);
}
