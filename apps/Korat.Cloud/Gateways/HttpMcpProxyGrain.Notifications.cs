using System.Text;
using Korat.Cloud.Mcp.Http;
using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.Relay.V1;
using PayloadLimitPolicy = Korat.Domain.Entities.PayloadLimitPolicy;

namespace Korat.Cloud.Gateways;

public sealed partial class HttpMcpProxyGrain
{
    // Measure from the beginning of the read, never from its (possibly late)
    // result. Do not grant extra time on suspend or a backwards clock step.
    private sealed class NotificationWindow(TimeProvider clock)
    {
        private readonly long _timestamp = clock.GetTimestamp();
        private readonly DateTimeOffset _utc = clock.GetUtcNow();

        public TimeSpan Remaining
        {
            get
            {
                var age = clock.GetElapsedTime(_timestamp);
                var wall = clock.GetUtcNow() - _utc;
                if (age < TimeSpan.Zero || wall < TimeSpan.Zero) return TimeSpan.Zero;
                return MemberDispatchProtocol.Lifetime - (age > wall ? age : wall);
            }
        }
    }

    // The last reply has its own fresh check. The notification stream may still be finishing, and its
    // window counts for nothing any more.
    private bool Current(ConsumerUpstream consumer, bool lastReply = false) =>
        !consumer.Stopping && _consumers.TryGetValue(consumer.SessionId.Value, out var current)
        && ReferenceEquals(current, consumer)
        && (lastReply || consumer.Window is not { } w || w.Remaining > TimeSpan.Zero);

    private async Task<Func<bool>?> CheckRequestAsync(ConsumerUpstream consumer, CancellationToken ct)
    {
        var permission = await consumer.ReadPermission(false, ct);
        if (permission is null || !consumer.PinKind(permission.Employee)) return null;
        // The end of the session may not have reached the token of a waiting GET or ping yet.
        return () => !consumer.UpstreamEnded && (!permission.Employee || Current(consumer)) && permission.CanSend();
    }

    private async Task<bool> CheckEmployeeAsync(ConsumerUpstream consumer, bool reserve,
        NotificationWindow deadline, CancellationToken ct, bool lastReply = false)
    {
        if (!Current(consumer, lastReply) || ct.IsCancellationRequested) return false;

        // Bound both synchronous and asynchronous policy work. The detached
        // read has no side effects on the consumer, even if it ignores cancellation.
        async Task<HttpDispatchPermission?> ReadAsync()
        {
            try { return await consumer.ReadPermission(reserve, ct); }
            catch (Exception) { return null; }
        }

        try
        {
            var remaining = deadline.Remaining;
            if (remaining <= TimeSpan.Zero) return false;
            var result = await consumer.Own(Task.Run(ReadAsync, ct)).WaitAsync(remaining, NotificationClock, ct);
            return result is { Employee: true } && result.CanSend() && !ct.IsCancellationRequested &&
                deadline.Remaining > TimeSpan.Zero && Current(consumer, lastReply);
        }
        catch (Exception) { return false; }
    }

    private async Task<bool> RenewNotificationsAsync(ConsumerUpstream consumer, CancellationToken ct)
    {
        if (consumer.UpstreamEnded) return false;
        var start = new NotificationWindow(NotificationClock);
        // A renewal cannot extend the previous deadline until it has succeeded.
        // The repository also requires a full window of authorization remaining.
        return await CheckEmployeeAsync(consumer, true, consumer.Window ?? start, ct)
            && Current(consumer) && consumer.TryRenew(start, ct);
    }

    private async Task WatchNotificationsAsync(ConsumerUpstream consumer, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var delay = consumer.Window!.Remaining -
                    (MemberDispatchProtocol.Lifetime - MemberDispatchProtocol.RenewAfter);
                if (delay > TimeSpan.Zero) await Task.Delay(delay, NotificationClock, ct);
                if (await RenewNotificationsAsync(consumer, ct)) continue;
                await RetireTransportAsync(consumer, notification: ct);
                return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    /// <summary>
    /// One stream, with its own place and, for an employee, its own renewed permission. False
    /// means that there is nothing to try again: the server offers no stream, or the session ended.
    /// </summary>
    private async Task<bool> ListenOnceAsync(ConsumerUpstream consumer, Action<HttpRequestMessage> injectAuth,
        Func<CancellationToken, Task> onConnected, CancellationToken ct)
    {
        // A server with too many streams already keeps this session, and its next try may find a place.
        if (!await _notificationStreams.WaitAsync(0, ct)) return true;
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            if (consumer.Employee)
            {
                if (!await RenewNotificationsAsync(consumer, watch.Token))
                {
                    await RetireTransportAsync(consumer, notification: ct);
                    return false;
                }
                consumer.RenewalTask = WatchNotificationsAsync(consumer, watch.Token);
            }
            // 405: POST-only is a normal negotiated transport option.
            return await consumer.Client.ListenForNotificationsAsync(injectAuth,
                PayloadLimitPolicy.DefaultPerMessageBytes, PayloadLimitPolicy.DefaultSessionHardLimitBytes, ct, onConnected);
        }
        finally
        {
            _notificationStreams.Release();
            await watch.CancelAsync();
            await consumer.RenewalTask;
            consumer.RenewalTask = Task.CompletedTask;
            // A late 405 or final EOF can win the race against an already due
            // timer. Never turn an expired worker back into a live POST session.
            if (consumer.Window is { } window && window.Remaining <= TimeSpan.Zero)
                await RetireTransportAsync(consumer, notification: ct);
            // A stream stopped while still authorized no longer needs renewal.
            // A queued final reply has a separate, fresh permission check.
            else
                consumer.Window = null;
        }
    }

    /// <summary>
    /// Whether the server still answers the requests of this session. An error is an answer too: a
    /// server need not know ping. A server that says the session is gone makes this throw. Like a
    /// token refresh, this takes no POST permit: a session sends one at a time, with the pauses of
    /// its stream.
    /// </summary>
    private async Task<bool> AnswersRequestsAsync(ConsumerUpstream consumer, Action<HttpRequestMessage> injectAuth,
        CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(UpstreamCallTimeout);
        var ping = HttpMcpMessage.Request($"korat-ping-{Guid.NewGuid():N}", "ping");
        try
        {
            var answer = await SendWithOAuthRetryAsync(consumer, () => consumer.Client.SendFromLoopAsync(ping, injectAuth,
                PayloadLimitPolicy.DefaultPerMessageBytes, timeout.Token), timeout.Token);
            return answer.Answers(ping);
        }
        catch (Exception ex) when (ex is not (HttpMcpDispatchDeniedException or HttpMcpSessionEndedException))
        {
            // The ping can hear of the end late and still fail for a reason of its own. That says
            // nothing any more, and as an error of the loop it would keep the stop from being confirmed.
            ct.ThrowIfCancellationRequested();
            return false;
        }
    }

    /// <summary>Changes made while there was no stream are lost, so the app reads the lists again.</summary>
    private async Task TellListsMayHaveChangedAsync(ConsumerUpstream consumer)
    {
        foreach (var list in consumer.Client.AnnouncedLists)
            await PushResponseWithGrainOwnedCapAsync(consumer.SessionId, consumer,
                Encoding.UTF8.GetBytes($$"""{"jsonrpc":"2.0","method":"notifications/{{list}}/list_changed"}"""), Output.LoopNotification);
    }

    private async Task<bool> PushAuthorizedAsync(ConsumerUpstream consumer, byte[] bytes, Output kind,
        CancellationToken loop)
    {
        // The end of the loop takes back a message that still waits. It never cancels a write that
        // has begun, because that could end the app's connection with all its other sessions.
        var write = consumer.Employee ? consumer.Lifetime.Token : CancellationToken.None;
        var admission = loop.CanBeCanceled ? loop : write;
        var localWrite = new SessionRoutingTable.HttpLocalWrite(write, kind is Output.Reply or Output.LastReply);
        if (!consumer.Employee)
            return await consumer.Own(routingTable.PushHttpCloudResponseAsync(consumer.SessionId, consumer.ConnectionId,
                bytes, admission, null, localWrite)).WaitAsync(consumer.Lifetime.Token);

        // Authorization happens inside routing after the local writer wait,
        // or immediately before remote publication. Send any terminal notice
        // only after that writer lock has been returned.
        var denied = false;
        async Task<bool> Authorize(CancellationToken token)
        {
            var allowed = await CheckEmployeeAsync(consumer, false, new NotificationWindow(NotificationClock), token,
                kind == Output.LastReply);
            denied = !allowed;
            return allowed;
        }

        var delivered = await consumer.Own(routingTable.PushHttpCloudResponseAsync(consumer.SessionId, consumer.ConnectionId,
            bytes, admission, token => consumer.Own(Authorize(token)), localWrite)).WaitAsync(consumer.Lifetime.Token);
        if (denied) await RetireTransportAsync(consumer, notification: loop);
        return delivered;
    }

    private async Task RetireTransportAsync(ConsumerUpstream consumer, string reason = "upstream_notifications_unavailable",
        CancellationToken notification = default)
    {
        // Exactly one closer owns the original generation. Do not wait for a
        // stalled push, read or notification retry delay before cancelling both.
        if (!_consumers.TryGetValue(consumer.SessionId.Value, out var current) ||
            !ReferenceEquals(current, consumer) || !consumer.TryRetire(notification)) return;
        try { routingTable.EndSession(consumer.SessionId, SessionCloseReason.Completed); }
        catch (Exception) { logger.LogWarning("HttpMcpProxyGrain: notification route cleanup failed"); }
        await PersistClosedAsync(consumer);
        if (!_consumers.TryRemove(new KeyValuePair<string, ConsumerUpstream>(consumer.SessionId.Value, consumer))) return;
        try
        {
            using var timeout = new CancellationTokenSource(MemberDispatchProtocol.Lifetime);
            await consumer.Own(routingTable.SendToConnectionAsync(consumer.ConnectionId, new GatewayToNodeMessage
            {
                CloseSession = new CloseSession
                {
                    SessionId = consumer.SessionId.Value,
                    Reason = reason
                }
            }, timeout.Token)).WaitAsync(timeout.Token);
        }
        catch (Exception) { logger.LogWarning("HttpMcpProxyGrain: notification transport close was undeliverable"); }
    }
}
