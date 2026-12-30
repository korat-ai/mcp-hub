using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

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
    private static readonly ConcurrentDictionary<string, string> Taken = new();

    public static void FailNextSaves(string rowId, int times = 1) => Armed[rowId] = times;

    /// <summary>
    /// The next save of this row meets a unique index of PostgreSQL, which the in-memory database does
    /// not have: another row got the same value after the caller had looked for it.
    /// </summary>
    public static void RefuseNextSave(string rowId, string uniqueIndex) => Taken[rowId] = uniqueIndex;

    public static bool IsArmed(string rowId) => Taken.ContainsKey(rowId);

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if ((!Armed.IsEmpty || !Taken.IsEmpty) && eventData.Context is { } db)
        {
            foreach (var entry in db.ChangeTracker.Entries())
            {
                if (entry.Metadata.FindProperty("Id") is null
                    || entry.Property("Id").CurrentValue?.ToString() is not { } id)
                    continue;
                if (Taken.TryRemove(id, out var index))
                    throw new DbUpdateException("Simulated conflict.", new PostgresException("duplicate key", "ERROR", "ERROR",
                        PostgresErrorCodes.UniqueViolation, constraintName: index));
                if (!Armed.TryGetValue(id, out var left) || left <= 0
                    || !Armed.TryUpdate(id, left - 1, left))
                    continue;
                throw new TimeoutException("Simulated database outage.");
            }
        }

        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }
}
