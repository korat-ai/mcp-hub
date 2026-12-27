using System.Data;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Persistence;

public sealed partial class EfMetadataRepository
{
    // Reserve and create both use serializable ordering. Check both keys so
    // neither a different grant nor a different ID can hide membership.
    public async Task<SessionAdmissionKind> CreateSessionAsync(RelaySession candidate, CancellationToken ct = default)
    {
        try
        {
            return await CreateOnceAsync(candidate, ct);
        }
        catch (Exception ex) when (ex.GetBaseException() is PostgresException
            { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected })
        {
            // A waiting open can lose to withdrawal. Do not replay this attempt.
            return SessionAdmissionKind.Denied;
        }
    }

    private async Task<SessionAdmissionKind> CreateOnceAsync(RelaySession candidate, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(candidate.Id.Value) || candidate.Status != SessionStatus.Active ||
            candidate.EndedAt is not null || candidate.CloseReason is not null)
            return SessionAdmissionKind.Denied;

        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        await using var tx = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct) : null;
        var record = EntityMapping.ToRecord(candidate);
        var member = await IsMemberAddressAsync(db, record.Id, record.GrantId, ct);
        Func<bool>? within = null;
        if (member)
        {
            if (memberSessions is null || !db.Database.IsNpgsql()) return SessionAdmissionKind.Denied;
            within = await memberSessions.CheckAsync(db, candidate, opening: true, ct);
            if (within is null || !within()) return SessionAdmissionKind.Denied;
            // Compete with a close that arrives before any Sessions row.
            var covered = httpCoverage is { Enabled: true } && record.PublisherNodeId == "" &&
                await db.Set<MemberBackendIntent>().AnyAsync(b => b.SessionId == record.Id &&
                    b.Transport == McpServerTransports.HttpCloud && b.PublisherNodeId == "", ct);
            db.Set<MemberSessionReceipt>().Add(new() { SessionId = record.Id, HttpExecutionCount = covered ? 0 : null });
        }

        db.Sessions.Add(record);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.GetBaseException() is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "PK_MemberSessionReceipts" or "PK_Sessions" })
        {
            return SessionAdmissionKind.Denied;
        }
        if (within is not null && !within()) return SessionAdmissionKind.Denied;
        if (tx != null) await tx.CommitAsync(ct);
        if (!member) return SessionAdmissionKind.Legacy;

        // A commit acknowledgement can arrive after withdrawal or closure.
        if (within is null || !within() || await ReadActiveMemberSessionAsync(candidate, ct) is null || !within())
            return SessionAdmissionKind.Denied;
        return SessionAdmissionKind.Member;
    }

    private static Task<bool> IsMemberAddressAsync(KoratDbContext db, string id, string grant, CancellationToken ct) =>
        db.Set<MemberBackendIntent>().Where(b => b.SessionId == id).Select(_ => 1)
            .Concat(db.Grants.Where(g => g.Id == grant && g.MemberActivationId != null).Select(_ => 1))
            .AnyAsync(ct);

    public async Task<RelaySession?> ReadActiveMemberSessionAsync(RelaySession expected, CancellationToken ct = default)
    {
        if (memberSessions is null) return null;
        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        if (!db.Database.IsNpgsql()) return null;
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var row = await MatchingSession(db, expected).AsNoTracking().SingleOrDefaultAsync(s =>
            s.Status == SessionStatus.Active && db.Set<MemberSessionReceipt>().Any(r =>
                r.SessionId == s.Id && !r.Sealed), ct);
        if (row is null) return null;
        var current = EntityMapping.ToDomain(row);
        var within = await memberSessions.CheckAsync(db, current, opening: false, ct);
        if (within is null || !within()) return null;
        await tx.CommitAsync(ct);
        return within() ? current : null;
    }

    private static IQueryable<SessionRecord> MatchingSession(KoratDbContext db, RelaySession expected) =>
        db.Sessions.Where(s => s.Id == expected.Id.Value && s.GrantId == expected.GrantId.Value &&
            s.SpaceId == expected.SpaceId.Value && s.ConsumerId == expected.ConsumerId.Value &&
            s.McpServerId == expected.McpServerId.Value && s.ClientNodeId == expected.ClientNodeId.Value &&
            s.PublisherNodeId == expected.PublisherNodeId.Value && s.HomeGatewayId == expected.HomeGatewayId.Value &&
            s.AgentConnectionId == (expected.AgentConnectionId.Value ?? ""));

    public async Task<bool> AddSessionBytesAsync(RelaySession expected, long sent, long received,
        CancellationToken ct = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        var rows = MatchingSession(db, expected);
        if (db.Database.IsRelational())
            return await rows.ExecuteUpdateAsync(set => set
                .SetProperty(s => s.BytesClientToServer, s => s.BytesClientToServer + sent)
                .SetProperty(s => s.BytesServerToClient, s => s.BytesServerToClient + received), ct) == 1;

        var row = await rows.SingleOrDefaultAsync(ct);
        if (row is null) return false;
        row.BytesClientToServer += sent;
        row.BytesServerToClient += received;
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> MarkSessionEncryptedAsync(RelaySession expected, CancellationToken ct = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        var rows = MatchingSession(db, expected);
        if (db.Database.IsRelational())
            return await rows.ExecuteUpdateAsync(set => set.SetProperty(s => s.Encrypted, true), ct) == 1;

        var row = await rows.SingleOrDefaultAsync(ct);
        if (row is null) return false;
        row.Encrypted = true;
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<RelaySession?> EndSessionAsync(SessionId id, RelaySession? expected,
        SessionCloseReason reason, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(id.Value) || expected != null && expected.Id != id) return null;
        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        var postgres = db.Database.IsNpgsql();
        // Read committed is deliberate. If the upsert waits for a competing
        // open, the next statement must see its committed session.
        await using var tx = postgres ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct) : null;
        var reserved = postgres && await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "MemberSessionReceipts" ("SessionId", "Sealed")
            SELECT "SessionId", TRUE FROM "MemberBackendIntents" WHERE "SessionId" = {id.Value}
            ON CONFLICT ("SessionId") DO UPDATE SET "Sealed" = TRUE
            """, ct) == 1;
        if (!reserved && expected is null) return null;

        IQueryable<SessionRecord> sessions = postgres
            ? db.Sessions.FromSql($"""SELECT * FROM "Sessions" WHERE "Id" = {id.Value} FOR UPDATE""")
            : db.Sessions.Where(s => s.Id == id.Value);
        var row = await sessions.SingleOrDefaultAsync(ct);
        if (row != null)
        {
            if (expected != null && !await MatchingSession(db, expected).AnyAsync(ct)) return null;
            if (reserved && !await MatchesReservationAsync(db, row, ct)) return null;
            if (row.Status is SessionStatus.Opening or SessionStatus.Active)
            {
                row.Status = SessionStatus.Closed;
                row.CloseReason = reason;
                // Match PostgreSQL's microsecond precision in the tracked row
                // so the first result agrees with subsequent reads.
                var now = DateTimeOffset.UtcNow;
                row.EndedAt = postgres ? TruncateToMicroseconds(now) : now;
                await db.SaveChangesAsync(ct);
            }
            else if (!reserved && row.Status == SessionStatus.Closed &&
                row.CloseReason == SessionCloseReason.ServiceRestart && reason == SessionCloseReason.Abandoned &&
                !await db.Grants.AnyAsync(g => g.Id == row.GrantId && g.MemberActivationId != null, ct))
            {
                // A cold legacy grain records a restart before the reaper that
                // activated it can supply the cause. Preserve the first end time.
                row.CloseReason = reason;
                await db.SaveChangesAsync(ct);
            }
        }
        if (tx != null) await tx.CommitAsync(ct);
        return row == null ? null : EntityMapping.ToDomain(row);
    }

    internal static DateTimeOffset TruncateToMicroseconds(DateTimeOffset timestamp) =>
        timestamp.AddTicks(-(timestamp.Ticks % TimeSpan.TicksPerMicrosecond));

    // Revocation must not prevent cleanup. Match the historical identity.
    private static Task<bool> MatchesReservationAsync(KoratDbContext db, SessionRecord row, CancellationToken ct) =>
        (from b in db.Set<MemberBackendIntent>()
         join h in db.Set<MemberHandleIntent>() on b.Handle equals h.Handle
         join a in db.Set<MemberActivation>() on h.ActivationId equals a.Id
         join r in db.Set<MemberServiceRequest>() on a.RequestId equals r.Id
         where b.SessionId == row.Id && h.GrantId == row.GrantId && h.ConsumerId == row.ConsumerId &&
             b.PublisherNodeId == row.PublisherNodeId && r.SpaceId == row.SpaceId && r.ServerId == row.McpServerId &&
             row.ClientNodeId == WellKnownNodeIds.AggregatorSentinelNodeId && row.AgentConnectionId == ConnectionId.AggregatorPrefix + h.Handle
         select h.Handle).AnyAsync(ct);
}
