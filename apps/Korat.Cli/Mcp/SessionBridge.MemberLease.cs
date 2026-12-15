using Google.Protobuf;
using Korat.Domain.Persistence;
using Korat.Relay.V1;

namespace Korat.Cli.Mcp;

internal sealed partial class SessionBridge
{
    // A clock may pause during sleep, or UTC may move backwards. Either clock
    // can veto a decision. A reply never gets a fresh lifetime at receipt.
    private sealed class ChallengeWindow(TimeProvider clock)
    {
        private readonly long _started = clock.GetTimestamp();
        private readonly DateTimeOffset _utc = clock.GetUtcNow();

        public TimeSpan Elapsed
        {
            get
            {
                var elapsed = clock.GetElapsedTime(_started);
                var wall = clock.GetUtcNow() - _utc;
                if (elapsed < TimeSpan.Zero || wall < TimeSpan.Zero)
                    return MemberDispatchProtocol.Lifetime;
                return elapsed > wall ? elapsed : wall;
            }
        }
    }

    private sealed record Renewal(MemberLeaseCheck Check, ChallengeWindow Window);

    private bool IsLiveLocked(MemberSession member) =>
        !_disposed && _members.TryGetValue(member.Id, out var current) && current == member &&
        !member.Stream.IsCancellationRequested && IsCurrentRoute(member.Spec) &&
        (member.Lease is null || member.Lease.Elapsed < MemberDispatchProtocol.Lifetime);

    private void RequireProfile(MemberSession member)
    {
        // Profile reads may touch disk. Never do them under the session gate.
        if (!member.Spec.IsProvisioned(_readServers!())) throw new InvalidOperationException();
    }

    private void InstallLeaseLocked(MemberSession member, ChallengeWindow start)
    {
        if (!IsLiveLocked(member)) throw new OperationCanceledException();
        member.Expiry?.Dispose();
        member.Renew?.Dispose();
        var remaining = MemberDispatchProtocol.Lifetime - start.Elapsed;
        if (remaining <= TimeSpan.Zero) throw new OperationCanceledException();
        member.Lease = start;
        // A blocked profile read, challenge send or stdout write must never
        // prevent the independent expiry callback from running.
        member.Expiry = _clock.CreateTimer(state =>
        {
            lock (_memberGate)
                if (member.Lease == start) EndMemberLocked(member.Id);
        }, null, remaining, Timeout.InfiniteTimeSpan);
        var due = MemberDispatchProtocol.RenewAfter - start.Elapsed;
        member.Renew = _clock.CreateTimer(state => _ = RenewMemberAsync(member, start),
            null, due > TimeSpan.Zero ? due : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    private async Task RenewMemberAsync(MemberSession member, ChallengeWindow previous)
    {
        try
        {
            RequireProfile(member);
            Renewal renewal;
            lock (_memberGate)
            {
                if (member.Lease != previous) return;
                if (!IsLiveLocked(member) || member.Renewal is not null)
                    throw new OperationCanceledException();
                var check = new MemberLeaseCheck
                {
                    SessionId = member.Id, LeaseId = member.LeaseId, Challenge = Guid.NewGuid().ToString("N"),
                    SequenceNumber = checked(++member.RenewalSequence)
                };
                member.Renewal = renewal = new Renewal(check, new ChallengeWindow(_clock));
            }
            var token = member.Stop.Token;
            await _gateway.SendMemberLeaseCheckAsync(renewal.Check.Clone(), token).WaitAsync(token);
        }
        catch
        {
            EndMember(member);
        }
    }

    internal void HandleMemberLeaseDecision(MemberLeaseDecision decision)
    {
        MemberSession member;
        Renewal renewal;
        var check = decision.Check;
        lock (_memberGate)
        {
            if (check is null || !_members.TryGetValue(check.SessionId, out var candidate) ||
                candidate.Renewal is not { } pending || !pending.Check.Equals(check) ||
                !decision.Allowed || !IsLiveLocked(candidate))
            {
                // Burn an identifiable challenge even when the echoed session
                // is wrong. A corrected or duplicate reply cannot be accepted.
                var affected = _members.Values.Where(m => m.Id == check?.SessionId ||
                    (m.Renewal is { } r && (check is null || r.Check.Challenge == check.Challenge))).ToArray();
                foreach (var item in affected) EndMemberLocked(item.Id);
                return;
            }

            member = candidate;
            renewal = pending;
            member.Renewal = null;
        }

        try
        {
            RequireProfile(member);
            lock (_memberGate) InstallLeaseLocked(member, renewal.Window);
        }
        catch
        {
            EndMember(member);
        }
    }

    private async Task PumpMemberAsync(MemberSession member, SessionContext context)
    {
        var reader = context.Process.StdoutChunks;
        void BeforeWrite()
        {
            RequireProfile(member);
            lock (_memberGate)
                if (!IsLiveLocked(member) || member.Context != context || member.Lease is null)
                    throw new OperationCanceledException();
        }

        try
        {
            var token = member.Stop.Token;
            await foreach (var chunk in reader.ReadAllAsync(token))
            {
                BeforeWrite();
                var output = new MemberOutput
                {
                    LeaseId = member.LeaseId,
                    Frame = new RelayFrame
                    {
                        SessionId = member.Id, SequenceNumber = checked(++context.NextSequence),
                        Direction = "server_to_client", Ciphertext = ByteString.CopyFrom(chunk)
                    }
                };
                // Drain final bytes on normal EOF. The gateway runs BeforeWrite
                // again after acquiring the writer, even for the final chunk.
                member.Output = _gateway.SendMemberOutputAsync(output, BeforeWrite, token);
                await member.Output.WaitAsync(token);
            }
        }
        catch { /* No retry or fallback to ordinary frames. */ }
        finally
        {
            EndMember(member);
        }
    }

    private void EndMember(MemberSession member)
    {
        lock (_memberGate)
            if (!member.Closed) EndMemberLocked(member.Id);
    }
}
