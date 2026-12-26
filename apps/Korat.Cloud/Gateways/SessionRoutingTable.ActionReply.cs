using Korat.Cloud.Mcp.Space;
using Korat.Domain;

namespace Korat.Cloud.Gateways;

public sealed partial class SessionRoutingTable
{
    // There is intentionally no generic frame and no backplane fallback.
    // An old or remote receiver cannot interpret a typed action reply yet.
    internal async Task<MemberReplyOutcome> PushActionReplyAsync(SessionId session, ConnectionId connection,
        MemberActionReply reply, MemberActionRelease? release, Func<CancellationToken, Task<bool>> authorize,
        long remaining, Action chargeOffer, CancellationToken ct)
    {
        var dispatch = reply.Dispatch;
        if (dispatch.Evidence.SessionId != session.Value || dispatch.Evidence.ConnectionId != connection.Value ||
            (release is null ? !reply.IsRefusal : !ReferenceEquals(release.Reply, reply)) ||
            !_agentStreamsByConnection.TryGetValue(connection, out var entry) ||
            entry.Writer is not IMemberActionReplyWriter writer || entry.AdmitFrame is not { } admit ||
            entry.TransferTarget is not { } target || target.ReceiverId != dispatch.ReceiverId ||
            SpaceMcpConsumerIdentity.SyntheticConnectionId(target.Handle) != connection ||
            release is not null && release.Handle != target.Handle)
            return MemberReplyOutcome.Rejected;

        bool Bound() => CanWriteToAgentRegistration(entry) && entry.BackendSessions?.Contains(session.Value) == true;
        if (!await entry.WriteLock.WaitAsync(Domain.Persistence.MemberDispatchProtocol.Lifetime, ct))
            return MemberReplyOutcome.Rejected;
        TaskCompletionSource? admitted = null;
        Relay.V1.PayloadLimitExceeded? limit = null;
        var grainLimit = false;
        var outcome = MemberReplyOutcome.Unknown;
        try
        {
            lock (_agentRegistrationGate)
            {
                if (!Bound()) return MemberReplyOutcome.Rejected;
            }
            using (var budget = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                budget.CancelAfter(TimeSpan.FromSeconds(8));
                if (!await AuthorizeOutputAsync(authorize, budget.Token) ||
                    !await AuthorizeOutputAsync(token => admit(session.Value, token), budget.Token))
                    return MemberReplyOutcome.Rejected;
            }

            Task<bool>? Begin(Func<bool> current)
            {
                lock (_agentRegistrationGate)
                {
                    if (!Bound() || ct.IsCancellationRequested || !current()) return null;
                    if (reply.Bytes.Length > remaining)
                    {
                        grainLimit = true;
                        return null;
                    }
                    limit = AccountHttpResponse(session, reply.Bytes.Length);
                    if (limit is not null) return null;
                    chargeOffer();
                    admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    entry.AdmittedWrite = admitted;
                }
                return writer.WriteReplyAsync(reply) ?? throw new InvalidOperationException();
            }

            if (release is not null)
                outcome = await release.WriteAsync(Begin, ct);
            else
                outcome = Begin(static () => true) is { } refusal && await refusal ? MemberReplyOutcome.Delivered : MemberReplyOutcome.Rejected;
            if (grainLimit) return MemberReplyOutcome.CapExceeded;
            return limit is null ? outcome : MemberReplyOutcome.Rejected;
        }
        catch (Exception)
        {
            return outcome;
        }
        finally
        {
            if (admitted is not null)
            {
                lock (_agentRegistrationGate)
                {
                    if (outcome == MemberReplyOutcome.Unknown) entry.DrainUncertain = true;
                    admitted.SetResult();
                    entry.AdmittedWrite = null;
                }
            }
            entry.WriteLock.Release();
            if (limit is not null) await NotifyHttpLimitAsync(session, connection, limit, ct);
        }
    }
}
