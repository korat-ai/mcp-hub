using System.Collections.Immutable;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Orleans.Concurrency;
using Orleans.Runtime;

namespace Korat.Cloud.Mcp.Space;

/// <inheritdoc cref="ISpaceMcpConsumerSessionsGrain"/>
/// <remarks>
/// Reentrancy lets the aggregator's unregister callback complete while this grain awaits
/// termination. Registration, unregistration and page reads each complete in one Orleans turn.
/// </remarks>
[Reentrant]
public sealed class SpaceMcpConsumerSessionsGrain : Grain, ISpaceMcpConsumerSessionsGrain
{
    private readonly IDbContextFactory<KoratDbContext>? _databases;
    private readonly ILogger<SpaceMcpConsumerSessionsGrain> _logger;
    private readonly Dictionary<string, ConsumerSessionEntry> _sessions = new(StringComparer.Ordinal);
    private readonly SortedSet<ConsumerSessionEntry> _orderedSessions =
        new(Comparer<ConsumerSessionEntry>.Create((left, right) => left.Position.CompareTo(right.Position)));
    private readonly Guid _generation = Guid.NewGuid();
    private long _lastPosition;
    private int _activeTerminations;

    public SpaceMcpConsumerSessionsGrain(ILogger<SpaceMcpConsumerSessionsGrain> logger,
        IDbContextFactory<KoratDbContext>? databases = null)
    {
        _logger = logger;
        _databases = databases;
    }

    internal SpaceMcpConsumerSessionsGrain(
        ILogger<SpaceMcpConsumerSessionsGrain> logger, IGrainContext context, IGrainRuntime runtime,
        IDbContextFactory<KoratDbContext>? databases = null)
        : base(context, runtime)
    {
        _logger = logger;
        _databases = databases;
    }

    public Task RegisterAsync(string mcpSessionId)
    {
        if (_sessions.ContainsKey(mcpSessionId))
            return Task.CompletedTask;

        var entry = new ConsumerSessionEntry(checked(++_lastPosition), mcpSessionId);
        _sessions.Add(mcpSessionId, entry);
        _orderedSessions.Add(entry);
        return Task.CompletedTask;
    }

    public Task UnregisterAsync(string mcpSessionId)
    {
        if (_sessions.TryGetValue(mcpSessionId, out var entry))
            Remove(entry);

        DeactivateIfEmpty();
        return Task.CompletedTask;
    }

    private Task<MemberConsumerSnapshot> MembersAsync(ConsumerSessionEntry[] legacy, bool close) =>
        _databases is null ? Task.FromResult(new MemberConsumerSnapshot()) :
            MemberConsumerSnapshot.ReadAsync(_databases, this.GetPrimaryKeyString(), legacy, close);

    public async Task<ImmutableArray<string>> ListAsync()
    {
        var legacy = _sessions.Values.ToArray();
        var members = await MembersAsync(legacy, close: false);
        return [.. legacy.Select(e => e.SessionId).Where(id => !members.Shadowed.Contains(id)), .. members.Open.Keys];
    }

    public Task<ConsumerSessionPage> ReadPageAsync(ConsumerSessionCursor? cursor, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 64);

        long after = 0;
        var through = _lastPosition;
        if (cursor?.Generation == _generation)
        {
            if (cursor.After < 0 || cursor.After > cursor.Through || cursor.Through > _lastPosition)
                throw new ArgumentOutOfRangeException(nameof(cursor), "Invalid session position range.");

            after = cursor.After;
            through = cursor.Through;
        }

        if (after == through)
            return Task.FromResult(new ConsumerSessionPage(_generation, through, [], false));

        var entries = ImmutableArray.CreateBuilder<ConsumerSessionEntry>(limit);
        var range = _orderedSessions.GetViewBetween(new(after + 1, string.Empty), new(through, string.Empty));

        // Seeking to the range is logarithmic. Read at most one extra entry to detect another
        // page. The range's Count would traverse the range.
        foreach (var entry in range)
        {
            if (entries.Count == limit)
                return Task.FromResult(new ConsumerSessionPage(_generation, through, entries.MoveToImmutable(), true));

            entries.Add(entry);
        }

        return Task.FromResult(new ConsumerSessionPage(_generation, through, entries.ToImmutable(), false));
    }

    public async Task TerminateAllAsync()
    {
        var snapshot = _sessions.Values.ToArray();
        _activeTerminations++;
        try
        {
            var members = await MembersAsync(snapshot, close: true);
            foreach (var entry in snapshot)
            {
                if (!IsCurrent(entry))
                    continue;

                try
                {
                    if (!members.Shadowed.Contains(entry.SessionId))
                        await GrainFactory.GetGrain<ISpaceMcpAggregatorGrain>(entry.SessionId).TerminateAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "Space-MCP: TerminateAllAsync failed to terminate session mcpSessionId={McpSessionId}",
                        entry.SessionId);
                }
                finally
                {
                    // An unregister callback can run before this continuation. Remove only
                    // the registration we attempted to terminate.
                    if (IsCurrent(entry))
                        Remove(entry);
                }
            }

            foreach (var (handle, expected) in members.Open)
            {
                try
                {
                    if (expected is null) continue;
                    var aggregator = GrainFactory.GetGrain<ISpaceMcpAggregatorGrain>(handle);
                    var binding = await aggregator.GetBindingAsync();
                    if (binding?.Member == expected && binding.ConsumerId == this.GetPrimaryKeyString() &&
                        binding.SpaceId == expected.SpaceId)
                        await aggregator.TerminateMemberAsync(expected);
                }
                catch (Exception)
                {
                    _logger.LogWarning("Space-MCP: member session teardown could not be confirmed.");
                }
            }
        }
        finally
        {
            _activeTerminations--;
            DeactivateIfEmpty();
        }
    }

    private bool IsCurrent(ConsumerSessionEntry entry) =>
        _sessions.TryGetValue(entry.SessionId, out var current) && current.Position == entry.Position;

    private void Remove(ConsumerSessionEntry entry)
    {
        _sessions.Remove(entry.SessionId);
        _orderedSessions.Remove(entry);
    }

    private void DeactivateIfEmpty()
    {
        // A callback might remove the last entry while fan-out is suspended. Wait until
        // fan-out completes so a registration in the meantime keeps the activation alive.
        if (_sessions.Count == 0 && _activeTerminations == 0)
            DeactivateOnIdle();
    }
}
