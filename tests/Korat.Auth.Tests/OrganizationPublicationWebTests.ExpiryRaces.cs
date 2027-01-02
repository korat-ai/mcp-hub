using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore.Models;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MemberExpiryWaitsForAValidWithdrawalAlreadyCommitting(bool pathExpiresFirst) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, _) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var (original, deadline) = await IssueForExpiryRaceAsync(db, first, member, command, clock, pathExpiresFirst);
            clock.Now = deadline.AddTicks(-10);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;
            await HoldRetirementCommitAsync(db, ct);
            await using var gate = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(21001)", ct);
            var withdrawal = service.DecideRequestAsync(member, command.RequestId, command.ApprovedVersion, "withdraw", ct);
            await WaitForActivationLockAsync(db, 1, ct, withdrawal);

            // The final freshness check passed one PostgreSQL microsecond before expiry.
            // Only now may the worker observe the deadline and the uncommitted original.
            clock.Now = deadline;
            var scan = service.RetireExpiredActivationsAsync(new(), 64, ct);
            await WaitForActivationLockAsync(db, 2, ct, withdrawal, scan);
            await gate.CommitAsync(ct);
            await withdrawal;
            Assert.Equal(0, await scan);
            var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            Assert.Equal("withdrawn", request.Status);
            Assert.Equal(deadline.AddTicks(-10), request.WithdrawnAt);
            await AssertEmployeeRetiredOnceAsync(db, original, "withdrawn");
        });

    [Fact]
    public Task MemberExpiryRetiresAfterTheWithdrawingTransactionMissesItsCommitDeadline() =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, _) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var (original, deadline) = await IssueForExpiryRaceAsync(db, first, member, command, clock, false);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;
            await using var gate = await db.Database.BeginTransactionAsync(ct);
            // This wait occurs before the final request deadline check. The
            // withdrawal owns the request but must roll back all its writes.
            await db.Database.ExecuteSqlRawAsync("""SELECT "Id" FROM "AuditChainHead" FOR UPDATE""", ct);
            var withdrawal = service.DecideRequestAsync(member, command.RequestId, command.ApprovedVersion, "withdraw", ct);
            await WaitForActivationLockAsync(db, 1, ct, withdrawal);
            clock.Now = deadline;
            var scan = service.RetireExpiredActivationsAsync(new(), 64, ct);
            await WaitForActivationLockAsync(db, 2, ct, withdrawal, scan);
            await gate.CommitAsync(ct);
            var failure = await Assert.ThrowsAsync<SharingRejected>(() => withdrawal);
            Assert.Equal(SharingFailure.Conflict, failure.Reason);
            Assert.Equal(1, await scan);
            await AssertMemberExpiryRetiredAsync(db, original, deadline);
            Assert.Equal(Statuses.Revoked, await db.Set<OpenIddictEntityFrameworkCoreToken>().Select(t => t.Status).SingleAsync());
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MemberExpiryRechecksTheOriginalAfterConcurrentReapprovalForTheSameConsumer(bool pathExpiresFirst) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var (original, deadline) = await IssueForExpiryRaceAsync(db, first, member, command, clock, pathExpiresFirst);
            // A different intent permits a second approval without submission
            // itself retiring the first request. Both target the same grant slot.
            var next = await ApproveForActivationAsync(db, service, owner, member,
                FreshActivationConsent(consent, clock) with { Request = consent.Request! with { OfflineAccess = true } }, clock);
            clock.Now = deadline;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;
            await HoldRetirementCommitAsync(db, ct);
            await using var gate = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(21001)", ct);
            var replacement = CommitActivationAsync(second, member, next, ct);
            await WaitForActivationLockAsync(db, 1, ct, replacement);
            var scan = service.RetireExpiredActivationsAsync(new(), 64, ct);
            await WaitForActivationLockAsync(db, 2, ct, replacement, scan);
            await gate.CommitAsync(ct);
            var current = (await replacement).Activation;
            Assert.Equal(0, await scan);
            Assert.Equal(0, await service.RetireExpiredActivationsAsync(new(), 64, ct));
            await AssertEmployeeRetiredOnceAsync(db, original, "expired");

            var grants = await db.Grants.AsNoTracking().ToDictionaryAsync(g => g.Id, ct);
            Assert.NotEqual(original.Id, current.Id);
            Assert.Equal(grants[original.GrantId].ConsumerId, grants[current.GrantId].ConsumerId);
            Assert.Equal(grants[original.GrantId].McpServerId, grants[current.GrantId].McpServerId);
            var (key, saved, _) = await ReadLiveBindingKeyAsync(db, next);
            Assert.Equal(current.Version, saved.Version);
            Assert.NotNull(await ResolveLiveBindingForTestAsync(first, key, ct));
        });

    private static async Task<(MemberActivation Original, DateTimeOffset Deadline)> IssueForExpiryRaceAsync(
        KoratDbContext db, IServiceProvider first, SharingActor member, MemberActivationCommand command,
        ReviewClock clock, bool pathExpiresFirst)
    {
        var deadline = clock.Now.AddSeconds(3);
        if (!pathExpiresFirst)
        {
            // Preserve the 24-hour request and its original receipt without aging out SSO.
            var submitted = deadline.AddHours(-24);
            await db.Database.ExecuteSqlAsync($"""
                UPDATE "MemberServiceRequests" SET "SubmittedAt" = {submitted}, "ExpiresAt" = {deadline}
                WHERE "Id" = {command.RequestId};
                UPDATE "MemberConsentDecisions" SET "DecidedAt" = {submitted}, "ExpiresAt" = {submitted.AddMinutes(5)}
                WHERE "Revision" = (SELECT "ConsentRevision" FROM "MemberServiceRequests" WHERE "Id" = {command.RequestId})
                """);
        }
        var original = (await CommitActivationAsync(first, member, command)).Activation;
        if (pathExpiresFirst)
        {
            // PublicationAuthority currently issues unbounded paths. Exercise a
            // finite historical snapshot without expiring the replacement path.
            Assert.Equal(1, await db.Set<MemberActivation>().Where(a => a.Id == original.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(a => a.PathExpiresAt, deadline)));
        }
        else await DateIssuedAccessAsync(db);
        var token = db.Add(new OpenIddictEntityFrameworkCoreToken
        {
            Id = Guid.NewGuid().ToString(), Subject = member.Identity.User.ToString(),
            Type = TokenTypeHints.AccessToken, Status = Statuses.Valid
        });
        token.Property<string>("AuthorizationId").CurrentValue = original.AuthorizationId;
        token.Property<string>("ApplicationId").CurrentValue = command.Consent.ApplicationId;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var saved = await db.Set<MemberActivation>().AsNoTracking().SingleAsync();
        return (saved, pathExpiresFirst ? saved.PathExpiresAt : saved.ExpiresAt);
    }

    // A transaction-scoped gate in this fresh test database holds the winner
    // at COMMIT, after its ordinary application checks and all staged writes.
    private static Task HoldRetirementCommitAsync(KoratDbContext db, CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION wait_at_retirement_commit() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                PERFORM pg_advisory_xact_lock(21001);
                RETURN NEW;
            END;
            $$;
            CREATE CONSTRAINT TRIGGER wait_at_retirement_commit AFTER UPDATE ON "MemberActivations"
            DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
            WHEN (OLD."RevokedAt" IS NULL AND NEW."RevokedAt" IS NOT NULL)
            EXECUTE FUNCTION wait_at_retirement_commit();
            """, ct);

    private static async Task AssertEmployeeRetiredOnceAsync(KoratDbContext db, MemberActivation original, string reason)
    {
        await AssertRetiredAsync(db, original, reason);
        var audit = await db.AuditEvents.AsNoTracking().SingleAsync(e => e.Action == AuditActions.MemberActivationRevoked);
        Assert.Equal(AuditActorTypes.User, audit.ActorType);
        Assert.Equal(original.AccountId.ToString("N"), audit.ActorId);
        Assert.Equal("sso", audit.AuthKind);
        Assert.Equal(original.Id, await db.Set<MemberInvalidationProgress>().Select(p => p.ActivationId).SingleAsync());
        Assert.Equal(Statuses.Revoked, await db.Set<OpenIddictEntityFrameworkCoreToken>().Select(t => t.Status).SingleAsync());
    }
}
