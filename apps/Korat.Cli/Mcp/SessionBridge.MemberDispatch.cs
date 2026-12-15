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

    private sealed class MemberSession(McpServerSpec spec, MemberDispatchOffer first,
        CancellationToken dispatcher, CancellationToken disconnected)
    {
        public McpServerSpec Spec { get; } = spec;
        public string Id { get; } = first.SessionId;
        public string LeaseId { get; } = first.OfferId;
        public CancellationTokenSource Stream { get; } =
            CancellationTokenSource.CreateLinkedTokenSource(dispatcher, disconnected);
        public ChallengeWindow? Lease;
        public ITimer? Expiry;
        public ITimer? Renew;
        public Renewal? Renewal;
        public ulong RenewalSequence;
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
        public ChallengeWindow? Window;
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

            if (member is null)
            {
                _members.Add(id, member = new MemberSession(spec, offer, ct, _gateway.Disconnected));
                // Outlive the first dispatch worker, including completely idle sessions.
                member.Stream.Token.Register(() => EndMember(member));
                if (member.Closing is not null) return member.Closing;
            }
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
            if (pending.Offer.SequenceNumber == 1)
            {
                try { InstallLeaseLocked(member, pending.Window!); }
                catch
                {
                    _ = EndMemberLocked(id);
                    return;
                }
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
            RequireProfile(member);
            using var timeout = new CancellationTokenSource(MemberDispatchProtocol.Lifetime, _clock);
            // Never run process callbacks inline on a stream-disconnect callback.
            // Seal the member first. EndMemberLocked cancels the worker asynchronously.
            using var dispatchStop = ct.Register(() => EndMember(member));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, member.Stop.Token);
            var token = linked.Token;

            // Renewal can keep a running process alive but can never extend
            // the separate decision permitting this particular start/write.
            void RequireInput()
            {
                RequireProfile(member);
                lock (_memberGate)
                    if (!IsLiveLocked(member) || member.Lease is null || token.IsCancellationRequested ||
                        attempt.Window!.Elapsed >= MemberDispatchProtocol.Lifetime)
                        throw new OperationCanceledException();
            }

            MemberDispatchCheck check;
            lock (_memberGate)
            {
                if (!IsLiveLocked(member) || token.IsCancellationRequested) throw new OperationCanceledException();
                attempt.Window = new ChallengeWindow(_clock);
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
                RequireInput();
                var process = _launch is null
                    ? new McpServerProcess(spec.LaunchCommand, spec.LaunchArguments, RequireInput)
                    : _launch(spec);
                lock (_memberGate)
                {
                    if (member.Closing is null)
                    {
                        var context = member.Context = new SessionContext(id, process);
                        context.PumpTask = Task.Run(() => PumpMemberAsync(member, context));
                    }
                }
                // Start can race a close. A late process never joins the session.
                if (member.Context is null)
                {
                    await process.DisposeAsync();
                    return;
                }
            }

            await member.Context.Process.WriteCheckedAsync(bytes, token, RequireInput).WaitAsync(token);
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
        var notification = Task.Run(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(MemberDispatchProtocol.Lifetime);
                await _gateway.SendCloseSessionAsync(id, "member-closed", timeout.Token).WaitAsync(timeout.Token);
            }
            catch { /* best effort */ }
        });
        if (member is null)
        {
            _closing.Add(notification);
            return notification;
        }

        member.Lease = null;
        member.Expiry?.Dispose();
        member.Renew?.Dispose();
        // CancelAsync marks the token immediately but runs callbacks asynchronously.
        // Neither those callbacks nor a blocked gateway close may hold up disposal.
        var callbacks = member.Stop.CancelAsync();
        var disposeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var close = Task.Run(async () =>
        {
            try
            {
                var disposal = member.Context?.Process.DisposeAsync() ?? ValueTask.CompletedTask;
                disposeStarted.TrySetResult();
                await disposal;
            }
            catch { /* best effort */ }
            finally { disposeStarted.TrySetResult(); }
            try { await callbacks; }
            catch { /* a faulty cancellation callback cannot skip teardown */ }
            member.Stop.Dispose();
            member.Stream.Dispose();
        });
        // Keep the receive loop available to process other members' decisions
        // during a child's exit grace period. ShutdownAllAsync tracks the full close.
        member.Closing = disposeStarted.Task;
        _closing.Add(Task.WhenAll(close, notification));
        return member.Closing;
    }
}
