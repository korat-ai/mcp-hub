using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task InvalidationCompletionPreservesALaterEffectiveRevocationOnAnotherClock() =>
        WithPendingAssignmentRetirementAsync(async (reader, _, _, claim, ct) =>
        {
            await using var db = Database(reader);
            var databases = reader.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            var now = await db.Database.SqlQueryRaw<DateTimeOffset>(
                """SELECT clock_timestamp() AS "Value" """).SingleAsync(ct);
            var closer = RecoveryPublications(databases, new ReviewClock { Now = now.AddMinutes(2) });
            Assert.True(await closer.PrepareMemberInvalidationAsync(claim, ct));
            var worker = RecoveryPublications(databases, new ReviewClock { Now = now.AddMinutes(-2) });
            Assert.True(await worker.TryCompleteMemberInvalidationAsync(claim, ct));
            var after = await db.Database.SqlQueryRaw<DateTimeOffset>(
                """SELECT clock_timestamp() AS "Value" """).SingleAsync(ct);
            var row = await db.Set<MemberActivation>().SingleAsync(ct);
            Assert.True(row.RevokedAt > after);
            Assert.Equal(row.RevokedAt, row.InvalidationCompletedAt);
        });

    [Fact]
    public Task InvalidationCompletionConcurrentWorkersCommitOneProofForZeroOpenings() =>
        WithPendingAssignmentRetirementAsync(async (reader, service, _, claim, ct) =>
        {
            await using var observer = Database(reader);
            var issued = await observer.Set<MemberActivation>().AsNoTracking().SingleAsync(ct);
            var coverage = await observer.Set<MemberOpeningCoverage>().AsNoTracking().SingleAsync(ct);
            Assert.Equal((issued.Id, issued.GrantId, issued.Version),
                (coverage.ActivationId, coverage.GrantId, coverage.ActivationVersion));
            Assert.Equal(0, coverage.HandleCount);
            Assert.False(await observer.Set<MemberHandleIntent>().AnyAsync(ct));
            Assert.False(await service.TryCompleteMemberInvalidationAsync(claim, ct));
            Assert.True(await service.PrepareMemberInvalidationAsync(claim, ct));

            await using var scope = reader.Services.CreateAsyncScope();
            var competitor = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var sameLease = await observer.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync(ct);
            await using var blocker = Database(reader);
            await using var gate = await blocker.Database.BeginTransactionAsync(ct);
            await blocker.Database.ExecuteSqlRawAsync("""SELECT "Id" FROM "AuditChainHead" FOR UPDATE""", ct);
            var first = service.TryCompleteMemberInvalidationAsync(claim, ct);
            Task<bool> second;
            try
            {
                await WaitForActivationLockAsync(observer, 1, ct, first);
                second = competitor.TryCompleteMemberInvalidationAsync(sameLease, ct);
                await WaitForActivationLockAsync(observer, 2, ct, first, second);
            }
            finally { await gate.CommitAsync(); }

            var results = await Task.WhenAll(first, second);
            Assert.Single(results, completed => completed);
            Assert.False(await service.TryCompleteMemberInvalidationAsync(claim, ct));
            await AssertInvalidationCompletionAsync(observer, claim.ActivationId, ct);
        });

    [Fact]
    public Task InvalidationCompletionAbandonsClaimThatExpiresWhileWaitingForAudit() =>
        WithPendingAssignmentRetirementAsync(async (reader, service, queue, claim, ct) =>
        {
            Assert.True(await service.PrepareMemberInvalidationAsync(claim, ct));
            Assert.True(await queue.SaveAsync(claim, TimeSpan.Zero, ct));
            await using var observer = Database(reader);
            await using var blocker = Database(reader);
            await using var gate = await blocker.Database.BeginTransactionAsync(ct);
            await blocker.Database.ExecuteSqlRawAsync("""SELECT "Id" FROM "AuditChainHead" FOR UPDATE""", ct);
            var stale = Assert.IsType<MemberInvalidationProgress>(await queue.ClaimAsync(TimeSpan.FromSeconds(2), ct));
            var before = await ReadPendingCompletionAsync(observer, ct);
            var attempt = service.TryCompleteMemberInvalidationAsync(stale, ct);
            try
            {
                await WaitForActivationLockAsync(observer, 1, ct, attempt);
                await observer.Database.ExecuteSqlAsync($"""
                    SELECT pg_sleep(GREATEST(0, EXTRACT(epoch FROM "DueAt" - clock_timestamp())::double precision))
                    FROM "MemberInvalidationProgress" WHERE "ActivationId" = {stale.ActivationId}
                    """, ct);
                Assert.True(await observer.Database.SqlQuery<bool>($"""
                    SELECT clock_timestamp() >= "DueAt" AS "Value" FROM "MemberInvalidationProgress"
                    WHERE "ActivationId" = {stale.ActivationId}
                    """).SingleAsync(ct));
                Assert.False(attempt.IsCompleted);
            }
            finally { await gate.CommitAsync(); }
            Assert.False(await attempt);
            Assert.Equivalent(before, await ReadPendingCompletionAsync(observer, ct), strict: true);

            var successor = await AssignmentRetirementClaimAsync(reader, stale.ActivationId);
            Assert.NotEqual(stale.ClaimId, successor.ClaimId);
            Assert.False(await service.TryCompleteMemberInvalidationAsync(stale, ct));
            Assert.True(await service.TryCompleteMemberInvalidationAsync(successor, ct));
            await AssertInvalidationCompletionAsync(observer, successor.ActivationId, ct);
        });

    [Fact]
    public Task InvalidationCompletionFailedAuditAtCommitRestoresClaimScheduleAndChain() =>
        WithPendingAssignmentRetirementAsync(async (reader, service, _, claim, ct) =>
        {
            Assert.True(await service.PrepareMemberInvalidationAsync(claim, ct));
            await using var observer = Database(reader);
            var before = await ReadPendingCompletionAsync(observer, ct);
            await observer.Database.ExecuteSqlRawAsync("""
                CREATE FUNCTION reject_completion_audit() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'synthetic completion audit failure'
                        USING ERRCODE = '23514', CONSTRAINT = 'reject_completion_audit';
                END;
                $$;
                CREATE CONSTRAINT TRIGGER reject_completion_audit AFTER INSERT ON "AuditEvents"
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
                WHEN (NEW."Action" = 'organization.member_invalidation_completed') EXECUTE FUNCTION reject_completion_audit();
                """, ct);
            var failure = await Record.ExceptionAsync(() => service.TryCompleteMemberInvalidationAsync(claim, ct));
            Assert.NotNull(failure);
            var cause = Assert.IsType<PostgresException>(failure.GetBaseException());
            Assert.Equal(PostgresErrorCodes.CheckViolation, cause.SqlState);
            Assert.Equal("reject_completion_audit", cause.ConstraintName);
            Assert.Equivalent(before, await ReadPendingCompletionAsync(observer, ct), strict: true);

            await observer.Database.ExecuteSqlRawAsync("DROP FUNCTION reject_completion_audit() CASCADE", ct);
            Assert.True(await service.TryCompleteMemberInvalidationAsync(claim, ct));
            await AssertInvalidationCompletionAsync(observer, claim.ActivationId, ct);
        });

    private static async Task<object> ReadPendingCompletionAsync(KoratDbContext db, CancellationToken ct)
    {
        var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(ct);
        Assert.NotNull(activation.RevokedAt);
        Assert.Null(activation.InvalidationCompletedAt);
        var progress = await db.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync(ct);
        var schedule = await db.Set<MemberInvalidationSchedule>().AsNoTracking().SingleAsync(ct);
        var head = await db.AuditChainHead.AsNoTracking().SingleAsync(ct);
        Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.MemberInvalidationCompleted, ct));
        return new { activation, progress, schedule, head };
    }

    private static async Task AssertInvalidationCompletionAsync(KoratDbContext db, Guid id, CancellationToken ct)
    {
        var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == id, ct);
        Assert.NotNull(activation.RevokedAt);
        Assert.NotNull(activation.InvalidationCompletedAt);
        Assert.True(activation.InvalidationCompletedAt >= activation.RevokedAt);
        Assert.False(await db.Set<MemberInvalidationProgress>().AnyAsync(ct));
        Assert.False(await db.Set<MemberInvalidationSchedule>().AnyAsync(ct));
        var audit = await db.AuditEvents.AsNoTracking().SingleAsync(e => e.Action == AuditActions.MemberInvalidationCompleted, ct);
        Assert.Equal((AuditActorTypes.System, "member-recovery", "member_activation", id.ToString("N"), AuditOutcomes.Success),
            (audit.ActorType, audit.ActorId, audit.TargetType, audit.TargetId, audit.Outcome));
    }
}
