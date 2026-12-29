using System.Text;
using Microsoft.EntityFrameworkCore;
using Npgsql;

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

    // Count populated scalar fields in the fixtures independently of the SQL projection.
    private static long FieldBytes(object row) => row.GetType().GetProperties().Sum(p => p.GetValue(row) switch
    {
        null => 0L,
        Guid => 16L,
        DateTimeOffset or long => 8L,
        bool => 1L,
        string text => Encoding.UTF8.GetByteCount(text),
        _ => throw new InvalidOperationException($"Missing field size for {p.Name}")
    });

    private sealed record HistorySize(bool Present, long Starts = 0, long StartBytes = 0,
        long Outputs = 0, long OutputBytes = 0, long Transfers = 0, long TransferBytes = 0,
        long HttpWrites = 0, long HttpWriteBytes = 0, long OtherHttpWrites = 0, long OtherHttpWriteBytes = 0);

    private static async Task<HistorySize?> ReadHistorySizeAsync(KoratDbContext db, Guid org)
    {
        using var resource = typeof(MemberActivationStorageTests).Assembly
            .GetManifestResourceStream("Employee.action-history-size.sql");
        Assert.NotNull(resource);
        using var source = new StreamReader(resource);
        var sql = await source.ReadToEndAsync();
        Assert.Contains("BEGIN READ ONLY;", sql);
        Assert.EndsWith("ROLLBACK;", sql.TrimEnd());
        const string input = ":'organization_id'";
        Assert.Contains(input, sql);
        var before = await CompletionDatabaseClockAsync(db);
        HistorySize? result = null;
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var command = new NpgsqlCommand(sql.Replace(input, "@org", StringComparison.Ordinal),
                (NpgsqlConnection)db.Database.GetDbConnection());
            command.Parameters.AddWithValue("org", org);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.Equal(new[] { "as_of", "organization_present", "starts", "start_bytes", "outputs",
                "output_bytes", "transfers", "transfer_bytes", "http_writes", "http_write_bytes",
                "other_http_writes", "other_http_write_bytes" },
                Enumerable.Range(0, reader.FieldCount).Select(reader.GetName));
            if (await reader.ReadAsync())
            {
                Assert.True(reader.GetFieldValue<DateTimeOffset>(0) >= before);
                result = new(reader.GetBoolean(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4),
                    reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8), reader.GetInt64(9),
                    reader.GetInt64(10), reader.GetInt64(11));
                Assert.False(await reader.ReadAsync());
            }
            Assert.False(await reader.NextResultAsync());
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
        return result;
    }
}
