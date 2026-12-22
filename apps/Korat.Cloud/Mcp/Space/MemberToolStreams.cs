using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Mcp.Space;

internal enum ToolChangeOrigin { RecordedGet, UnrecordedGet, PostResponse }

// An HTTP worker and its Space backend can be on different hosts. A replacement
// GET has no replay cursor, even when both endpoints keep the same session ID.
public sealed class MemberToolStreams(IDbContextFactory<KoratDbContext> databases)
{
    // The HTTP worker knows about a failed delivery even though the receiving
    // backend did not get the change. An event from the current stream can
    // invalidate another session of the same grant. Retired streams cannot.
    internal async Task LostChangeAsync(SessionId session, ConnectionId connection, Guid? stream,
        ToolChangeOrigin origin = ToolChangeOrigin.RecordedGet)
    {
        // Only an event from a recorded GET must match its durable marker.
        // A POST can deliver a change even while the GET is disconnected.
        var independent = origin is ToolChangeOrigin.PostResponse or ToolChangeOrigin.UnrecordedGet;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await using var db = await databases.CreateDbContextAsync(limit.Token);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "MemberToolObservations" AS o
                SET "Revision" = {Guid.NewGuid()}, "Status" = 'unavailable',
                    "CanCompare" = FALSE, "UpdatedAt" = CURRENT_TIMESTAMP
                FROM "Sessions" s JOIN "Grants" g ON s."GrantId" = g."Id"
                JOIN "MemberSessionReceipts" r ON r."SessionId" = s."Id"
                LEFT JOIN "MemberToolStreams" m ON m."SessionId" = s."Id"
                WHERE s."Id" = {session.Value} AND s."AgentConnectionId" = {connection.Value}
                    AND s."Status" = 'Active' AND NOT r."Sealed" AND s."PublisherNodeId" = ''
                    AND ({independent} OR (m."Connected" IS NOT FALSE AND m."StreamId" IS NOT DISTINCT FROM {stream}::uuid))
                    AND o."ActivationId" = g."MemberActivationId" AND o."GrantId" = s."GrantId"
                """, limit.Token);
        }
        catch (Exception)
        {
            // The stream gap prevents local continuity. Independently prevent
            // sibling sessions from confirming an older result after recovery.
            await Task.WhenAll(RecordGapAsync(session, connection, stream ?? Guid.Empty),
                InterruptGrantAsync(session, connection, stream, independent));
        }
    }

    private async Task InterruptGrantAsync(SessionId session, ConnectionId connection, Guid? stream, bool independent)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await using var db = await databases.CreateDbContextAsync(limit.Token);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "MemberToolReadHeads" ("ActivationId", "GrantId", "Revision")
                SELECT g."MemberActivationId", g."Id", {Guid.NewGuid()}
                FROM "Sessions" s JOIN "Grants" g ON s."GrantId" = g."Id"
                JOIN "MemberSessionReceipts" r ON r."SessionId" = s."Id"
                LEFT JOIN "MemberToolStreams" m ON m."SessionId" = s."Id"
                WHERE s."Id" = {session.Value} AND s."AgentConnectionId" = {connection.Value}
                    AND s."Status" = 'Active' AND NOT r."Sealed" AND s."PublisherNodeId" = ''
                    AND ({independent} OR (m."Connected" IS NOT FALSE AND m."StreamId" IS NOT DISTINCT FROM {stream}::uuid))
                    AND g."MemberActivationId" IS NOT NULL
                ON CONFLICT ("ActivationId") DO UPDATE SET "Revision" = EXCLUDED."Revision"
                """, limit.Token);
        }
        catch (Exception) { /* No independent confirmation when both writes are unavailable. */ }
    }

    internal async Task<bool> OpenAsync(SessionId session, ConnectionId connection, Guid stream, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await using var db = await databases.CreateDbContextAsync(limit.Token);
            var opened = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "MemberToolStreams" ("SessionId", "StreamId", "Connected")
                SELECT r."SessionId", {stream}, TRUE
                FROM "MemberSessionReceipts" r JOIN "Sessions" s ON s."Id" = r."SessionId"
                WHERE r."SessionId" = {session.Value} AND NOT r."Sealed"
                    AND s."AgentConnectionId" = {connection.Value} AND s."PublisherNodeId" = ''
                ON CONFLICT ("SessionId") DO UPDATE
                SET "StreamId" = EXCLUDED."StreamId", "Connected" = TRUE
                """, limit.Token);
            if (opened != 1) return false;
        }
        catch (Exception)
        {
            // The first GET was not recorded. A previous POST-only result
            // must not remain current, even if there is no observation yet.
            await RecordGapAsync(session, connection, Guid.Empty);
            return false;
        }

        // Reclaim superseded gaps only after the new marker commits.
        // A failed cleanup cannot roll back a successful transition.
        try
        {
            await using var db = await databases.CreateDbContextAsync(limit.Token);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM "MemberToolStreamGaps" g USING "MemberToolStreams" s
                WHERE g."SessionId" = {session.Value} AND s."SessionId" = g."SessionId"
                  AND s."StreamId" = {stream} AND g."StreamId" <> s."StreamId"
                """, limit.Token);
        }
        catch (Exception) { /* Old IDs do not match the new marker. */ }
        return true;
    }

    internal async Task CloseAsync(SessionId session, ConnectionId connection, Guid stream)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await using var db = await databases.CreateDbContextAsync(limit.Token);
            // A late shutdown from the previous worker must leave its successor alone.
            await db.Set<MemberToolStream>()
                .Where(s => s.SessionId == session.Value && s.StreamId == stream && s.Connected)
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.Connected, false), limit.Token);
        }
        catch (Exception) { await RecordGapAsync(session, connection, stream); }
    }

    private async Task RecordGapAsync(SessionId session, ConnectionId connection, Guid stream)
    {
        // Never depend on either of the blocked tables. A late gap for an old
        // stream cannot cancel a newer GET. A gap for Guid.Empty applies only
        // while no GET marker exists for the admitted backend session.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await using var db = await databases.CreateDbContextAsync(limit.Token);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "MemberToolStreamGaps" ("SessionId", "StreamId")
                SELECT r."SessionId", {stream}
                FROM "MemberSessionReceipts" r JOIN "Sessions" s ON s."Id" = r."SessionId"
                WHERE r."SessionId" = {session.Value} AND NOT r."Sealed"
                    AND s."AgentConnectionId" = {connection.Value} AND s."PublisherNodeId" = ''
                ON CONFLICT DO NOTHING
                """, limit.Token);
        }
        catch (Exception) { /* A simultaneous store outage cannot be attested here. */ }
    }
}
