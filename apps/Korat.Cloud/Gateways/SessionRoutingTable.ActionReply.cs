using Korat.Cloud.Mcp.Space;
using Korat.Domain;

namespace Korat.Cloud.Gateways;

public sealed partial class SessionRoutingTable
{
    // Route once. A local registration, even an incompatible one, rules out
    // publication. A remote attempt never falls back to an ordinary frame.
    internal async Task<MemberReplyOutcome> PushActionReplyAsync(SessionId session, ConnectionId connection,
        MemberActionReply reply, MemberActionRelease? release, Func<CancellationToken, Task<bool>> authorize,
        long remaining, Action chargeOffer, CancellationToken ct)
    {
        var dispatch = reply.Dispatch;
        if (dispatch.Evidence.SessionId != session.Value || dispatch.Evidence.ConnectionId != connection.Value ||
            (release is null ? !reply.IsRefusal : !ReferenceEquals(release.Reply, reply)))
            return MemberReplyOutcome.Rejected;
        if (!_agentStreamsByConnection.TryGetValue(connection, out var entry))
            return release is not null && _transfers is not null && _backplane is NatsRelayBackplane nats
                ? await PublishActionTransferAsync(nats, release, authorize, remaining, chargeOffer, ct)
                : MemberReplyOutcome.Rejected;
        if (release is not null && entry.TransferTarget?.Handle != release.Handle)
            return MemberReplyOutcome.Rejected;
        return await DeliverActionReplyAsync(entry, reply, release is null ? null : release.WriteAsync,
            authorize, remaining, chargeOffer, ct);
    }

    private async Task<MemberReplyOutcome> DeliverActionReplyAsync(AgentStreamEntry entry, MemberActionReply reply,
        AdmitMemberReply? release, Func<CancellationToken, Task<bool>>? authorize, long remaining,
        Action? chargeOffer, CancellationToken ct)
    {
        var dispatch = reply.Dispatch;
        var connection = entry.Connection;
        var session = new SessionId(dispatch.Evidence.SessionId);
        if (entry.Writer is not IMemberActionReplyWriter writer || entry.AdmitFrame is not { } admit ||
            entry.TransferTarget is not { } target || target.ReceiverId != dispatch.ReceiverId ||
            dispatch.Evidence.ConnectionId != connection.Value ||
            SpaceMcpConsumerIdentity.SyntheticConnectionId(target.Handle) != connection)
            return MemberReplyOutcome.Rejected;

        bool Bound() => CanWriteToAgentRegistration(entry) && entry.BackendSessions?.Contains(session.Value) == true;
        if (!await entry.WriteLock.WaitAsync(Domain.Persistence.MemberDispatchProtocol.Lifetime, ct))
            return MemberReplyOutcome.Rejected;
        TaskCompletionSource? admitted = null;
        Relay.V1.PayloadLimitExceeded? limit = null;
        var grainLimit = false;
        var outcome = MemberReplyOutcome.Unknown;
        // Admission and the typed callback can both unregister after an
        // await. Keep self-removal scoped to this registration even if
        // another receiver now owns the address, locally or over NATS.
        var previous = _agentCallback.Value;
        _agentCallback.Value = entry;
        try
        {
            lock (_agentRegistrationGate)
            {
                if (!Bound()) return MemberReplyOutcome.Rejected;
            }
            using (var budget = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                budget.CancelAfter(TimeSpan.FromSeconds(8));
                if ((authorize is not null && !await AuthorizeOutputAsync(authorize, budget.Token)) ||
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
                    chargeOffer?.Invoke();
                    admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    entry.AdmittedWrite = admitted;
                }
                return writer.WriteReplyAsync(reply) ?? throw new InvalidOperationException();
            }

            if (release is not null)
                outcome = await release(Begin, ct);
            else
                outcome = Begin(static () => true) is { } refusal && await refusal ? MemberReplyOutcome.Delivered : MemberReplyOutcome.Rejected;
            if (grainLimit) return MemberReplyOutcome.CapExceeded;
            return limit is null ? outcome : MemberReplyOutcome.Rejected;
        }
        catch (Exception)
        {
            // Close and timeout can cancel admission after a remote claim.
            // With no writer entry the claim may be withheld. Once Begin
            // admitted a write, keep the independent uncertainty record.
            return admitted is null ? MemberReplyOutcome.Rejected : outcome;
        }
        finally
        {
            _agentCallback.Value = previous;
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
