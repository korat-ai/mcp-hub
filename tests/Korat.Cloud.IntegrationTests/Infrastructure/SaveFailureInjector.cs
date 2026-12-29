using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Korat.Cloud.IntegrationTests;

/// <summary>
/// Simulates a short database outage in the silo: the next save that touches the armed row fails,
/// the ones after it succeed. Armed per row id, so tests running in parallel do not affect each
/// other. A no-op unless armed.
/// </summary>
public sealed class SaveFailureInjector : SaveChangesInterceptor
{
    public static readonly SaveFailureInjector Instance = new();
    private static readonly ConcurrentDictionary<string, int> Armed = new();

    public static void FailNextSaves(string rowId, int times = 1) => Armed[rowId] = times;

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (!Armed.IsEmpty && eventData.Context is { } db)
        {
            foreach (var entry in db.ChangeTracker.Entries())
            {
                if (entry.Metadata.FindProperty("Id") is null
                    || entry.Property("Id").CurrentValue?.ToString() is not { } id
                    || !Armed.TryGetValue(id, out var left) || left <= 0
                    || !Armed.TryUpdate(id, left - 1, left))
                    continue;
                throw new TimeoutException("Simulated database outage.");
            }
        }

        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }
}
