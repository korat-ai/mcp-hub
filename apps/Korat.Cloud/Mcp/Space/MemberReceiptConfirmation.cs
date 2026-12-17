using System.Data.Common;

namespace Korat.Cloud.Mcp.Space;

internal static class MemberReceiptConfirmation
{
    // Only for a conditional first timestamp on an existing receipt. Each call
    // opens a fresh context. Never retry admission, delivery or the work itself.
    internal static async Task RecordAsync(TimeProvider clock,
        Func<DateTimeOffset, CancellationToken, Task> record, CancellationToken ct)
    {
        var observedAt = clock.GetUtcNow();
        try
        {
            await record(observedAt, ct);
        }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            error is DbException { IsTransient: true } or
                InvalidOperationException { InnerException: DbException { IsTransient: true } })
        {
            // EF can wrap the provider error. Keep both attempts inside the
            // caller's original deadline, even if the first write committed.
            await Task.Delay(Random.Shared.Next(50, 151), ct);
            ct.ThrowIfCancellationRequested();
            await record(observedAt, ct);
        }
    }
}
