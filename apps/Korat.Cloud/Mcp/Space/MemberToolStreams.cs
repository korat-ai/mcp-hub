using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Mcp.Space;

// An HTTP worker and its Space backend can be on different hosts. A replacement
// GET has no replay cursor, even when both endpoints keep the same session ID.
public sealed class MemberToolStreams(IDbContextFactory<KoratDbContext> databases)
{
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

    internal async Task CloseAsync(SessionId session, Guid stream)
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
        catch (Exception) { /* A new connection always replaces the old marker. */ }
    }
}
