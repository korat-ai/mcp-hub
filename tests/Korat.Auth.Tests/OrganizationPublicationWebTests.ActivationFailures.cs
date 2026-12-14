using System.Data;
using Korat.Cloud.Security.Audit;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OpenIddict.EntityFrameworkCore.Models;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData("audit")]
    [InlineData("grant")]
    [InlineData("commit")]
    public Task MemberActivationDatabaseFailuresLeaveNoPartialCommit(string failure) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            var original = await db.Set<MemberConsentDecision>().AsNoTracking().SingleAsync();
            var head = await db.AuditChainHead.Select(h => h.LastSeq).SingleAsync();
            const string auditConstraint = """
                ALTER TABLE "AuditEvents" ADD CONSTRAINT reject_activation_audit
                CHECK ("Action" <> 'organization.member_activation') NOT VALID
                """;
            const string grantConstraint = """
                ALTER TABLE "Grants" ADD CONSTRAINT reject_activation_grant CHECK ("MemberActivationId" IS NULL) NOT VALID
                """;
            const string deferredConstraint = """
                CREATE FUNCTION reject_activation_commit() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'synthetic commit failure'
                        USING ERRCODE = '23514', CONSTRAINT = 'reject_activation_commit';
                END;
                $$;
                CREATE CONSTRAINT TRIGGER reject_activation_commit AFTER INSERT ON "MemberActivations"
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION reject_activation_commit();
                """;
            switch (failure)
            {
                case "audit": await db.Database.ExecuteSqlRawAsync(auditConstraint); break;
                case "grant": await db.Database.ExecuteSqlRawAsync(grantConstraint); break;
                case "commit": await db.Database.ExecuteSqlRawAsync(deferredConstraint); break;
            }

            var error = await Record.ExceptionAsync(() => CommitActivationAsync(first, member, command));
            Assert.NotNull(error);
            if (failure == "commit") Assert.IsType<PostgresException>(error);
            else Assert.IsType<DbUpdateException>(error);
            var postgres = Assert.IsType<PostgresException>(error.GetBaseException());
            Assert.Equal(PostgresErrorCodes.CheckViolation, postgres.SqlState);
            Assert.Equal($"reject_activation_{failure}", postgres.ConstraintName);
            await using (var verify = second.CreateAsyncScope())
                await AssertNoActivationAsync(verify.ServiceProvider.GetRequiredService<KoratDbContext>(), request, head);

            switch (failure)
            {
                case "audit":
                    await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "AuditEvents" DROP CONSTRAINT reject_activation_audit""");
                    break;
                case "grant":
                    await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "Grants" DROP CONSTRAINT reject_activation_grant""");
                    break;
                case "commit":
                    await db.Database.ExecuteSqlRawAsync("DROP FUNCTION reject_activation_commit() CASCADE");
                    break;
            }
            var fresh = command with { Consent = FreshActivationConsent(consent, clock) };
            var staged = await CommitActivationAsync(second, member, fresh);
            await using var read = first.CreateAsyncScope();
            await AssertActivatedAsync(read.ServiceProvider, owner, member, fresh, request, original, staged);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MemberActivationRechecksExpiryAfterWaitingOnPostgres(bool requestExpires) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var deadline = clock.Now.AddSeconds(4);
            if (requestExpires)
            {
                await db.Database.ExecuteSqlAsync($"""
                    UPDATE "MemberServiceRequests" SET "SubmittedAt" = {deadline.AddHours(-24)}, "ExpiresAt" = {deadline}
                    WHERE "Id" = {command.RequestId}
                    """);
                // Preserve the pin to the original decision when shortening the 24-hour
                // request window. An inconsistent receipt would reject independently.
                await db.Database.ExecuteSqlAsync($"""
                    UPDATE "MemberConsentDecisions" SET "DecidedAt" = {deadline.AddHours(-24)}
                    """);
            }
            else
            {
                command = command with { Consent = command.Consent with { ExpiresAt = deadline } };
            }
            var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            var head = await db.AuditChainHead.Select(h => h.LastSeq).SingleAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var blocker = await db.Database.BeginTransactionAsync(timeout.Token);
            if (requestExpires)
                await db.Database.ExecuteSqlAsync($"""
                    SELECT "Id" FROM "MemberServiceRequests" WHERE "Id" = {request.Id} FOR UPDATE
                    """, timeout.Token);
            else
                await db.Database.ExecuteSqlRawAsync("""SELECT "Id" FROM "AuditChainHead" FOR UPDATE""", timeout.Token);
            var attempt = CommitActivationAsync(first, member, command, timeout.Token);
            await WaitForActivationLockAsync(db, 1, timeout.Token, attempt);
            clock.Now = deadline.AddSeconds(1);
            Assert.True(clock.Now < member.ProofExpiresAt);
            await blocker.CommitAsync(timeout.Token);

            var rejection = await Assert.ThrowsAsync<SharingRejected>(() => attempt);
            Assert.Equal(SharingFailure.Conflict, rejection.Reason);
            await using var verify = second.CreateAsyncScope();
            await AssertNoActivationAsync(verify.ServiceProvider.GetRequiredService<KoratDbContext>(), request, head);
        });

    [Fact]
    public Task MemberActivationCancellationDuringPostgresWaitLeavesTheApprovalAvailable() =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            var original = await db.Set<MemberConsentDecision>().AsNoTracking().SingleAsync();
            var head = await db.AuditChainHead.Select(h => h.LastSeq).SingleAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var cancelAttempt = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            await using var blocker = await db.Database.BeginTransactionAsync(timeout.Token);
            await db.Database.ExecuteSqlRawAsync("""SELECT "Id" FROM "AuditChainHead" FOR UPDATE""", timeout.Token);
            var attempt = CommitActivationAsync(first, member, command, cancelAttempt.Token);
            await WaitForActivationLockAsync(db, 1, timeout.Token, attempt);
            await cancelAttempt.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt);
            Assert.False(timeout.IsCancellationRequested);
            await blocker.CommitAsync(timeout.Token);

            await using var read = first.CreateAsyncScope();
            await AssertNoActivationAsync(read.ServiceProvider.GetRequiredService<KoratDbContext>(), request, head);
            var retry = command with { Consent = FreshActivationConsent(consent, clock) };
            var staged = await CommitActivationAsync(second, member, retry, timeout.Token);
            await AssertActivatedAsync(read.ServiceProvider, owner, member, retry, request, original, staged);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MemberActivationValidatesTheClockAgainAfterTheFinalSave(bool clockMovesBackwards) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            var head = await db.AuditChainHead.Select(h => h.LastSeq).SingleAsync();
            await using var writer = first.CreateAsyncScope();
            var writeDb = writer.ServiceProvider.GetRequiredService<KoratDbContext>();
            await using var tx = await writeDb.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            var staged = await StageActivationAsync(writer.ServiceProvider, member, command);
            await writeDb.SaveChangesAsync();
            Assert.True(await writeDb.Set<MemberActivation>().AnyAsync());
            clock.Now = clockMovesBackwards ? clock.Now.AddSeconds(-1) : command.Consent.ExpiresAt.AddSeconds(1);
            var rejection = await Assert.ThrowsAsync<SharingRejected>(() => staged.ValidateAsync(default));
            Assert.Equal(SharingFailure.Conflict, rejection.Reason);
            await tx.RollbackAsync();

            await using var read = second.CreateAsyncScope();
            await AssertNoActivationAsync(read.ServiceProvider.GetRequiredService<KoratDbContext>(), request, head);
        });

    [Fact]
    public Task MemberActivationCannotRedeemPreviouslyCancelledOAuthIntentWithANewAttemptId() =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var cancellation = command.Consent with
            {
                AttemptId = Guid.NewGuid(), Fingerprint = null, PublicationId = null, Request = null,
            };
            var denied = await service.DecideConsentAsync(member, cancellation, default);
            var receipts = await db.Set<MemberConsentDecision>().AsNoTracking().ToListAsync();
            Assert.False(Assert.Single(receipts, r => r.Revision == denied).Approved);
            var error = await Assert.ThrowsAsync<SharingRejected>(() => CommitActivationAsync(first, member, command));
            Assert.Equal(SharingFailure.Conflict, error.Reason);

            await using var read = second.CreateAsyncScope();
            var verify = read.ServiceProvider.GetRequiredService<KoratDbContext>();
            Assert.False(await verify.Set<MemberActivation>().AnyAsync());
            Assert.False(await verify.AuditEvents.AnyAsync(e => e.Action == AuditActions.MemberActivation));
            Assert.Equal(receipts.Count, await verify.Set<MemberConsentDecision>().CountAsync());
            await NoCredentialsAsync(verify);
        });

    [Theory]
    [InlineData("authorization")]
    [InlineData("grant")]
    [InlineData("consent")]
    [InlineData("request")]
    public Task MemberActivationCannotCommitWithMissingOrChangedSavedEvidence(string evidence) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            var head = await db.AuditChainHead.Select(h => h.LastSeq).SingleAsync();
            await using var scope = first.CreateAsyncScope();
            var writer = scope.ServiceProvider.GetRequiredService<KoratDbContext>();
            await using var tx = await writer.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            var staged = await StageActivationAsync(scope.ServiceProvider, member, command);
            await writer.SaveChangesAsync();
            var affected = evidence switch
            {
                "authorization" => await writer.Set<OpenIddictEntityFrameworkCoreAuthorization>()
                    .Where(a => a.Id == staged.Activation.AuthorizationId).ExecuteDeleteAsync(),
                "grant" => await writer.Grants.Where(g => g.Id == staged.Activation.GrantId)
                    .ExecuteUpdateAsync(x => x.SetProperty(g => g.ConsumerId, "unrelated-test-consumer")),
                "consent" => await writer.Set<MemberConsentDecision>().Where(c => c.Revision == staged.Activation.ConsentRevision)
                    .ExecuteUpdateAsync(x => x.SetProperty(c => c.RequestDigest, new string('E', 64))),
                "request" => await writer.Set<MemberServiceRequest>().Where(r => r.Id == request.Id)
                    .ExecuteUpdateAsync(x => x.SetProperty(r => r.Version, Guid.NewGuid())),
                _ => throw new ArgumentOutOfRangeException(nameof(evidence))
            };
            Assert.Equal(1, affected);
            var error = await Assert.ThrowsAsync<SharingRejected>(() => staged.ValidateAsync(default));
            Assert.Equal(SharingFailure.Conflict, error.Reason);
            await tx.RollbackAsync();

            await using var read = second.CreateAsyncScope();
            await AssertNoActivationAsync(read.ServiceProvider.GetRequiredService<KoratDbContext>(), request, head);
        });
}
