using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    [SkippableFact]
    public Task MemberActionCapacityKeepsAnotherOrganizationMovingUnderRepeatedContention() =>
        WithPostgresAsync(async factory =>
        {
            const int rounds = 24;
            const int ceiling = rounds + 1; // Both admitted, then one winner, then both refused.
            await using var setup = factory.CreateDbContext();
            await setup.Database.MigrateAsync();
            var (one, a) = await AddActionExecutionAsync(setup, "busy-one", 'A');
            var (two, b) = await AddActionExecutionAsync(setup, "busy-two", 'B', organizationId: a.OrganizationId);
            var (peer, other) = await AddActionExecutionAsync(setup, "neighbor", 'C');
            Assert.NotEqual(a.GrantId, b.GrantId);
            Assert.NotEqual(a.OrganizationId, other.OrganizationId);
            await SetStartCeilingAsync(setup, a.OrganizationId, ceiling);
            await SetStartCeilingAsync(setup, other.OrganizationId, rounds);

            await using var first = factory.CreateDbContext();
            await using var second = factory.CreateDbContext();
            await using var neighbor = factory.CreateDbContext();
            await first.Database.OpenConnectionAsync();
            await second.Database.OpenConnectionAsync();
            await neighbor.Database.OpenConnectionAsync();
            var firstPid = ((NpgsqlConnection)first.Database.GetDbConnection()).ProcessID;
            var secondPid = ((NpgsqlConnection)second.Database.GetDbConnection()).ProcessID;
            var retained = new Dictionary<Guid, MemberActionStart>();

            for (var request = 1; request <= rounds; request++)
            {
                // Hold only the busy organization's row. Keep both writers waiting until
                // the peer's commit is visible from this separate connection.
                await using var gate = await setup.Database.BeginTransactionAsync();
                await setup.Database.ExecuteSqlAsync($"""
                    SELECT 1 FROM "MemberActionStartCapacity" WHERE "OrganizationId" = {a.OrganizationId} FOR UPDATE
                    """);
                var left = TryStartAsync(first, one, a, request);
                var right = TryStartAsync(second, two, b, request);
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    // Each writer must wait on this transaction, directly or via its peer.
                    while (!left.IsCompleted && !right.IsCompleted && !await setup.Database.SqlQuery<bool>($"""
                        SELECT pg_backend_pid() = ANY(l || r)
                            AND l && ARRAY[pg_backend_pid(), {secondPid}]
                            AND r && ARRAY[pg_backend_pid(), {firstPid}] AS "Value"
                        FROM (SELECT pg_blocking_pids({firstPid}) AS l, pg_blocking_pids({secondPid}) AS r) AS waits
                        """).SingleAsync(timeout.Token))
                        await Task.Delay(10, timeout.Token);
                    Assert.False(left.IsCompleted);
                    Assert.False(right.IsCompleted);

                    await using var tx = await neighbor.Database.BeginTransactionAsync();
                    await neighbor.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '2s'");
                    neighbor.ChangeTracker.Clear();
                    var start = await AddOutputStartAsync(neighbor, peer, other, request);
                    await tx.CommitAsync();
                    Assert.True(await setup.Set<MemberActionStart>().AnyAsync(s => s.AttemptId == start.AttemptId));
                    retained.Add(start.AttemptId, start);
                    Assert.False(left.IsCompleted);
                    Assert.False(right.IsCompleted);
                }
                finally
                {
                    await gate.RollbackAsync();
                    await Task.WhenAll(left, right);
                }

                var winners = new[] { await left, await right }.OfType<MemberActionStart>().ToArray();
                Assert.Equal(Math.Clamp(ceiling - 2 * (request - 1), 0, 2), winners.Length);
                foreach (var winner in winners) retained.Add(winner.AttemptId, winner);
            }

            await AssertStartFailureAsync(factory, one, a, 1, duplicate: true);
            await AssertStartFailureAsync(factory, peer, other, 1, duplicate: true);
            await AssertCapacityAsync(setup, a.OrganizationId, ceiling, ceiling);
            await AssertCapacityAsync(setup, other.OrganizationId, rounds, rounds);
            foreach (var actual in await setup.Set<MemberActionStart>().AsNoTracking().ToListAsync())
            {
                Assert.True(retained.Remove(actual.AttemptId, out var original));
                Assert.Equivalent(original, actual, strict: true);
            }
            Assert.Empty(retained);

            static async Task<MemberActionStart?> TryStartAsync(KoratDbContext db, MemberHttpExecution execution,
                MemberActionPolicyRecord policy, int request)
            {
                db.ChangeTracker.Clear(); // A refused insert must not be submitted on the next save.
                try
                {
                    return await AddOutputStartAsync(db, execution, policy, request);
                }
                catch (DbUpdateException ex) when (ex.InnerException is PostgresException
                    { SqlState: PostgresErrorCodes.CheckViolation, ConstraintName: "MemberActionStartCapacityExceeded" })
                {
                    return null;
                }
            }
        });
}
