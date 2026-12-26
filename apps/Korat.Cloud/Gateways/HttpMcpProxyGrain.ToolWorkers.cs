using System.Text.Json;
using System.Text.Json.Nodes;
using Korat.Cloud.Mcp.Http;
using Korat.Domain;
using Korat.Cloud.Mcp.Space;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;

namespace Korat.Cloud.Gateways;

public sealed partial class HttpMcpProxyGrain
{
    private readonly MemberToolWorkers _toolWorkers = new();

    public Task<MemberToolWorkerStamp?> ReadMemberToolStampAsync(string sessionId, string connectionId,
        Guid activationId, string grantId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(sessionId) || !_consumers.TryGetValue(sessionId, out var consumer))
            return Task.FromResult<MemberToolWorkerStamp?>(null);

        var stamp = consumer.Tools.Read(sessionId, connectionId, activationId, grantId, consumer.Window);
        // The detached worker can retire or be replaced during the lookup.
        return Task.FromResult(stamp is not null && consumer.Employee && Current(consumer) ? stamp : null);
    }

    // One registry per server activation. The Orleans turn, POST worker and GET
    // reader may run concurrently. A witnessed POST starts under the same lock as a list change.
    // No asynchronous I/O is awaited while holding the lock.
    internal sealed class MemberToolWorkers
    {
        internal static bool IsSelectedCall(HttpMcpMessage message, MemberToolDispatchStamp evidence) =>
            message.Id?.GetValueKind() is JsonValueKind.String or JsonValueKind.Number &&
            message.Root["jsonrpc"] is JsonValue version && version.TryGetValue<string>(out var rpc) && rpc == "2.0" &&
            !message.Root.ContainsKey("result") && !message.HasError &&
            message.Root["method"] is JsonValue method && method.TryGetValue<string>(out var verb) && verb == "tools/call" &&
            message.Root["params"] is JsonObject parameters && parameters["name"] is JsonValue name &&
            name.TryGetValue<string>(out var tool) && !string.IsNullOrWhiteSpace(tool) && tool == evidence.ToolName;

        private readonly record struct Key(Guid Activation, Guid Version, string Grant);
        private sealed class Changes
        {
            public int Workers;
            public Guid Version = Guid.NewGuid();
        }

        private readonly Dictionary<Key, Changes> _grants = [];

        internal sealed class Worker(MemberToolWorkers registry)
        {
            private MemberHttpExecutionBinding? _binding;
            private Key? _invalidationOnly;
            private Guid? _stream;
            private bool _recorded;
            private bool _stopped;

            private static Key Grant(MemberHttpExecutionBinding pin) =>
                new(pin.ActivationId, pin.ActivationVersion, pin.GrantId);

            public void Bind(HttpExecutionReservation reservation, ConsumerExecution execution, string? serverId)
            {
                if (reservation.Binding is { } pin)
                {
                    Bind(pin, execution, serverId);
                    return;
                }
                if (reservation.LegacyChanges is not { } legacy || legacy.SessionId != execution.SessionId.Value ||
                    legacy.ConnectionId != execution.ConnectionId.Value || legacy.ServerId != serverId ||
                    legacy.ActivationId == Guid.Empty || legacy.ActivationVersion == Guid.Empty ||
                    string.IsNullOrWhiteSpace(legacy.GrantId)) return;
                lock (registry._grants)
                    if (!_stopped && _binding is null)
                        _invalidationOnly ??= new(legacy.ActivationId, legacy.ActivationVersion, legacy.GrantId);
            }

            internal void Bind(MemberHttpExecutionBinding pin, ConsumerExecution execution, string? serverId)
            {
                if (pin.ExecutionId != execution.ExecutionId || pin.SessionId != execution.SessionId.Value ||
                    pin.ConnectionId != execution.ConnectionId.Value || pin.ServerId != serverId ||
                    pin.Transport != McpServerTransports.HttpCloud || string.IsNullOrWhiteSpace(serverId) ||
                    pin.ActivationId == Guid.Empty || pin.ActivationVersion == Guid.Empty ||
                    string.IsNullOrWhiteSpace(pin.GrantId) || string.IsNullOrWhiteSpace(pin.ConnectionId)) return;

                lock (registry._grants)
                {
                    if (_stopped || _binding is not null || _invalidationOnly is not null) return;
                    var key = Grant(pin);
                    if (!registry._grants.TryGetValue(key, out var changes))
                        registry._grants.Add(key, changes = new());
                    changes.Workers++;
                    _binding = pin;
                }
            }

            public Guid BeginStream()
            {
                lock (registry._grants)
                {
                    _recorded = false;
                    _stream = Guid.NewGuid();
                    return _stream.Value;
                }
            }

            public void RecordStream(Guid stream)
            {
                lock (registry._grants)
                    if (!_stopped && _stream == stream) _recorded = true;
            }

            public Guid? CloseStream()
            {
                lock (registry._grants)
                {
                    var stream = _stream;
                    _stream = null;
                    _recorded = false;
                    return stream;
                }
            }

            // A POST can arrive even without a GET. Invalidate sibling sessions
            // synchronously, independently of any push or lost-change write.
            public (Guid? Stream, ToolChangeOrigin Origin) ReceiveChange(HttpMethod source)
            {
                lock (registry._grants)
                {
                    if (_binding is { } pin) registry._grants[Grant(pin)].Version = Guid.NewGuid();
                    else if (_invalidationOnly is { } legacy && registry._grants.TryGetValue(legacy, out var changes))
                        changes.Version = Guid.NewGuid();
                    return (_stream, source == HttpMethod.Post ? ToolChangeOrigin.PostResponse
                        : _recorded ? ToolChangeOrigin.RecordedGet : ToolChangeOrigin.UnrecordedGet);
                }
            }

            public MemberToolWorkerStamp? Read(string session, string connection, Guid activation,
                string grant, NotificationWindow? window)
            {
                lock (registry._grants)
                {
                    if (_binding is not { } pin || pin.SessionId != session || pin.ConnectionId != connection ||
                        pin.ActivationId != activation || pin.GrantId != grant || !_recorded ||
                        _stream is not { } stream || window is null || window.Remaining <= TimeSpan.Zero)
                        return null;
                    return new(pin.ExecutionId, stream, pin.ActivationVersion, registry._grants[Grant(pin)].Version);
                }
            }

            public bool Matches(MemberToolDispatchStamp evidence, NotificationWindow? window)
            {
                lock (registry._grants)
                {
                    return _binding is { } pin && !string.IsNullOrWhiteSpace(pin.ConsumerId) && pin.ConsumerId == evidence.ConsumerId &&
                        pin.ServerId == evidence.ServerId && evidence.Worker is not null &&
                        Read(evidence.SessionId, evidence.ConnectionId, evidence.ActivationId, evidence.GrantId, window)
                            == evidence.Worker;
                }
            }

            public HttpMcpToolWitness ObserveDispatch(Func<bool> isCurrent) => new(registry._grants, isCurrent);

            public void Stop()
            {
                lock (registry._grants)
                {
                    _stopped = true;
                    _invalidationOnly = null;
                    if (_binding is not { } pin) return;
                    _binding = null;
                    var key = Grant(pin);
                    if (--registry._grants[key].Workers == 0) registry._grants.Remove(key);
                }
            }
        }
    }
}
