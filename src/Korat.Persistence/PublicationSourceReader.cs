using Korat.Domain;
using Korat.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// Internal review input. Never return a launch definition as a catalog DTO or
// log it. The caller must separately verify identity, permissions and audience.
public sealed record PublicationSourceSnapshot(Guid Revision, McpServer Server)
{
    public override string ToString() => nameof(PublicationSourceSnapshot);
}

public static class PublicationSourceReader
{
    /// <summary>
    /// Load the current server and opaque revision in one statement in the
    /// caller's transaction. An approval write must still fence this revision
    /// at commit. A later access decision requires its own fresh read.
    /// </summary>
    public static Task<PublicationSourceSnapshot?> ReadAsync(
        KoratDbContext db, SpaceId spaceId, McpServerId serverId, CancellationToken ct = default) =>
        ReadCurrentAsync(db, spaceId, serverId, null, ct);

    /// <summary>
    /// Pin the exact source row while committing a review in the caller's
    /// transaction. This does not lock the reviewer, assignments or policy.
    /// </summary>
    public static Task<PublicationSourceSnapshot?> ReadForDecisionAsync(
        KoratDbContext db, SpaceId spaceId, McpServerId serverId, Guid expectedRevision,
        CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("A review decision requires an explicit transaction.");
        return ReadCurrentAsync(db, spaceId, serverId, expectedRevision, ct);
    }

    private static async Task<PublicationSourceSnapshot?> ReadCurrentAsync(
        KoratDbContext db, SpaceId spaceId, McpServerId serverId, Guid? expectedRevision, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql() || expectedRevision == Guid.Empty || string.IsNullOrWhiteSpace(spaceId.Value) ||
            string.IsNullOrWhiteSpace(serverId.Value)) return null;

        var query = expectedRevision is { } expected
            ? db.McpServers.FromSql($"""
                SELECT * FROM "McpServers"
                WHERE "SpaceId" = {spaceId.Value} AND "Id" = {serverId.Value}
                  AND "PublicationRevision" = {expected} FOR SHARE
                """)
            : db.McpServers.AsQueryable();
        var row = await query.AsNoTracking()
            .Where(s => s.Id == serverId.Value && s.SpaceId == spaceId.Value &&
                        s.Status == McpServerStatus.Published && s.IsAsserted)
            .Select(s => new
            {
                Revision = EF.Property<Guid?>(s, "PublicationRevision"),
                s.Id, s.SpaceId, s.PublisherNodeId, s.DisplayName, s.Transport,
                s.LaunchCommand, s.LaunchArguments, s.RemoteUrl, s.AuthMode, s.AuthHeaderName,
                s.Status, s.IsAsserted, s.CreatedAt, s.UpdatedAt, s.LastSeenAt
            })
            .SingleOrDefaultAsync(ct);
        if (row?.Revision is not { } revision || revision == Guid.Empty ||
            row.SpaceId != spaceId.Value || row.Id != serverId.Value) return null;

        // Exclude ciphertext, secret hints and historical definitions even
        // from the SQL projection. This view is only used to evaluate policy.
        return new(revision, new McpServer
        {
            Id = serverId, SpaceId = spaceId, PublisherNodeId = new(row.PublisherNodeId),
            DisplayName = row.DisplayName, Transport = row.Transport, LaunchCommand = row.LaunchCommand,
            LaunchArguments = row.LaunchArguments, RemoteUrl = row.RemoteUrl, AuthMode = row.AuthMode,
            AuthHeaderName = row.AuthHeaderName, Status = row.Status, IsAsserted = row.IsAsserted,
            CreatedAt = row.CreatedAt, UpdatedAt = row.UpdatedAt, LastSeenAt = row.LastSeenAt
        });
    }
}
