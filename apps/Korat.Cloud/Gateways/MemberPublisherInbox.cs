using Korat.Domain;
using Korat.Relay.V1;

namespace Korat.Cloud.Gateways;

// Only the gateway's reader mutates the lists. A blocked consumer must not
// hold up renewal challenges, heartbeats, or an unrelated owner's reply.
internal sealed class MemberPublisherInbox(SessionRoutingTable routes, NodeId publisher, Guid epoch,
    Func<CloseSession, CancellationToken, Task> close, ILogger logger, CancellationToken disconnected)
    : IAsyncDisposable
{
    private const int Capacity = 32;
    private const long ByteBudget = 32L * 1024 * 1024;
    private sealed record Pending(string Session, Task Done, int Bytes, bool Closing);
    private readonly List<Pending> _outputs = [];
    private readonly List<Task> _renewals = [];
    private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(disconnected);

    internal bool TryHandle(NodeToGatewayMessage message)
    {
        _outputs.RemoveAll(item => item.Done.IsCompleted);
        _renewals.RemoveAll(item => item.IsCompleted);
        if (message.MemberLeaseCheck is { } check)
        {
            // No extension is granted when the renewal pool is full.
            if (_renewals.Count < Capacity) _renewals.Add(RenewAsync(check));
            return true;
        }

        if (message.MemberOutput is { } output)
        {
            if (output.Frame is not { SessionId.Length: > 0 } frame) return true;
            var id = frame.SessionId;
            var last = _outputs.LastOrDefault(item => item.Session == id);
            if (last is { Closing: true }) return true;
            var bytes = output.CalculateSize();
            if (_outputs.Count >= Capacity ||
                _outputs.Sum(item => (long)item.Bytes) + bytes > ByteBudget)
            {
                // Never deliver later fragments after dropping part of a reply.
                routes.CancelPublisherOffer(publisher, id, epoch);
                return true;
            }
            _outputs.Add(new(id, ForwardAsync(last?.Done ?? Task.CompletedTask, output), bytes, false));
            return true;
        }

        if (message.CloseSession is { } notice &&
            _outputs.LastOrDefault(item => item.Session == notice.SessionId) is { } tail)
        {
            // Normal EOF follows the last bytes. Reserve at most one close
            // per pending session even if the data budget is exhausted.
            if (!tail.Closing)
                _outputs.Add(new(tail.Session, CloseAsync(tail.Done, tail.Session), 0, true));
            return true;
        }
        return false;
    }

    private async Task RenewAsync(MemberLeaseCheck check)
    {
        try { await routes.RenewPublisherLeaseAsync(publisher, epoch, check, _stop.Token); }
        catch (Exception ex) { Failed(check.SessionId, ex); }
    }

    private async Task ForwardAsync(Task previous, MemberOutput output)
    {
        try
        {
            await previous;
            if (!_stop.IsCancellationRequested &&
                !await routes.ForwardMemberOutputAsync(publisher, epoch, output, _stop.Token))
                routes.CancelPublisherOffer(publisher, output.Frame.SessionId, epoch);
        }
        catch (Exception ex) { Failed(output.Frame.SessionId, ex); }
    }

    private async Task CloseAsync(Task previous, string id)
    {
        try
        {
            await previous;
            if (_stop.IsCancellationRequested) return;
            routes.CancelPublisherOffer(publisher, id, epoch);
            await close(new CloseSession { SessionId = id, Reason = "member-closed" }, _stop.Token);
        }
        catch (Exception ex) { Failed(id, ex); }
    }

    private void Failed(string id, Exception ex)
    {
        routes.CancelPublisherOffer(publisher, id, epoch);
        if (!_stop.IsCancellationRequested)
            logger.LogWarning("Member response stopped errorType={Type}", ex.GetType().Name);
    }

    internal Task DrainAsync() => Task.WhenAll(_renewals.Concat(_outputs.Select(item => item.Done)));

    public async ValueTask DisposeAsync()
    {
        try { await _stop.CancelAsync(); }
        catch (Exception ex)
        {
            logger.LogWarning("Member cancellation callback failed errorType={Type}", ex.GetType().Name);
        }
        try { await DrainAsync(); }
        finally { _stop.Dispose(); }
    }
}
