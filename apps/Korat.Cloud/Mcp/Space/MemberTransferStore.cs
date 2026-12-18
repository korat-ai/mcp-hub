using System.Data;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Mcp.Space;

internal sealed record MemberTransferTarget(string Handle, Guid ReceiverId)
{
    public override string ToString() => nameof(MemberTransferTarget);
}

internal enum MemberTransferOutcome { NotPublished, Withheld, Returned }

internal sealed record MemberTransfer(Guid AttemptId, MemberTransferTarget Target, string SessionId)
{
    public override string ToString() => nameof(MemberTransfer);
}

// Records only the original handoff identity. Neither the contents of the
// reply nor a reusable permission to deliver it is stored here.
internal sealed class MemberTransferStore(IDbContextFactory<KoratDbContext> databases)
{
    internal async Task<MemberTransfer?> ReserveAsync(ConnectionId address, string session, CancellationToken ct)
    {
        if (session is not { Length: 32 } || !session.All(char.IsAsciiHexDigitLower) ||
            address.Value is not { } value || !value.StartsWith(ConnectionId.AggregatorPrefix, StringComparison.Ordinal))
            return null;
        var handle = value[ConnectionId.AggregatorPrefix.Length..];
        if (handle.Length != 32 || !handle.All(char.IsAsciiHexDigitUpper)) return null;

        await using var db = await databases.CreateDbContextAsync(ct);
        if (!db.Database.IsNpgsql()) return null;
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        // A Space prefix alone is shared with owners. Require a positive
        // match to the opening, the service session and the new coverage.
        // The insert trigger locks the index and receiver before counting.
        var receiver = await db.Database.SqlQuery<Guid>($"""
            SELECT c."ReceiverId" AS "Value"
            FROM "MemberTransferCoverages" c
            JOIN "MemberHandleIntents" h ON h."Handle" = c."Handle"
            JOIN "MemberConsumerRegistrations" i ON i."Handle" = h."Handle"
                AND i."ReceiverId" = c."ReceiverId" AND i."ConsumerId" = h."ConsumerId"
            JOIN "MemberBackendIntents" b ON b."Handle" = h."Handle"
            JOIN "Sessions" s ON s."Id" = b."SessionId"
            JOIN "MemberSessionReceipts" r ON r."SessionId" = s."Id"
            WHERE c."Handle" = {handle} AND b."SessionId" = {session} AND NOT i."Closed" AND NOT r."Sealed"
              AND s."AgentConnectionId" = {value} AND s."ClientNodeId" = {WellKnownNodeIds.AggregatorSentinelNodeId}
              AND s."AgentClientId" = h."ConsumerId" AND s."GrantId" = h."GrantId"
              AND s."PublisherNodeId" = b."PublisherNodeId"
              AND s."Status" = 'Active' AND s."EndedAt" IS NULL AND s."CloseReason" IS NULL
            """).SingleOrDefaultAsync(ct);
        if (receiver == Guid.Empty) return null;
        var id = Guid.NewGuid();
        var inserted = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "MemberTransferAttempts" ("AttemptId", "Handle", "ReceiverId", "SessionId", "ReservedAt")
            VALUES ({id}, {handle}, {receiver}, {session}, statement_timestamp())
            """, ct);
        if (inserted != 1) return null;
        // Never publish after an ambiguous commit, and never hold a
        // transaction across a producer check or a network operation.
        await tx.CommitAsync(ct);
        return new(id, new(handle, receiver), session);
    }

    // Exactly one reader may own the attempt. A duplicate cannot complete an
    // in-flight write. A missing commit reply never authorizes the callback.
    internal async Task<bool> ClaimAsync(MemberTransfer attempt, CancellationToken ct)
    {
        await using var db = await databases.CreateDbContextAsync(ct);
        return await db.Database.ExecuteSqlAsync($"""
            UPDATE "MemberTransferAttempts" SET "ClaimedAt" = statement_timestamp()
            WHERE "AttemptId" = {attempt.AttemptId} AND "Handle" = {attempt.Target.Handle}
              AND "ReceiverId" = {attempt.Target.ReceiverId} AND "SessionId" = {attempt.SessionId}
              AND "ClaimedAt" IS NULL AND "FinishedAt" IS NULL
            """, ct) == 1;
    }

    // A sender that never called the transport can record a refusal without
    // claiming the attempt. A reader may only settle an existing claim.
    internal async Task<bool> FinishAsync(MemberTransfer attempt, MemberTransferOutcome outcome, CancellationToken ct)
    {
        var beforePublish = outcome == MemberTransferOutcome.NotPublished;
        var withheld = outcome != MemberTransferOutcome.Returned;
        await using var db = await databases.CreateDbContextAsync(ct);
        if (await db.Database.ExecuteSqlAsync($"""
            UPDATE "MemberTransferAttempts" SET "FinishedAt" = statement_timestamp(), "Withheld" = {withheld}
            WHERE "AttemptId" = {attempt.AttemptId} AND "Handle" = {attempt.Target.Handle}
              AND "ReceiverId" = {attempt.Target.ReceiverId} AND "SessionId" = {attempt.SessionId}
              AND ("ClaimedAt" IS NULL) = {beforePublish} AND "FinishedAt" IS NULL
            """, ct) == 1) return true;

        return await db.Set<MemberTransferAttempt>().AnyAsync(a =>
            a.AttemptId == attempt.AttemptId && a.Handle == attempt.Target.Handle &&
            a.ReceiverId == attempt.Target.ReceiverId && a.SessionId == attempt.SessionId &&
            (a.ClaimedAt == null) == beforePublish && a.FinishedAt != null && a.Withheld == withheld, ct);
    }
}
