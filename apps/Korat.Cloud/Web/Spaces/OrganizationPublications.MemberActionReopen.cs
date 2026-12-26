using System.Data;
using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    // Idle close can retire the backend without retiring the registration.
    // This result can authorize a cached service listing or an attempt to
    // open a new session. It cannot stand in for a live selection.
    internal async Task<MemberActionReopen?> ReadMemberActionReopenAsync(MemberActionContext context,
        CancellationToken ct)
    {
        if (context.SessionId is not null || context.Receiver is not { } receiver ||
            receiver.ReceiverId == Guid.Empty ||
            SpaceMcpConsumerIdentity.SyntheticConnectionId(receiver.Handle).Value != context.ConnectionId)
            return null;

        var pin = context.Pin;
        var key = new MemberBindingKey(pin.ActivationId, pin.AuthorizationId, pin.AccountId, pin.ApplicationId,
            pin.ClientId, pin.SpaceId, pin.ServerId);
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct);
        var service = await ReadBindingAsync(db, key, clock.GetUtcNow(), ct);
        if (service is null) return null;
        var scope = ActionScope(service);
        if (scope.Pin != pin || scope.Consumer != context.Consumer ||
            !await MemberConsumerIndex.PinAsync(db, receiver.Handle, scope.Consumer, ct, receiver.ReceiverId))
            return null;

        var registered = await (
            from h in db.Set<MemberHandleIntent>()
            join a in db.Set<MemberActivation>() on h.ActivationId equals a.Id
            join r in db.Set<MemberReceiverStop>() on h.Handle equals r.Handle
            where h.Handle == receiver.Handle && h.ActivationId == pin.ActivationId &&
                h.ActivationVersion == scope.ActivationVersion && h.GrantId == pin.GrantId &&
                h.ConsumerId == scope.Consumer.Value && h.Stamp == pin.Stamp && h.CreatedAt >= a.IssuedAt &&
                r.ReceiverId == receiver.ReceiverId && r.StartedAt != null && r.StartedAt >= h.CreatedAt &&
                r.StartedAt <= service.CheckedAt && r.BlockedAt == null && r.DrainedAt == null
            select h.Handle).AnyAsync(ct);
        if (!registered || await ReadActionApprovalAsync(db, scope, ct) is not { } approval ||
            approval.Enrollment != MemberActionEnrollment.Compatible || approval.Row.Mode != "serviceWide" ||
            CompileStoredChoices(scope, approval.Row).Mode != MemberActionMode.ServiceWide)
            return null;

        var binding = service.Binding;
        var until = new[] { service.DirectoryUntil, binding.Path.ExpiresAt, binding.ExpiresAt }.Min();
        var within = SessionDeadline(clock, service.CheckedAt, until, TimeSpan.Zero);
        var tick = clock.GetTimestamp();
        var checkedAt = await ReviewNowAsync(db, ct);
        if (checkedAt >= until || !within()) return null;
        await tx.CommitAsync(ct);
        ct.ThrowIfCancellationRequested();
        return within() && clock.GetElapsedTime(tick) < until - checkedAt
            ? new(scope, approval.Row.Revision) : null;
    }
}
