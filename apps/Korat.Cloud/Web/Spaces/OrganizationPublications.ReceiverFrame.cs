using System.Data;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    // This is the receiving node's decision. A broker publication can precede
    // withdrawal even though the actual callback is still waiting for a writer.
    internal async Task<bool> AdmitReceiverFrameAsync(MemberServicePin pin, ConsumerId consumer,
        string handle, Guid receiver, string session, CancellationToken ct)
    {
        var key = new MemberBindingKey(pin.ActivationId, pin.AuthorizationId, pin.AccountId, pin.ApplicationId,
            pin.ClientId, pin.SpaceId, pin.ServerId);
        var started = clock.GetUtcNow();
        await using var db = await factory.CreateDbContextAsync(ct);
        if (!db.Database.IsNpgsql()) return false;
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct);

        // Use the opening lock order. A new approval for the same service
        // or an open registration for another handle cannot substitute here.
        var current = await PinOpeningAsync(db, key, started, ct);
        if (current is null || MemberServicePolicy.Pin(current) != pin ||
            current.Target.Grant.ConsumerId != consumer ||
            !await MemberConsumerIndex.PinAsync(db, handle, consumer, ct, receiver)) return false;

        var binding = current.Binding;
        var server = current.Target.Server;
        var publisher = server.Transport == McpServerTransports.HttpCloud ? "" : server.PublisherNodeId.Value;
        var original = await db.Database.SqlQuery<Guid>($"""
            SELECT s."ReceiverId" AS "Value"
            FROM "MemberReceiverStops" s
            JOIN "MemberHandleIntents" h ON h."Handle" = s."Handle"
            JOIN "MemberBackendIntents" b ON b."Handle" = h."Handle"
            WHERE s."Handle" = {handle} AND s."ReceiverId" = {receiver}
              AND s."StartedAt" IS NOT NULL AND s."BlockedAt" IS NULL AND s."DrainedAt" IS NULL
              AND h."ActivationId" = {pin.ActivationId} AND h."GrantId" = {pin.GrantId}
              AND h."ActivationVersion" = {binding.ActivationVersion}
              AND h."ConsumerId" = {consumer.Value} AND h."Stamp" = {pin.Stamp}
              AND b."SessionId" = {session} AND b."ExecutionBinding" = {binding.ExecutionBinding}
              AND b."Transport" = {server.Transport} AND b."PublisherNodeId" = {publisher}
              AND b."DefinitionDigest" = {current.Target.Grant.ApprovedDefinitionDigest}
              AND h."CreatedAt" <= s."StartedAt" AND s."StartedAt" <= b."CreatedAt"
              AND b."CreatedAt" <= {started}
            FOR SHARE OF s
            """).SingleOrDefaultAsync(ct);
        if (original != receiver) return false;

        var until = new[] { current.DirectoryUntil, binding.Path.ExpiresAt, binding.ExpiresAt }.Min();
        var valid = SessionDeadline(clock, current.CheckedAt, until, TimeSpan.Zero);
        if (!valid()) return false;
        await tx.CommitAsync(ct);
        ct.ThrowIfCancellationRequested();
        return valid();
    }
}
