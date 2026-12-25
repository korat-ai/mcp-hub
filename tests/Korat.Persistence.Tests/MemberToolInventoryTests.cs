using System.Text;
using Korat.Domain;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    [SkippableFact]
    public Task MemberToolInventoryCountsSlotsAndEndedActivations() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var organization = Guid.NewGuid();
            AddInventoryOrganization(db, organization);
            var dbNow = await CompletionDatabaseClockAsync(db);
            var issued = dbNow.AddDays(-2) < Now ? dbNow.AddDays(-2) : Now;
            var future = dbNow.AddDays(1);
            var past = dbNow.AddDays(-1);

            (MemberActivation Activation, GrantRecord Grant, Guid OrganizationId) Scope(
                string service, bool expired = false, bool pathExpired = false)
            {
                var scope = AddActivation(db, service, organizationId: organization);
                // AddActivation uses a fixed date. Choose lifetimes on either side of the database clock.
                var activation = db.Entry(scope.Activation);
                activation.Property(a => a.IssuedAt).CurrentValue = issued;
                activation.Property(a => a.ExpiresAt).CurrentValue = expired ? past : future;
                activation.Property(a => a.PathExpiresAt).CurrentValue = pathExpired ? past : future;
                return scope;
            }

            var activeCurrent = Scope("current");
            var activePending = Scope("pending");
            var activeUnavailable = Scope("unavailable");
            var activationRevoked = Scope("activation-revoked");
            var grantRevokedAt = Scope("grant-revoked-at");
            var grantRevokedStatus = Scope("grant-revoked-status");
            var expired = Scope("expired", expired: true);
            var pathExpired = Scope("path-expired", pathExpired: true);
            var overlap = Scope("overlap", expired: true, pathExpired: true);
            await db.SaveChangesAsync();

            var completed = InventoryObservation(activeCurrent, "pending", current: 3, previous: 2);
            var pending = InventoryObservation(activePending, "pending", current: 4, previous: 1);
            var revoked = InventoryObservation(activationRevoked, "pending", current: 5, previous: 2);
            var unavailable = InventoryObservation(grantRevokedAt, "pending", current: 6);
            db.AddRange(completed, pending, revoked, unavailable,
                InventoryObservation(activeUnavailable, "unavailable"),
                InventoryObservation(grantRevokedStatus, "current", current: 7, previous: 3),
                InventoryObservation(expired, "pending"),
                InventoryObservation(pathExpired, "unavailable", current: 8, previous: 4),
                InventoryObservation(overlap, "current", current: 9, previous: 5));
            await db.SaveChangesAsync();

            // The real completion trigger timestamps accepted pending -> current updates.
            // A later unavailable result can retain the last completion and both historical slots.
            completed.Status = unavailable.Status = "current";
            await db.SaveChangesAsync();
            unavailable.Status = "unavailable";
            activationRevoked.Activation.RevokedAt = issued.AddMinutes(1);
            activationRevoked.Activation.RevocationReason = "withdrawn";
            activationRevoked.Activation.Version = Guid.NewGuid();
            grantRevokedAt.Grant.RevokedAt = issued.AddMinutes(1);
            grantRevokedStatus.Grant.Status = GrantStatus.Revoked;
            Revoke(overlap.Activation, overlap.Grant);
            overlap.Activation.Version = Guid.NewGuid();
            await db.SaveChangesAsync();
            Assert.NotEqual(revoked.ActivationVersion, activationRevoked.Activation.Version);
            Assert.NotNull(completed.LastCompletedAt);
            Assert.NotNull(unavailable.LastCompletedAt);
            Assert.Null(pending.LastCompletedAt);

            Assert.Equal(new Inventory(true, ObservationRows: 9, CurrentCount: 7, CurrentBytes: 42,
                PreviousCount: 6, PreviousBytes: 17, EndedRows: 6, EndedCurrentCount: 5, EndedCurrentBytes: 35,
                EndedPreviousCount: 4, EndedPreviousBytes: 14, UndatedCurrentCount: 7, UndatedCurrentBytes: 42,
                UndatedPreviousCount: 6, UndatedPreviousBytes: 17),
                await ReadInventoryAsync(db, organization));
        });

    [SkippableFact]
    public Task MemberToolInventoryScopesMismatchesAndDistinguishesEmptyFromUnknown() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var owner = Guid.NewGuid();
            var copied = Guid.NewGuid();
            var empty = Guid.NewGuid();
            var history = Guid.NewGuid();
            var historyWithoutEvidence = Guid.NewGuid();
            foreach (var organization in new[] { owner, copied, empty, Guid.Empty })
                AddInventoryOrganization(db, organization);

            var first = AddActivation(db, "owner", revoked: true, organizationId: owner);
            var mismatch = AddActivation(db, "mismatched", revoked: true, organizationId: owner);
            var second = AddActivation(db, "copied-target", revoked: true, organizationId: copied);
            var historical = AddActivation(db, "historical", revoked: true, organizationId: history);
            AddActivation(db, "historical-no-evidence", revoked: true, organizationId: historyWithoutEvidence);
            await db.SaveChangesAsync();
            var corrupted = InventoryObservation(mismatch, "current", current: 77, previous: 33);
            var historicalHandle = HandleIntent(historical.Activation, 'D');
            var historicalSession = SessionId.New().Value;
            db.AddRange(corrupted, InventoryObservation(first, "current", current: 2),
                InventoryObservation(second, "current", current: 3),
                InventoryObservation(historical, "unavailable", current: 4, previous: 1),
                new MemberToolReadHead { ActivationId = mismatch.Activation.Id, GrantId = mismatch.Grant.Id,
                    Revision = Guid.NewGuid() },
                historicalHandle, BackendIntent(historicalHandle.Handle, historicalSession),
                new MemberSessionReceipt { SessionId = historicalSession, Sealed = true });
            await db.SaveChangesAsync();
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                UPDATE "MemberToolObservations" SET "OrganizationId" = {copied}
                WHERE "ActivationId" = {mismatch.Activation.Id}
                """));

            var expectedOwner = new Inventory(true, ScopeMismatches: 1, ObservationRows: 1, CurrentCount: 1,
                CurrentBytes: 2, EndedRows: 1, EndedCurrentCount: 1, EndedCurrentBytes: 2, ReadHeads: 1,
                UndatedCurrentCount: 1, UndatedCurrentBytes: 2);
            Assert.Equal(await WithMetadataSizesAsync(db, expectedOwner, [mismatch.Activation.Id], []),
                await ReadInventoryAsync(db, owner));
            Assert.Equal(new Inventory(true, ObservationRows: 1, CurrentCount: 1, CurrentBytes: 3,
                EndedRows: 1, EndedCurrentCount: 1, EndedCurrentBytes: 3,
                UndatedCurrentCount: 1, UndatedCurrentBytes: 3), await ReadInventoryAsync(db, copied));
            Assert.Equal(new Inventory(true), await ReadInventoryAsync(db, empty));
            var expectedHistory = new Inventory(false, ObservationRows: 1, CurrentCount: 1, CurrentBytes: 4,
                PreviousCount: 1, PreviousBytes: 1, EndedRows: 1, EndedCurrentCount: 1, EndedCurrentBytes: 4,
                EndedPreviousCount: 1, EndedPreviousBytes: 1, UndatedCurrentCount: 1, UndatedCurrentBytes: 4,
                UndatedPreviousCount: 1, UndatedPreviousBytes: 1, SessionReceipts: 1);
            Assert.Equal(await WithMetadataSizesAsync(db, expectedHistory, [], [historicalSession]),
                await ReadInventoryAsync(db, history));
            Assert.Equal(new Inventory(false), await ReadInventoryAsync(db, historyWithoutEvidence));
            Assert.Null(await ReadInventoryAsync(db, Guid.NewGuid()));
            Assert.Null(await ReadInventoryAsync(db, Guid.Empty));
        });

    [SkippableFact]
    public Task MemberToolInventoryTracksIndependentSlotAgesAcrossReadsAndScopes() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var organization = Guid.NewGuid();
            var other = Guid.NewGuid();
            AddInventoryOrganization(db, organization);
            AddInventoryOrganization(db, other);
            var firstScope = AddActivation(db, "first", revoked: true, organizationId: organization);
            var secondScope = AddActivation(db, "second", revoked: true, organizationId: organization);
            var legacyScope = AddActivation(db, "legacy", revoked: true, organizationId: organization);
            var mixedScope = AddActivation(db, "mixed", revoked: true, organizationId: organization);
            var emptyScope = AddActivation(db, "empty", revoked: true, organizationId: organization);
            var mismatchScope = AddActivation(db, "mismatch", revoked: true, organizationId: organization);
            var foreignScope = AddActivation(db, "foreign", revoked: true, organizationId: other);
            await db.SaveChangesAsync();

            var first = InventoryObservation(firstScope, "pending");
            var second = InventoryObservation(secondScope, "pending");
            var mixed = InventoryObservation(mixedScope, "current", current: 6, previous: 1);
            var mismatch = InventoryObservation(mismatchScope, "pending");
            var foreign = InventoryObservation(foreignScope, "pending");
            db.AddRange(first, second, mixed, mismatch, foreign,
                InventoryObservation(legacyScope, "current", current: 11, previous: 4),
                InventoryObservation(emptyScope, "pending"));
            await db.SaveChangesAsync();

            // Neither foreign nor mismatched payloads should determine the owner's oldest date.
            var foreignPrevious = await ReplaceAsync(foreign, 17);
            var foreignCurrent = await ReplaceAsync(foreign, 19);
            // The report must exclude a mismatched row even if its local capture metadata looks valid.
            db.Entry(mismatch).Property(o => o.OrganizationId).CurrentValue = other;
            await db.SaveChangesAsync();
            await ReplaceAsync(mismatch, 23);
            await ReplaceAsync(mismatch, 29);

            // Reverse the replacement order. Compute the minima separately even if wall-clock readings tie.
            var firstPrevious = await ReplaceAsync(first, 2);
            var secondPrevious = await ReplaceAsync(second, 3);
            var secondCurrent = await ReplaceAsync(second, 7);
            var firstCurrent = await ReplaceAsync(first, 5);
            var mixedCurrent = await ReplaceAsync(mixed, 13);
            var oldestPrevious = new[] { firstPrevious, secondPrevious }.Min();
            var oldestCurrent = new[] { firstCurrent, secondCurrent, mixedCurrent }.Min();

            await BeginAsync(first);
            var beforeRepeat = await CompletionDatabaseClockAsync(db);
            first.Status = "current";
            first.CanCompare = false;
            await db.SaveChangesAsync();
            AssertCompletionInstant(first, beforeRepeat, await CompletionDatabaseClockAsync(db));
            Assert.Equal(firstCurrent, first.SnapshotCapturedAt);
            Assert.Equal(firstPrevious, first.PreviousCapturedAt);
            first.Status = "unavailable";
            first.Revision = Guid.NewGuid();
            await db.SaveChangesAsync();
            await BeginAsync(second);

            Assert.Equal(new Inventory(true, ScopeMismatches: 1, ObservationRows: 5,
                CurrentCount: 4, CurrentBytes: 36, PreviousCount: 4, PreviousBytes: 15,
                EndedRows: 5, EndedCurrentCount: 4, EndedCurrentBytes: 36,
                EndedPreviousCount: 4, EndedPreviousBytes: 15,
                OldestCurrentCaptureAt: oldestCurrent, UndatedCurrentCount: 1, UndatedCurrentBytes: 11,
                OldestPreviousCaptureAt: oldestPrevious, UndatedPreviousCount: 2, UndatedPreviousBytes: 10),
                await ReadInventoryAsync(db, organization));
            Assert.Equal(new Inventory(true, ObservationRows: 1, CurrentCount: 1, CurrentBytes: 19,
                PreviousCount: 1, PreviousBytes: 17, EndedRows: 1, EndedCurrentCount: 1, EndedCurrentBytes: 19,
                EndedPreviousCount: 1, EndedPreviousBytes: 17, OldestCurrentCaptureAt: foreignCurrent,
                OldestPreviousCaptureAt: foreignPrevious), await ReadInventoryAsync(db, other));

            async Task BeginAsync(MemberToolObservation row)
            {
                row.Status = "pending";
                row.CanCompare = row.Snapshot is not null;
                row.Revision = Guid.NewGuid();
                await db.SaveChangesAsync();
            }

            async Task<DateTimeOffset> ReplaceAsync(MemberToolObservation row, int bytes)
            {
                if (row.Status != "pending")
                    await BeginAsync(row);
                row.PreviousId = row.SnapshotId;
                row.Previous = row.Snapshot;
                row.SnapshotId = Guid.NewGuid();
                row.Snapshot = new byte[bytes];
                row.Status = "current";
                row.CanCompare = false;
                var before = await CompletionDatabaseClockAsync(db);
                await db.SaveChangesAsync();
                var capturedAt = Assert.IsType<DateTimeOffset>(row.SnapshotCapturedAt);
                Assert.InRange(capturedAt, before, await CompletionDatabaseClockAsync(db));
                return capturedAt;
            }
        });

    [SkippableFact]
    public Task MemberToolInventoryCountsIndependentDurableKeys() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var organization = Guid.NewGuid();
            var other = Guid.NewGuid();
            AddInventoryOrganization(db, organization);
            AddInventoryOrganization(db, other);
            var first = AddActivation(db, "observed", organizationId: organization);
            var second = AddActivation(db, "ticket-only", organizationId: organization);
            var foreign = AddActivation(db, "other-org", organizationId: other);
            var firstHandle = HandleIntent(first.Activation, 'A');
            var secondHandle = HandleIntent(second.Activation, 'B');
            var otherHandle = HandleIntent(foreign.Activation, 'C');
            var sealedSession = SessionId.New().Value;
            var gapOnly = SessionId.New().Value;
            var markerOnly = SessionId.New().Value;
            var receiptOnly = SessionId.New().Value;
            var backendOnly = SessionId.New().Value;
            var foreignSession = SessionId.New().Value;
            var markerId = Guid.NewGuid();
            db.AddRange(firstHandle, secondHandle, otherHandle,
                BackendIntent(firstHandle.Handle, sealedSession), BackendIntent(firstHandle.Handle, gapOnly),
                BackendIntent(secondHandle.Handle, markerOnly), BackendIntent(secondHandle.Handle, receiptOnly),
                BackendIntent(secondHandle.Handle, backendOnly), BackendIntent(otherHandle.Handle, foreignSession),
                new MemberSessionReceipt { SessionId = sealedSession, Sealed = true },
                new MemberSessionReceipt { SessionId = gapOnly, Sealed = true },
                new MemberSessionReceipt { SessionId = markerOnly },
                new MemberSessionReceipt { SessionId = receiptOnly, HttpExecutionCount = 0 },
                new MemberSessionReceipt { SessionId = foreignSession });
            await db.SaveChangesAsync();

            var observation = InventoryObservation(first, "current", current: 2);
            observation.SessionId = sealedSession;
            observation.StreamId = Guid.NewGuid();
            db.AddRange(observation,
                new MemberToolReadHead { ActivationId = first.Activation.Id, GrantId = first.Grant.Id, Revision = Guid.NewGuid() },
                new MemberToolReadHead { ActivationId = second.Activation.Id, GrantId = second.Grant.Id, Revision = Guid.NewGuid() },
                new MemberToolReadHead { ActivationId = foreign.Activation.Id, GrantId = foreign.Grant.Id, Revision = Guid.NewGuid() },
                new MemberToolStream { SessionId = sealedSession, StreamId = markerId, Connected = false },
                new MemberToolStream { SessionId = markerOnly, StreamId = Guid.NewGuid(), Connected = true },
                new MemberToolStream { SessionId = foreignSession, StreamId = Guid.NewGuid(), Connected = true },
                new MemberToolStreamGap { SessionId = sealedSession, StreamId = Guid.Empty },
                new MemberToolStreamGap { SessionId = sealedSession, StreamId = markerId },
                new MemberToolStreamGap { SessionId = gapOnly, StreamId = Guid.Empty },
                new MemberToolStreamGap { SessionId = gapOnly, StreamId = Guid.NewGuid() },
                new MemberToolStreamGap { SessionId = foreignSession, StreamId = Guid.Empty });
            await db.SaveChangesAsync();
            Revoke(first.Activation, first.Grant);
            first.Activation.Version = Guid.NewGuid();
            await db.SaveChangesAsync();
            Assert.NotEqual(firstHandle.ActivationVersion, first.Activation.Version);
            Assert.False(await db.Sessions.AnyAsync());

            var expectedOwner = new Inventory(true, ObservationRows: 1, CurrentCount: 1, CurrentBytes: 2,
                EndedRows: 1, EndedCurrentCount: 1, EndedCurrentBytes: 2, ReadHeads: 2, StreamMarkers: 2, StreamGaps: 4,
                UndatedCurrentCount: 1, UndatedCurrentBytes: 2, SessionReceipts: 4);
            Assert.Equal(await WithMetadataSizesAsync(db, expectedOwner, [first.Activation.Id, second.Activation.Id],
                    [sealedSession, gapOnly, markerOnly, receiptOnly]),
                await ReadInventoryAsync(db, organization));
            var expectedOther = new Inventory(true, ReadHeads: 1, StreamMarkers: 1, StreamGaps: 1, SessionReceipts: 1);
            Assert.Equal(await WithMetadataSizesAsync(db, expectedOther, [foreign.Activation.Id], [foreignSession]),
                await ReadInventoryAsync(db, other));
        });

    private static async Task<Inventory> WithMetadataSizesAsync(KoratDbContext db, Inventory expected,
        Guid[] activationIds, string[] sessionIds)
    {
        // Read exact fixture keys independently of the report's ownership joins.
        // Derive expected logical sizes in .NET so a SQL packing detail cannot be shared by both calculations.
        var receipts = await db.Set<MemberSessionReceipt>().AsNoTracking()
            .Where(r => sessionIds.Contains(r.SessionId)).ToListAsync();
        var heads = await db.Set<MemberToolReadHead>().AsNoTracking()
            .Where(h => activationIds.Contains(h.ActivationId)).ToListAsync();
        var markers = await db.Set<MemberToolStream>().AsNoTracking()
            .Where(s => sessionIds.Contains(s.SessionId)).ToListAsync();
        var gaps = await db.Set<MemberToolStreamGap>().AsNoTracking()
            .Where(g => sessionIds.Contains(g.SessionId)).ToListAsync();
        Assert.Equal(expected.SessionReceipts, receipts.LongCount());
        Assert.Equal(expected.ReadHeads, heads.LongCount());
        Assert.Equal(expected.StreamMarkers, markers.LongCount());
        Assert.Equal(expected.StreamGaps, gaps.LongCount());
        return expected with
        {
            SessionReceiptBytes = receipts.Sum(r => (long)Encoding.UTF8.GetByteCount(r.SessionId) + sizeof(bool)
                + (r.HttpExecutionCount.HasValue ? sizeof(int) : 0)),
            ReadHeadBytes = heads.Sum(h => h.ActivationId.ToByteArray().LongLength + Encoding.UTF8.GetByteCount(h.GrantId)
                + h.Revision.ToByteArray().Length),
            StreamMarkerBytes = markers.Sum(s => (long)Encoding.UTF8.GetByteCount(s.SessionId)
                + s.StreamId.ToByteArray().Length + sizeof(bool)),
            StreamGapBytes = gaps.Sum(g => (long)Encoding.UTF8.GetByteCount(g.SessionId) + g.StreamId.ToByteArray().Length)
        };
    }

    private static void AddInventoryOrganization(KoratDbContext db, Guid organizationId) =>
        db.Add(new OrganizationRecord { Id = organizationId, PolicyRevision = 1, StateJson = "{}" });

    private static MemberToolObservation InventoryObservation(
        (MemberActivation Activation, GrantRecord Grant, Guid OrganizationId) scope,
        string status, int current = 0, int previous = 0)
    {
        var row = ToolObservation(scope);
        row.Status = status;
        if (current > 0)
        {
            row.SnapshotId = Guid.NewGuid();
            row.Snapshot = new byte[current];
        }
        if (previous > 0)
        {
            row.PreviousId = Guid.NewGuid();
            row.Previous = new byte[previous];
        }
        return row;
    }

    private static async Task<Inventory?> ReadInventoryAsync(KoratDbContext db, Guid organizationId)
    {
        using var resource = typeof(MemberActivationStorageTests).Assembly
            .GetManifestResourceStream("Employee.observation-inventory.sql");
        Assert.NotNull(resource);
        using var source = new StreamReader(resource);
        var sql = await source.ReadToEndAsync();
        const string psqlParameter = ":'organization_id'";
        var parameterIndex = sql.IndexOf(psqlParameter, StringComparison.Ordinal);
        Assert.True(parameterIndex >= 0);
        Assert.Equal(parameterIndex, sql.LastIndexOf(psqlParameter, StringComparison.Ordinal));
        sql = sql.Replace(psqlParameter, "@organization_id", StringComparison.Ordinal);

        var before = await CompletionDatabaseClockAsync(db);
        Inventory? result = null;
        DateTimeOffset? asOf = null;
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var command = new NpgsqlCommand(sql, (NpgsqlConnection)db.Database.GetDbConnection());
            command.Parameters.AddWithValue("organization_id", organizationId);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.Equal(new[] { "as_of", "organization_present", "scope_mismatches", "observation_rows",
                "current_count", "current_bytes", "previous_count", "previous_bytes", "ended_rows", "ended_current_count",
                "ended_current_bytes", "ended_previous_count", "ended_previous_bytes", "read_heads", "stream_markers",
                "stream_gaps", "oldest_current_capture_at", "undated_current_count", "undated_current_bytes",
                "oldest_previous_capture_at", "undated_previous_count", "undated_previous_bytes",
                "session_receipts", "session_receipt_bytes", "read_head_bytes", "stream_marker_bytes", "stream_gap_bytes" },
                Enumerable.Range(0, reader.FieldCount).Select(reader.GetName));
            Assert.Equal("timestamp with time zone", reader.GetDataTypeName(0));
            Assert.Equal(typeof(bool), reader.GetFieldType(1));
            for (var i = 2; i < reader.FieldCount; i++)
            {
                if (i is 16 or 19)
                    Assert.Equal("timestamp with time zone", reader.GetDataTypeName(i));
                else
                    Assert.Equal(typeof(long), reader.GetFieldType(i));
            }
            if (await reader.ReadAsync())
            {
                asOf = reader.GetFieldValue<DateTimeOffset>(0);
                result = new Inventory(reader.GetBoolean(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4),
                    reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8), reader.GetInt64(9),
                    reader.GetInt64(10), reader.GetInt64(11), reader.GetInt64(12), reader.GetInt64(13),
                    reader.GetInt64(14), reader.GetInt64(15),
                    reader.IsDBNull(16) ? null : reader.GetFieldValue<DateTimeOffset>(16),
                    reader.GetInt64(17), reader.GetInt64(18),
                    reader.IsDBNull(19) ? null : reader.GetFieldValue<DateTimeOffset>(19),
                    reader.GetInt64(20), reader.GetInt64(21), reader.GetInt64(22), reader.GetInt64(23), reader.GetInt64(24),
                    reader.GetInt64(25), reader.GetInt64(26));
                Assert.False(await reader.ReadAsync());
            }
            Assert.False(await reader.NextResultAsync());
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
        if (asOf is { } value)
            Assert.InRange(value, before, await CompletionDatabaseClockAsync(db));
        return result;
    }

    private sealed record Inventory(bool OrganizationPresent, long ScopeMismatches = 0, long ObservationRows = 0,
        long CurrentCount = 0, long CurrentBytes = 0, long PreviousCount = 0, long PreviousBytes = 0,
        long EndedRows = 0, long EndedCurrentCount = 0, long EndedCurrentBytes = 0,
        long EndedPreviousCount = 0, long EndedPreviousBytes = 0,
        long ReadHeads = 0, long StreamMarkers = 0, long StreamGaps = 0,
        DateTimeOffset? OldestCurrentCaptureAt = null, long UndatedCurrentCount = 0, long UndatedCurrentBytes = 0,
        DateTimeOffset? OldestPreviousCaptureAt = null, long UndatedPreviousCount = 0, long UndatedPreviousBytes = 0,
        long SessionReceipts = 0, long SessionReceiptBytes = 0, long ReadHeadBytes = 0, long StreamMarkerBytes = 0,
        long StreamGapBytes = 0);
}
