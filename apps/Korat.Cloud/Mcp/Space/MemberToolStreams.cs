using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Mcp.Space;

// An HTTP worker and its Space backend can be on different hosts. A replacement
// GET has no replay cursor, even when both endpoints keep the same session ID.
public sealed class MemberToolStreams(IDbContextFactory<KoratDbContext> databases)
{
    // The HTTP worker knows about a failed delivery even though the receiving
    // backend did not get the change. Invalidate only evidence for its own
    // session and stream. No grant, session or transport is closed here.
    internal async Task LostChangeAsync(SessionId session, ConnectionId connection, Guid? stream)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await using var db = await databases.CreateDbContextAsync(limit.Token);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "MemberToolObservations" AS o
                SET "Revision" = {Guid.NewGuid()}, "Status" = 'unavailable',
                    "CanCompare" = FALSE, "UpdatedAt" = CURRENT_TIMESTAMP
                FROM "Sessions" s JOIN "Grants" g ON s."GrantId" = g."Id"
                WHERE s."Id" = {session.Value} AND s."AgentConnectionId" = {connection.Value}
                    AND o."ActivationId" = g."MemberActivationId" AND o."GrantId" = s."GrantId"
                    AND o."SessionId" = s."Id" AND o."StreamId" IS NOT DISTINCT FROM {stream}::uuid
                """, limit.Token);
        }
        catch (Exception)
        {
            // If the observation row is busy, retire its independent marker.
            // This discards review continuity until the next GET. Never replay
            // the failed notification or change the user's service access.
            if (stream.HasValue) await TryCloseAsync(session, stream.Value);
        }
    }

    internal async Task OpenAsync(SessionId session, ConnectionId connection, Guid stream, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await using var db = await databases.CreateDbContextAsync(limit.Token);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "MemberToolStreams" ("SessionId", "StreamId", "Connected")
                SELECT r."SessionId", {stream}, TRUE
                FROM "MemberSessionReceipts" r JOIN "Sessions" s ON s."Id" = r."SessionId"
                WHERE r."SessionId" = {session.Value} AND NOT r."Sealed"
                    AND s."AgentConnectionId" = {connection.Value} AND s."PublisherNodeId" = ''
                ON CONFLICT ("SessionId") DO UPDATE
                SET "StreamId" = EXCLUDED."StreamId", "Connected" = TRUE
                """, limit.Token);
        }
        catch (Exception) { /* Observation cannot change the HTTP transport outcome. */ }
    }

    internal async Task CloseAsync(SessionId session, ConnectionId connection, Guid stream)
    {
        // If the marker is locked, we can still invalidate this exact listing.
        if (!await TryCloseAsync(session, stream))
            await LostChangeAsync(session, connection, stream);
    }

    private async Task<bool> TryCloseAsync(SessionId session, Guid stream)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await using var db = await databases.CreateDbContextAsync(limit.Token);
            // A late shutdown from the previous worker must leave its successor alone.
            await db.Set<MemberToolStream>()
                .Where(s => s.SessionId == session.Value && s.StreamId == stream && s.Connected)
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.Connected, false), limit.Token);
            return true;
        }
        catch (Exception) { return false; }
    }
}
