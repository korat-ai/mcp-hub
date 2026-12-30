using Microsoft.EntityFrameworkCore;
using Npgsql;
using static Korat.Persistence.Tests.MemberActionHistorySizeReader;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    [SkippableFact]
    public Task MemberActionHistorySizeTracksOneOrganizationAcrossRevocation() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var (execution, policy) = await AddActionExecutionAsync(db, "history-owner", 'A');
            var org = policy.OrganizationId;
            var empty = Guid.NewGuid();
            AddInventoryOrganization(db, empty);
            await db.SaveChangesAsync();
            Assert.Null(await ReadHistorySizeAsync(db, Guid.Empty));
            Assert.Null(await ReadHistorySizeAsync(db, Guid.NewGuid()));
            Assert.Equal(new HistorySize(true), await ReadHistorySizeAsync(db, empty));
            Assert.Equal(new HistorySize(false), await ReadHistorySizeAsync(db, org));

            var activation = await db.Set<MemberActivation>().SingleAsync();
            var opening = await AddHistoryWriteOpeningAsync(db, activation, 'B');
            Assert.False(await db.Set<MemberBackendIntent>().AnyAsync(b => b.Handle == opening.Handle));
            Assert.False(await db.Set<MemberActionStart>().AnyAsync());
            var ordinary = new MemberResponseWrite
            {
                Handle = opening.Handle, AttemptId = Guid.NewGuid(), ActivationId = opening.ActivationId,
                ActivationVersion = opening.ActivationVersion, GrantId = opening.GrantId,
                ConsumerId = opening.ConsumerId, Stamp = opening.Stamp, ReservedAt = Now
            };
            db.Add(ordinary);
            await db.SaveChangesAsync();
            var expected = new HistorySize(false, OtherHttpWrites: 1, OtherHttpWriteBytes: FieldBytes(ordinary));
            Assert.Equal(expected, await ReadHistorySizeAsync(db, org));

            var pending = await AddOutputStartAsync(db, execution, policy, 1, "pending");
            expected = expected with { Starts = 1, StartBytes = FieldBytes(pending) };
            Assert.Equal(expected, await ReadHistorySizeAsync(db, org));
            var grant = await db.Grants.SingleAsync();
            Revoke(activation, grant);
            activation.Version = Guid.NewGuid();
            await db.SaveChangesAsync();
            Assert.NotEqual(pending.ActivationVersion, activation.Version);
            Assert.Equal(expected, await ReadHistorySizeAsync(db, org));
            var replacement = AddActivation(db, "history-owner", organizationId: org);
            await SetInventoryLifetimeAsync(db, replacement.Activation);
            Assert.Equal(expected, await ReadHistorySizeAsync(db, org));
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                UPDATE "MemberResponseWrites" SET "ConfirmedAt" = {Now.AddMinutes(3)}
                WHERE "Handle" = {ordinary.Handle} AND "AttemptId" = {ordinary.AttemptId}
                """));
            var confirmed = await db.Set<MemberResponseWrite>().AsNoTracking()
                .SingleAsync(w => w.Handle == ordinary.Handle && w.AttemptId == ordinary.AttemptId);
            Assert.NotNull(confirmed.ConfirmedAt);
            Assert.Equal(8L, FieldBytes(confirmed) - FieldBytes(ordinary));
            expected = expected with { OtherHttpWriteBytes = FieldBytes(confirmed) };
            Assert.Equal(expected, await ReadHistorySizeAsync(db, org));
            Assert.True(await MemberActionStart.HasPendingAsync(db, pending.ActivationId, pending.GrantId, default));
            Assert.Equal(new HistorySize(true), await ReadHistorySizeAsync(db, empty));
        });

    [SkippableFact]
    public Task MemberActionHistorySizeCountsOnlyLinkedTransfersAndHttpWrites() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var route = await ActionTransfer.CreateAsync(db, 'A');
            var org = route.Start.OrganizationId;
            AddInventoryOrganization(db, org);
            await db.SaveChangesAsync();
            var other = await AddHistoryWriteOpeningAsync(db, await db.Set<MemberActivation>().SingleAsync(), 'B');
            Assert.False(await db.Set<MemberBackendIntent>().AnyAsync(b => b.Handle == other.Handle));

            // The same opening also carries an ordinary transfer, with no action.
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "MemberTransferAttempts" ("AttemptId", "Handle", "ReceiverId", "SessionId", "ReservedAt")
                VALUES ({Guid.NewGuid()}, {route.Handle}, {route.Receiver}, {route.Start.SessionId}, {Now})
                """);
            await route.PublishAsync(db);
            var pair = new HttpOutput(route, Guid.NewGuid());
            await CheckAsync(1, false);
            await ReachHttpAsync(pair);
            await CheckAsync(3, true);

            // One unrelated write has the same ID. A second has the same handle and time.
            var elsewhere = pair with { Route = route with { Handle = other.Handle } };
            var ordinary = pair with { WriteId = Guid.NewGuid() };
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(elsewhere.Write));
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(ordinary.Write));
            Assert.Equal(3, await db.Set<MemberResponseWrite>().CountAsync());
            await CheckAsync(3, true, elsewhere, ordinary);

            // Both companies now have the same request number and all three stages.
            // Only the first company's HTTP reservation will be confirmed.
            var peer = await ActionTransfer.CreateAsync(db, 'C');
            Assert.NotEqual(org, peer.Start.OrganizationId);
            Assert.Equal(route.Start.RequestId, peer.Start.RequestId);
            AddInventoryOrganization(db, peer.Start.OrganizationId);
            await db.SaveChangesAsync();
            await peer.PublishAsync(db);
            var peerPair = new HttpOutput(peer, Guid.NewGuid());
            await ReachHttpAsync(peerPair);
            var peerOrdinary = new HttpOutput(peer, pair.WriteId);
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(peerOrdinary.Write));
            var peerStages = await db.Set<MemberActionOutput>().AsNoTracking()
                .Where(o => o.AttemptId == peer.Start.AttemptId).ToArrayAsync();
            var peerTransfer = await db.Set<MemberTransferAttempt>().AsNoTracking()
                .SingleAsync(t => t.AttemptId == peer.Transfer);
            Assert.Equal(3, peerStages.Length);
            var peerBefore = new HistorySize(true, 1, FieldBytes(peer.Start), 3, peerStages.Sum(FieldBytes),
                1, FieldBytes(peerTransfer), 1, await WriteBytesAsync(peerPair), 1, await WriteBytesAsync(peerOrdinary));
            Assert.Equal(peerBefore, await ReadHistorySizeAsync(db, peer.Start.OrganizationId));
            await CheckAsync(3, true, elsewhere, ordinary);
            await route.ProgressAsync(db, "http", "invoked");
            await route.ProgressAsync(db, "http", "returned");
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(pair.Confirm));
            await CheckAsync(3, true, elsewhere, ordinary);
            var beforeConfirmation = await WriteBytesAsync(elsewhere);
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(elsewhere.Confirm));
            Assert.Equal(8L, await WriteBytesAsync(elsewhere) - beforeConfirmation);
            await CheckAsync(3, true, elsewhere, ordinary);
            Assert.Equal(peerBefore, await ReadHistorySizeAsync(db, peer.Start.OrganizationId));

            async Task ReachHttpAsync(HttpOutput response)
            {
                var source = response.Route;
                await source.ProgressAsync(db, "publication", "invoked");
                Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(source.Claim));
                Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(source.Output("receiver")));
                await source.ProgressAsync(db, "receiver", "invoked");
                await source.ProgressAsync(db, "receiver", "returned");
                Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(source.Finish(false)));
                await source.ProgressAsync(db, "publication", "returned");
                await response.ReserveAsync(db);
            }

            async Task<long> WriteBytesAsync(HttpOutput response) => FieldBytes(await db.Set<MemberResponseWrite>()
                .AsNoTracking().SingleAsync(w => w.Handle == response.Route.Handle && w.AttemptId == response.WriteId));

            async Task CheckAsync(int outputs, bool written, params HttpOutput[] otherWrites)
            {
                var stages = await db.Set<MemberActionOutput>().AsNoTracking()
                    .Where(o => o.AttemptId == route.Start.AttemptId).ToArrayAsync();
                var transfer = await db.Set<MemberTransferAttempt>().AsNoTracking()
                    .SingleAsync(t => t.AttemptId == route.Transfer);
                Assert.Equal(outputs, stages.Length);
                var writeBytes = written ? await WriteBytesAsync(pair) : 0;
                var otherBytes = 0L;
                foreach (var response in otherWrites)
                    otherBytes += await WriteBytesAsync(response);
                Assert.Equal(new HistorySize(true, 1, FieldBytes(route.Start), outputs, stages.Sum(FieldBytes),
                    1, FieldBytes(transfer), written ? 1 : 0, writeBytes, otherWrites.LongLength, otherBytes),
                    await ReadHistorySizeAsync(db, org));
            }
        });

    [SkippableFact]
    public Task MemberActionHistorySizeMeasuresIndependentRequestGrowth() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var (execution, policy) = await AddActionExecutionAsync(db, "history-busy", 'A');
            var (peer, peerPolicy) = await AddActionExecutionAsync(db, "history-quiet", 'B');
            Assert.NotEqual(policy.OrganizationId, peerPolicy.OrganizationId);
            AddInventoryOrganization(db, policy.OrganizationId);
            AddInventoryOrganization(db, peerPolicy.OrganizationId);
            await db.SaveChangesAsync();
            var first = await AddOutputStartAsync(db, execution, policy, 1);
            var quiet = await AddOutputStartAsync(db, peer, peerPolicy, 1, "uncertain");
            var peerSize = new HistorySize(true, 1, FieldBytes(quiet));
            Assert.Equal(peerSize, await ReadHistorySizeAsync(db, peerPolicy.OrganizationId));
            var expected = new HistorySize(true, 1, FieldBytes(first));
            Assert.Equal(expected, await ReadHistorySizeAsync(db, policy.OrganizationId));

            for (var request = 2; request <= 17; request++)
            {
                var start = await AddOutputStartAsync(db, execution, policy, request);
                var output = await AddInventoryLocalOutputAsync(db, start, Now);
                output.State = "skipped";
                output.FinishedAt = Now;
                await db.SaveChangesAsync();
                expected = expected with
                {
                    Starts = expected.Starts + 1, StartBytes = expected.StartBytes + FieldBytes(start),
                    Outputs = expected.Outputs + 1, OutputBytes = expected.OutputBytes + FieldBytes(output)
                };
            }
            Assert.Equal(expected, await ReadHistorySizeAsync(db, policy.OrganizationId));
            Assert.Equal(peerSize, await ReadHistorySizeAsync(db, peerPolicy.OrganizationId));
        });

    [SkippableFact]
    public Task MemberActionHistorySizePreservesOrdinaryWriteReceiptsOnRetry() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var owner = AddActivation(db, "history-writer");
            var peer = AddActivation(db, "history-peer-writer");
            var legacy = AddActivation(db, "history-legacy-writer");
            Assert.NotEqual(owner.OrganizationId, peer.OrganizationId);
            AddInventoryOrganization(db, owner.OrganizationId);
            AddInventoryOrganization(db, peer.OrganizationId);
            AddInventoryOrganization(db, legacy.OrganizationId);
            await db.SaveChangesAsync();
            var opening = await AddHistoryWriteOpeningAsync(db, owner.Activation, 'A');
            var other = await AddHistoryWriteOpeningAsync(db, peer.Activation, 'B');
            // A writer from before coverage was introduced can leave an opening without a marker.
            var uncovered = HandleIntent(legacy.Activation, 'C');
            db.Add(uncovered);
            await db.SaveChangesAsync();

            var attempt = Guid.NewGuid();
            var original = Write(opening, attempt);
            var next = Write(opening, Guid.NewGuid());
            var independent = Write(other, attempt);
            await CheckAsync(owner.OrganizationId, opening);
            await CheckAsync(peer.OrganizationId, other);
            Assert.Equal(new HistorySize(true), await ReadHistorySizeAsync(db, legacy.OrganizationId));
            Assert.False(await db.Set<MemberResponseCoverage>().AnyAsync(c => c.Handle == uncovered.Handle));

            await InsertAsync(original);
            await CheckAsync(owner.OrganizationId, opening, (original, null));
            await CheckAsync(peer.OrganizationId, other);
            await CheckDuplicateAsync(original);
            await CheckAsync(owner.OrganizationId, opening, (original, null));

            await InsertAsync(next);
            await InsertAsync(independent);
            await CheckAsync(owner.OrganizationId, opening, (original, null), (next, null));
            await CheckAsync(peer.OrganizationId, other, (independent, null));

            var returned = Now.AddMinutes(1);
            Assert.Equal(1, await ConfirmAsync(original, returned));
            await CheckAsync(owner.OrganizationId, opening, (original, returned), (next, null));
            await CheckAsync(peer.OrganizationId, other, (independent, null));
            Assert.Equal(0, await ConfirmAsync(original, returned.AddMinutes(1)));
            await CheckDuplicateAsync(original);
            await CheckAsync(owner.OrganizationId, opening, (original, returned), (next, null));
            await CheckAsync(peer.OrganizationId, other, (independent, null));

            var peerReturned = returned.AddMinutes(2);
            Assert.Equal(1, await ConfirmAsync(independent, peerReturned));
            await CheckAsync(peer.OrganizationId, other, (independent, peerReturned));
            await CheckAsync(owner.OrganizationId, opening, (original, returned), (next, null));
            Assert.Equal(new HistorySize(true), await ReadHistorySizeAsync(db, legacy.OrganizationId));
            Assert.False(await db.Set<MemberResponseCoverage>().AnyAsync(c => c.Handle == uncovered.Handle));

            // Exercise the same persistence operations used by ordinary response admission
            // and confirmation, with fresh contexts. A duplicate insert is a conflict,
            // and confirmation only updates the original, still-pending receipt.
            async Task InsertAsync(MemberResponseWrite write)
            {
                await using var writer = factory.CreateDbContext();
                writer.Add(write);
                await writer.SaveChangesAsync();
            }

            async Task CheckDuplicateAsync(MemberResponseWrite write)
            {
                var error = await Assert.ThrowsAsync<DbUpdateException>(() => InsertAsync(write));
                var conflict = Assert.IsType<PostgresException>(error.InnerException);
                Assert.Equal(PostgresErrorCodes.UniqueViolation, conflict.SqlState);
                Assert.Equal("PK_MemberResponseWrites", conflict.ConstraintName);
            }

            async Task<int> ConfirmAsync(MemberResponseWrite write, DateTimeOffset time)
            {
                await using var writer = factory.CreateDbContext();
                return await writer.Set<MemberResponseWrite>().Where(w =>
                    w.Handle == write.Handle && w.AttemptId == write.AttemptId &&
                    w.ActivationId == write.ActivationId && w.ActivationVersion == write.ActivationVersion &&
                    w.GrantId == write.GrantId && w.ConsumerId == write.ConsumerId &&
                    w.Stamp == write.Stamp && w.ReservedAt == write.ReservedAt && w.ConfirmedAt == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(w => w.ConfirmedAt, time));
            }

            async Task CheckAsync(Guid org, MemberHandleIntent handle,
                params (MemberResponseWrite Write, DateTimeOffset? Confirmed)[] expected)
            {
                await using var witness = factory.CreateDbContext();
                var rows = await witness.Set<MemberResponseWrite>().AsNoTracking()
                    .Where(w => w.Handle == handle.Handle).ToArrayAsync();
                Assert.Equal(expected.Length, rows.Length);
                Assert.Equal(expected.LongLength, await witness.Set<MemberResponseCoverage>()
                    .Where(c => c.Handle == handle.Handle).Select(c => c.AttemptCount).SingleAsync());
                foreach (var (write, confirmed) in expected)
                {
                    var retained = Assert.Single(rows, w => w.AttemptId == write.AttemptId);
                    Assert.Equal((write.Handle, write.AttemptId, write.ActivationId, write.ActivationVersion,
                            write.GrantId, write.ConsumerId, write.Stamp, write.ReservedAt, confirmed),
                        (retained.Handle, retained.AttemptId, retained.ActivationId, retained.ActivationVersion,
                            retained.GrantId, retained.ConsumerId, retained.Stamp, retained.ReservedAt, retained.ConfirmedAt));
                    Assert.Equal(FieldBytes(write) + (confirmed.HasValue ? 8L : 0L), FieldBytes(retained));
                }
                var bytes = expected.Sum(entry => FieldBytes(entry.Write) + (entry.Confirmed.HasValue ? 8L : 0L));
                Assert.Equal(new HistorySize(true, OtherHttpWrites: expected.LongLength, OtherHttpWriteBytes: bytes),
                    await ReadHistorySizeAsync(witness, org));
            }

            static MemberResponseWrite Write(MemberHandleIntent handle, Guid attempt) => new()
            {
                Handle = handle.Handle, AttemptId = attempt, ActivationId = handle.ActivationId,
                ActivationVersion = handle.ActivationVersion, GrantId = handle.GrantId,
                ConsumerId = handle.ConsumerId, Stamp = handle.Stamp, ReservedAt = Now
            };
        });

    private static async Task<MemberHandleIntent> AddHistoryWriteOpeningAsync(KoratDbContext db,
        MemberActivation activation, char digit)
    {
        var opening = HandleIntent(activation, digit);
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "MemberResponseCoverages" ("Handle", "AttemptCount") VALUES ({opening.Handle}, 0)
            """);
        db.Add(opening);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return opening;
    }
}
