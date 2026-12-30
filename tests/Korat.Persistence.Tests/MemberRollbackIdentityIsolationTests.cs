using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    [SkippableFact]
    public Task MemberActionStartRefusedRollbackPreservesCrossOrganizationIdentities() =>
        WithPostgresAsync(async factory =>
        {
            await using var setup = factory.CreateDbContext();
            await setup.Database.MigrateAsync();
            var (first, firstPolicy) = await AddActionExecutionAsync(setup, "rollback-first", 'A');
            var (other, otherPolicy) = await AddActionExecutionAsync(setup, "rollback-other", 'B');
            Assert.NotEqual(first.OrganizationId, other.OrganizationId);
            Assert.NotEqual(first.SessionId, other.SessionId);
            Assert.NotEqual(firstPolicy.OwnerId, otherPolicy.OwnerId);
            var firstStart = await AddOutputStartAsync(setup, first, firstPolicy, 1, "started");
            var otherStart = await AddOutputStartAsync(setup, other, otherPolicy, 1, "skipped");
            await AssertCapacityAsync(setup, first.OrganizationId, 1, null);
            await AssertCapacityAsync(setup, other.OrganizationId, 1, null);

            // The recorded starts retain their original revisions. Repeated
            // identities must still be rejected under the owners' current policies.
            var firstRevision = await ChangeEnrollmentPolicyAsync(factory, firstPolicy.ActivationId, "restricted");
            // One selected action ("a" and its generation) versus an empty selection.
            var selected = Convert.FromHexString("01000000010000006133221100554477668899AABBCCDDEEFF");
            var otherRevision = await ChangeEnrollmentPolicyAsync(factory, otherPolicy.ActivationId, "restricted", selected);
            var policies = await setup.Set<MemberActionPolicyRecord>().AsNoTracking().ToDictionaryAsync(p => p.ActivationId);
            Assert.Equal(2, policies.Count);
            var firstCurrent = policies[firstPolicy.ActivationId];
            var otherCurrent = policies[otherPolicy.ActivationId];
            Assert.Equal(firstRevision, firstCurrent.Revision);
            Assert.Equal(otherRevision, otherCurrent.Revision);
            Assert.Equal(new byte[4], firstCurrent.Rules);
            Assert.Equal(selected, otherCurrent.Rules);
            Assert.NotEqual(firstCurrent.Stamp, otherCurrent.Stamp);
            var receipts = await setup.Set<MemberActionDecisionReceipt>().AsNoTracking().ToDictionaryAsync(r => r.ActivationId);
            Assert.Equal(2, receipts.Count);
            AssertReceipt(firstStart, firstCurrent);
            AssertReceipt(otherStart, otherCurrent);

            await using (var downgrade = factory.CreateDbContext())
            {
                var failure = await Assert.ThrowsAsync<PostgresException>(() =>
                    downgrade.Database.MigrateAsync(EnrollmentMigration));
                Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
                Assert.Equal("MemberActionStartHistory", failure.ConstraintName);
            }

            // Earlier Down steps can commit before the history guard refuses the
            // next one. At this point the per-organization counters are gone.
            await using var recovered = factory.CreateDbContext();
            Assert.Equal(StartMigration, (await recovered.Database.GetAppliedMigrationsAsync()).Last());
            await AssertHistoryAsync(firstStart, otherStart);
            await RejectRepeatedIdentitiesAsync(2);
            var during = await AddOutputStartAsync(recovered, other, otherCurrent, 2, "started");
            await AssertHistoryAsync(firstStart, otherStart, during);
            await recovered.Database.MigrateAsync();

            await using var current = factory.CreateDbContext();
            Assert.Equal(current.Database.GetMigrations().ToArray(),
                (await current.Database.GetAppliedMigrationsAsync()).ToArray());
            await RejectRepeatedIdentitiesAsync(3);
            await AssertHistoryAsync(firstStart, otherStart, during);

            await AssertCapacityAsync(current, first.OrganizationId, 1, null);
            await AssertCapacityAsync(current, other.OrganizationId, 2, null);

            // A fresh request on the second organization's original execution
            // is legal under its advanced policy, even after the failed inserts.
            var next = await AddOutputStartAsync(current, other, otherCurrent, 3, "started");
            await AssertHistoryAsync(firstStart, otherStart, during, next);
            await AssertCapacityAsync(current, first.OrganizationId, 1, null);
            await AssertCapacityAsync(current, other.OrganizationId, 3, null);

            void AssertReceipt(MemberActionStart start, MemberActionPolicyRecord policy)
            {
                var receipt = receipts[start.ActivationId];
                Assert.Equal((start.OrganizationId, policy.OwnerId, start.GrantId, start.PolicyRevision, policy.Revision),
                    (receipt.OrganizationId, receipt.OwnerId, receipt.GrantId, receipt.PreviousRevision, receipt.Revision));
                Assert.NotEqual(receipt.PreviousRevision, receipt.Revision);
            }

            async Task AssertHistoryAsync(params MemberActionStart[] expected)
            {
                await using var read = factory.CreateDbContext();
                var starts = await read.Set<MemberActionStart>().ToDictionaryAsync(s => s.AttemptId);
                Assert.Equal(expected.Length, starts.Count);
                foreach (var start in expected)
                    Assert.Equivalent(start, starts[start.AttemptId], strict: true);

                var actualReceipts = await read.Set<MemberActionDecisionReceipt>().ToDictionaryAsync(r => r.ActivationId);
                Assert.Equal(receipts.Count, actualReceipts.Count);
                foreach (var (activation, receipt) in receipts)
                    Assert.Equivalent(receipt, actualReceipts[activation], strict: true);

                var actualPolicies = await read.Set<MemberActionPolicyRecord>().ToDictionaryAsync(p => p.ActivationId);
                Assert.Equal(policies.Count, actualPolicies.Count);
                foreach (var (activation, policy) in policies)
                {
                    Assert.Equivalent(policy, actualPolicies[activation], strict: true);
                    Assert.Equal(policy.Rules, actualPolicies[activation].Rules);
                }
            }

            async Task RejectRepeatedIdentitiesAsync(long nextRequest)
            {
                // Only one identity is reused per insertion. Both executions
                // still match their own activation, grant and current policy.
                await RejectRepeatedStartAsync(other, otherCurrent, nextRequest, "PK_MemberActionStarts", attempt: firstStart.AttemptId);
                await RejectRepeatedStartAsync(other, otherCurrent, nextRequest, "IX_MemberActionStarts_ReservationId",
                    reservation: firstStart.ReservationId);
                await RejectRepeatedStartAsync(first, firstCurrent, firstStart.RequestId, "IX_MemberActionStarts_SessionId_RequestId");
                await RejectRepeatedStartAsync(other, otherCurrent, otherStart.RequestId, "IX_MemberActionStarts_SessionId_RequestId");
            }

            async Task RejectRepeatedStartAsync(MemberHttpExecution execution, MemberActionPolicyRecord policy, long request,
                string constraint, Guid? attempt = null, Guid? reservation = null)
            {
                await using var retry = factory.CreateDbContext();
                retry.Add(new MemberActionStart
                {
                    AttemptId = attempt ?? Guid.NewGuid(), ReservationId = reservation ?? Guid.NewGuid(),
                    ActivationId = policy.ActivationId, ActivationVersion = policy.ActivationVersion,
                    GrantId = policy.GrantId, OrganizationId = policy.OrganizationId, PolicyRevision = policy.Revision,
                    SessionId = execution.SessionId, ExecutionId = execution.ExecutionId, RequestId = request,
                    ReservedAt = Now
                });
                var failure = await Assert.ThrowsAsync<DbUpdateException>(() => retry.SaveChangesAsync());
                var error = Assert.IsType<PostgresException>(failure.InnerException);
                Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
                Assert.Equal(constraint, error.ConstraintName);
            }
        });
}
