using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AssignmentRetirementPreservesIndependentReapprovalInBothCommitOrders(bool prepareFirst) =>
        WithRegisteredEntryAsync(async (writer, reader, _, _) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, employee);
            using var exchange = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var source = await AddSourceAsync(writer, space.SpaceId);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
            var original = await IssueOwnerTransactionActivationAsync(reader, owner, employee, browser, exchange, publication);
            await CloseRegisteredAssignmentAsync(owner, assignment);
            var claim = await PendingAssignmentScanAsync(reader, original.Id);

            await WithdrawStaleAsync(owner, publication);
            var next = await InviteAsync(owner, space, employee);
            var replacementPublication = await PublishForRenewalAsync(owner, reviewer, review, next, source.Id.Value);
            var approval = await RequestRenewalApprovalAsync(browser, owner, employee, replacementPublication, offline: true);
            var (url, verifier) = BeginRenewalAuthorization(approval.Resource, approval.OfflineAccess);
            var form = await ConfirmationFormAsync(browser, url);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;
            await using var scope = reader.Services.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var (prepared, result) = await AssignmentRetirementRaceAsync(reader, prepareFirst,
                () => service.PrepareMemberInvalidationAsync(claim, ct),
                () => browser.PostAsync(ConsentEndpoint, new FormUrlEncodedContent(form.Submit("member_activate", null)), ct), ct);
            using var confirmation = result;
            await AssertAssignmentRetirementClaimAsync(reader, claim, prepareFirst, prepared, ct);
            await using var db = Database(reader);
            RenewalCode code;
            if (prepareFirst && confirmation.StatusCode == Conflict)
            {
                // A conflicting serializable authorization attempt needs a fresh browser form.
                Assert.Null(confirmation.Headers.Location);
                Assert.False(await db.Set<MemberActivation>().AnyAsync(a => a.RequestId == approval.Id, ct));
                code = await ConfirmRenewalAsync(browser, approval);
            }
            else
                code = ReadRenewalCode(confirmation, form, verifier);

            var tokens = await ExchangeRenewalCodeAsync(exchange, code);
            AssertRenewalSuccess(tokens, offline: true);
            var current = await ValidateRenewalMemberAsync(reader, tokens.Access!, approval, accessOffline: true);
            Assert.NotEqual(original.Id, current.Key.ActivationId);
            Assert.Equal(next, (await db.Set<MemberActivation>().AsNoTracking()
                .SingleAsync(a => a.Id == current.Key.ActivationId, ct)).AssignmentId);
            await AssertRenewalGrantStatusAsync(reader, current.Key.ActivationId, GrantStatus.Active);
            await AssertEntryStatusAsync(reader, tokens.Access, BadRequest);
            await AssertEntryStatusAsync(reader, original.Tokens.Access, Unauthorized);
            await AssignmentRetirementAssertWinnerAsync(db, original.Id, "assignment_closed",
                prepareFirst ? "member-assignment" : employee.Id.ToString("N"), ct);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AssignmentRetirementKeepsTheWinningExpiryOrAssignmentReason(bool prepareFirst) =>
        WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, employee);
            using var exchange = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var source = await AddSourceAsync(writer, space.SpaceId);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
            var original = await IssueOwnerTransactionActivationAsync(reader, owner, employee, browser, exchange, publication);
            await CloseRegisteredAssignmentAsync(owner, assignment);
            var claim = await PendingAssignmentScanAsync(reader, original.Id);
            await using var db = Database(reader);
            await DateIssuedAccessAsync(db);
            var issued = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == original.Id);
            Assert.True(clock.Now < issued.ExpiresAt);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;
            await using var scope = reader.Services.CreateAsyncScope();
            var prepare = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            await using var expiryScope = writer.Services.CreateAsyncScope();
            var expiry = expiryScope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            Task<int> Scan()
            {
                clock.Now = issued.ExpiresAt;
                return expiry.RetireExpiredActivationsAsync(new(), 64, ct);
            }

            var (prepared, expired) = await AssignmentRetirementRaceAsync(reader, prepareFirst,
                () => prepare.PrepareMemberInvalidationAsync(claim, ct), Scan, ct);
            await AssertAssignmentRetirementClaimAsync(reader, claim, prepareFirst, prepared, ct);
            Assert.Equal(prepareFirst ? 0 : 1, expired);
            await AssignmentRetirementAssertWinnerAsync(db, original.Id, prepareFirst ? "assignment_closed" : "expired",
                prepareFirst ? "member-assignment" : "member-expiry", ct);
        });

    [Fact]
    public Task AssignmentRetirementPreservesColleaguePersonalSpaceAndOtherOrganization() =>
        WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var otherOwner = await SignInAsync(writer, "other-owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var exchange = CreateRenewalClient(reader);
            var (_, _, original, peer) = await ApproveRegisteredRunbooksAsync(writer, reader, exchange,
                owner, reviewer, employee, colleague, clock);
            var request = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            var personal = await ApproveRegisteredRunbookOwnerAsync(writer, reader, exchange, employee, fixedUrl: true);
            var otherSpace = await EnableAsync(otherOwner, "Operations");
            var review = await InviteAsync(otherOwner, otherSpace, reviewer);
            var assignment = await InviteAsync(otherOwner, otherSpace, employee);
            var source = await AddSourceAsync(writer, otherSpace.SpaceId, name: "Synthetic operations handbook");
            var publication = await PublishForRenewalAsync(otherOwner, reviewer, review, assignment, source.Id.Value);
            var other = await ApproveRegisteredRunbookAsync(writer, reader, exchange, otherOwner, employee, publication,
                clock, () => CloseRegisteredAssignmentAsync(otherOwner, assignment));

            await original.Opening.Withdraw();
            var claim = await AssignmentRetirementClaimAsync(reader, original.Opening.Pin.ActivationId);
            Assert.Equal(NotFound, await ActOnRequestAsync(employee, request, "withdraw"));
            await using var scope = reader.Services.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            Assert.True(await service.PrepareMemberInvalidationAsync(claim, default));
            await AssertEntryStatusAsync(reader, original.Tokens.Access, Unauthorized);
            await using var db = Database(reader);
            var storedRequest = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(r => r.Id == request.Id);
            Assert.Equal("approved", storedRequest.Status);
            Assert.Null(storedRequest.WithdrawnAt);
            await AssignmentRetirementAssertWinnerAsync(db, claim.ActivationId, "assignment_closed", "member-assignment", default);
            foreach (var independent in new[] { peer, other })
            {
                await AssertRenewalGrantStatusAsync(reader, independent.Opening.Pin.ActivationId, GrantStatus.Active);
                var tokens = await RotateRenewalAsync(exchange, independent.Tokens.Refresh!);
                AssertRenewalSuccess(tokens, offline: true);
                await AssertEntryStatusAsync(reader, tokens.Access, BadRequest);
            }
            var renewed = await RotateRenewalAsync(exchange, personal.Tokens.Refresh!);
            AssertRenewalSuccess(renewed, offline: true);
            await AssertEntryStatusAsync(reader, renewed.Access, BadRequest, employee.PrivateSpaceId);
        });

    private static async Task<MemberInvalidationProgress> PendingAssignmentScanAsync(WebApplication reader, Guid activation)
    {
        var queue = new MemberInvalidationQueue(reader.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
        return await SaveAssignmentScanAsync(reader, queue, await AssignmentRetirementClaimAsync(reader, activation), default);
    }

    private static async Task AssertAssignmentRetirementClaimAsync(WebApplication reader, MemberInvalidationProgress previous,
        bool prepareFirst, bool prepared, CancellationToken ct)
    {
        Assert.Equal(prepareFirst, prepared);
        var queue = new MemberInvalidationQueue(reader.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
        if (!prepared)
            Assert.False(await queue.SaveAsync(previous, TimeSpan.Zero, ct));
        var current = prepared ? previous : await AssignmentRetirementClaimAsync(reader, previous.ActivationId);
        Assert.Equal(prepareFirst, previous.ClaimId == current.ClaimId);
        AssertFreshAssignmentScan(current);
        await using var db = Database(reader);
        var persisted = await db.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync(ct);
        Assert.Equal(current.ClaimId, persisted.ClaimId);
        AssertFreshAssignmentScan(persisted);
    }

    private static async Task<MemberInvalidationProgress> AssignmentRetirementClaimAsync(WebApplication reader, Guid activation)
    {
        var queue = new MemberInvalidationQueue(reader.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
        var claim = Assert.IsType<MemberInvalidationProgress>(await queue.ClaimAsync(TimeSpan.FromMinutes(5), default));
        Assert.Equal(activation, claim.ActivationId);
        return claim;
    }

    private static async Task<(bool Prepared, T Other)> AssignmentRetirementRaceAsync<T>(
        WebApplication reader, bool prepareFirst, Func<Task<bool>> prepare, Func<Task<T>> other, CancellationToken ct)
    {
        await using var control = Database(reader);
        await HoldRetirementCommitAsync(control, ct);
        await using var observer = Database(reader);
        await using var gate = await control.Database.BeginTransactionAsync(ct);
        await control.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(21001)", ct);
        Task<bool> prepared;
        Task<T> competing;
        try
        {
            if (prepareFirst)
            {
                prepared = prepare();
                await WaitForActivationLockAsync(observer, 1, ct, prepared);
                competing = other();
            }
            else
            {
                competing = other();
                await WaitForActivationLockAsync(observer, 1, ct, competing);
                prepared = prepare();
            }
            await WaitForActivationLockAsync(observer, 2, ct, prepared, competing);
        }
        finally { await gate.CommitAsync(); }
        await Task.WhenAll(prepared, competing);
        return (await prepared, await competing);
    }

    private static async Task AssignmentRetirementAssertWinnerAsync(KoratDbContext db, Guid original,
        string reason, string actorId, CancellationToken ct)
    {
        var retired = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == original, ct);
        Assert.Equal(reason, retired.RevocationReason);
        Assert.NotNull(retired.RevokedAt);
        Assert.Null(retired.InvalidationCompletedAt);
        var grant = await db.Grants.AsNoTracking().SingleAsync(g => g.Id == retired.GrantId, ct);
        Assert.Equal(original, grant.MemberActivationId);
        Assert.Equal(GrantStatus.Revoked, grant.Status);
        Assert.Equal(retired.RevokedAt, grant.RevokedAt);
        var audit = await db.AuditEvents.AsNoTracking().SingleAsync(e => e.Action == AuditActions.MemberActivationRevoked, ct);
        Assert.Equal(original.ToString("N"), audit.TargetId);
        Assert.Equal(actorId, audit.ActorId);
        Assert.Equal(original, await db.Set<MemberInvalidationProgress>().Select(i => i.ActivationId).SingleAsync(ct));
    }
}
