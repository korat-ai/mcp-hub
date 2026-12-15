using Korat.Cli.Commands;
using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.Relay.V1;

namespace Korat.Cli.Mcp;

internal sealed partial class SessionBridge
{
    // One instance per authenticated stream. Never evict a tombstone and reopen a closed
    // session. At capacity, stop accepting new member sessions until reconnect.
    private const int MaxSessions = 256, MaxClosed = 8192;
    private readonly object _memberGate = new();
    private readonly Dictionary<string, MemberSession> _members = new();
    private readonly HashSet<string> _closed = new();
    private readonly HashSet<Task> _closing = new();
    private readonly Func<IReadOnlyList<LocalMcpServer>>? _readServers;
    private readonly Func<McpServerSpec, IMcpServerProcess>? _launch;
    private readonly TimeProvider _clock;

    private sealed class MemberSession(McpServerSpec spec)
    {
        public McpServerSpec Spec { get; } = spec;
        public SessionContext? Context;
        public ulong Sequence;
        public string? LastOfferId;
        public Task Tail = Task.CompletedTask;
        public Task? Closing;
        public Attempt? Pending;
        public CancellationTokenSource Stop { get; } = new();
    }

    private sealed class Attempt(MemberDispatchOffer offer)
    {
        public MemberDispatchOffer Offer { get; } = offer.Clone();
        public string? Challenge;
        public TaskCompletionSource<ReadOnlyMemory<byte>> Reply { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private bool IsCurrentRoute(McpServerSpec spec) =>
        spec.MemberServerId is not null && _routingMap.TryGetValue(spec.MemberServerId, out var mapped) &&
        ReferenceEquals(mapped, spec) && _routingMap.Values.Count(s =>
            string.Equals(s.DisplayName, spec.DisplayName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(s.MemberProfileId, spec.MemberProfileId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(s.MemberServerId, spec.MemberServerId, StringComparison.OrdinalIgnoreCase)) == 1;

    // Called inline for both replay and live messages. Reserve the session before yielding
    // so a following close or an ordinary frame cannot race the admission worker.
    internal Task HandleMemberOffer(MemberDispatchOffer offer, CancellationToken ct)
    {
        var id = offer.SessionId;
        lock (_memberGate)
        {
            if (_disposed || !McpServerSpec.IsId(id) || _closed.Contains(id) ||
                _sessionSpecs.ContainsKey(id) || _sessions.ContainsKey(id)) return Task.CompletedTask;

            _closing.RemoveWhere(t => t.IsCompleted);
            _members.TryGetValue(id, out var member);
            if (_readServers is null || ct.IsCancellationRequested || _gateway.Disconnected.IsCancellationRequested ||
                !McpServerSpec.IsId(offer.OfferId) || !McpServerSpec.IsId(offer.McpServerId) ||
                !_routingMap.TryGetValue(offer.McpServerId, out var spec) || spec.MemberServerId != offer.McpServerId ||
                !IsCurrentRoute(spec) || _e2eCiphers.ContainsKey(id) || _e2eConfirmPending.ContainsKey(id) ||
                (member is null && (_members.Count + _closing.Count >= MaxSessions || _closed.Count + _members.Count >= MaxClosed)) ||
                (member is not null && (member.Spec != spec || member.Pending is not null || member.LastOfferId == offer.OfferId)) ||
                offer.SequenceNumber == 0 || offer.SequenceNumber != (member?.Sequence ?? 0) + 1)
                return EndMemberLocked(id);

            if (member is null) _members.Add(id, member = new MemberSession(spec));
            var attempt = new Attempt(offer);
            member.Pending = attempt;
            member.Sequence = offer.SequenceNumber;
            member.LastOfferId = offer.OfferId;
            // The next offer can follow the decision on the wire before the previous
            // stdin flush completes. Issue its challenge only once the writer is ready.
            var previous = member.Tail;
            return member.Tail = Task.Run(() => DispatchMemberAsync(member, attempt, previous, ct));
        }
    }

    internal void HandleMemberDecision(MemberDispatchDecision decision)
    {
        lock (_memberGate)
        {
            var id = decision.Offer?.SessionId;
            if (id is null || !_members.TryGetValue(id, out var member))
            {
                // An otherwise recognizable reply with a missing/wrong session is
                // uncertain. Burn its challenge; it cannot be corrected and retried.
                var original = _members.FirstOrDefault(p => p.Value.Pending?.Challenge == decision.Challenge);
                if (original.Key is not null) _ = EndMemberLocked(original.Key);
                return;
            }
            var pending = member.Pending;
            if (pending?.Challenge is null || decision.Challenge != pending.Challenge ||
                !pending.Offer.Equals(decision.Offer) || !decision.Allowed || decision.Payload.IsEmpty)
            {
                _ = EndMemberLocked(id);
                return;
            }
            member.Pending = null;
            pending.Reply.TrySetResult(decision.Payload.Memory);
        }
    }

    private async Task DispatchMemberAsync(MemberSession member, Attempt attempt, Task previous, CancellationToken ct)
    {
        var id = attempt.Offer.SessionId;
        var spec = member.Spec;
        try
        {
            await previous;
            if (!spec.IsProvisioned(_readServers!())) throw new InvalidOperationException();

            var started = _clock.GetTimestamp();
            var utc = _clock.GetUtcNow();
            using var timeout = new CancellationTokenSource(MemberDispatchProtocol.Lifetime, _clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                timeout.Token, ct, _gateway.Disconnected, member.Stop.Token);
            var token = linked.Token;

            // Called under the same gate as close, route replacement and disposal. Check
            // elapsed and UTC time independently: suspend may stop the monotonic clock.
            void RequireLive()
            {
                var elapsed = _clock.GetElapsedTime(started);
                var wall = _clock.GetUtcNow() - utc;
                if (_disposed || !_members.TryGetValue(id, out var current) || current != member ||
                    !IsCurrentRoute(spec) || token.IsCancellationRequested ||
                    elapsed < TimeSpan.Zero || elapsed >= MemberDispatchProtocol.Lifetime ||
                    wall < TimeSpan.Zero || wall >= MemberDispatchProtocol.Lifetime)
                    throw new OperationCanceledException();
            }

            MemberDispatchCheck check;
            lock (_memberGate)
            {
                RequireLive();
                attempt.Challenge = Guid.NewGuid().ToString("N");
                check = new MemberDispatchCheck
                {
                    Offer = attempt.Offer.Clone(), Challenge = attempt.Challenge,
                    ProfileId = spec.MemberProfileId!,
                    DefinitionDigest = McpServerDefinition.Digest("Stdio",
                        spec.LaunchCommand, spec.LaunchArguments, null, null, null)
                };
            }
            await _gateway.SendMemberDispatchCheckAsync(check, token).WaitAsync(token);
            var bytes = await attempt.Reply.Task.WaitAsync(token);

            if (member.Context is null)
            {
                if (!spec.IsProvisioned(_readServers())) throw new InvalidOperationException();
                lock (_memberGate)
                {
                    RequireLive();
                    var process = _launch is null
                        ? new McpServerProcess(spec.LaunchCommand, spec.LaunchArguments, RequireLive)
                        : _launch(spec);
                    var context = member.Context = new SessionContext(id, process);
                    context.PumpTask = Task.Run(() => StdoutToFramePumpAsync(context));
                }
            }

            if (!spec.IsProvisioned(_readServers())) throw new InvalidOperationException();
            Task write;
            lock (_memberGate)
            {
                write = member.Context.Process.WriteCheckedAsync(bytes, token, RequireLive);
            }
            await write.WaitAsync(token);
        }
        catch
        {
            // A failed send, uncertain reply or partially written input is terminal.
            // Never retry this attempt, log local commands or fall back to a legacy frame.
            Task close;
            lock (_memberGate)
                close = member.Closing ?? EndMemberLocked(id);
            await close;
        }
    }

    private void RememberClosed(string id)
    {
        if (_closed.Count + _members.Count < MaxClosed && McpServerSpec.IsId(id)) _closed.Add(id);
    }

    private Task EndMemberLocked(string id)
    {
        _members.Remove(id, out var member);
        RememberClosed(id);
        if (member is null && _closing.Count >= MaxSessions) return Task.CompletedTask;
        var close = Task.Run(async () =>
        {
            if (member is not null)
            {
                try { await member.Stop.CancelAsync(); }
                catch { /* a faulty cancellation callback cannot skip teardown */ }
                member.Stop.Dispose();
            }
            try
            {
                using var timeout = new CancellationTokenSource(MemberDispatchProtocol.Lifetime);
                await _gateway.SendCloseSessionAsync(id, "member-closed", timeout.Token).WaitAsync(timeout.Token);
            }
            catch { /* best effort */ }
            if (member?.Context is { } ctx)
            {
                try { await ctx.Process.DisposeAsync(); }
                catch { /* best effort */ }
            }
        });
        if (member is not null) member.Closing = close;
        _closing.Add(close);
        return close;
    }
}
