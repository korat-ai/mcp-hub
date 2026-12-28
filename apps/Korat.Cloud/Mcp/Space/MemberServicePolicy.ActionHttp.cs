using Korat.Cloud.Gateways;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;

namespace Korat.Cloud.Mcp.Space;

internal sealed partial class MemberServicePolicy
{
    private async Task<MemberActionHttpAdmission?> AdmitActionAsync(MemberBindingKey key, MemberServicePin pin,
        ConsumerId consumer, string handle, MemberAccessEvidence access, DateTimeOffset observed,
        MemberActionResult result, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !Coherent(pin, consumer) || result.Source.IsRefusal ||
            handle is not { Length: 32 } || !handle.All(char.IsAsciiHexDigitUpper)) return null;

        // Retain the identity independently of commit and scope disposal.
        // A lost reply never gives the caller a second chance to send.
        var progress = new MemberActionInvocation(scopes, result.Source.Dispatch.AttemptId, result.Digest);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            MemberActionHttpAdmission? admission = null;
            await using (var scope = scopes.CreateAsyncScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
                var permit = await store.AdmitActionHttpAsync(key, pin, consumer, handle, access, observed, result,
                    progress.Reservation, budget.Token);
                if (permit is null) return null;
                admission = new(scopes, progress, result, permit.Value.Start, permit.Value.Receipt);
            }
            if (admission is not null && !budget.IsCancellationRequested) return admission;
        }
        catch (Exception)
        {
            // A lost acknowledgement can leave this reservation in storage.
            // The owner knows it never passed the body to the writer.
        }
        await progress.RecordAsync("skipped");
        return null;
    }
}

// Stays local to one authenticated request. The confirmation callback only
// leaves this object after the writer has returned and progress is durable.
internal sealed class MemberActionHttpAdmission(IServiceScopeFactory scopes, MemberActionInvocation progress,
    MemberActionResult result, MemberStartPermit start, MemberResponseAdmission receipt)
{
    private int _used;

    private async Task<bool> CanWriteAsync(ISpaceMcpAggregatorGrain grain,
        Func<CancellationToken, Task<bool>> bound, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(8));
        var token = budget.Token;
        try
        {
            if (start.Ticket.Key is not { } key || !start.Current() ||
                !await bound(token).WaitAsync(token)) return false;
            // The retained listing can lag behind the worker. Never accept a delayed
            // witness alone, or use a replacement session with the same account.
            var expected = start.Dispatch.Evidence.Worker;
            if (await grain.ReadMemberToolWitnessAsync(key, token).WaitAsync(token) != expected ||
                await grain.ReadMemberActionWorkerAsync(key, token).WaitAsync(token) != expected) return false;
            // Withdrawal and session closure can commit while the replies are in flight.
            // Check the original decision and receiver after both remote waits.
            await using (var scope = scopes.CreateAsyncScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
                if (!await store.ActionStartCurrentAsync(start, true, token)) return false;
            }
            return !token.IsCancellationRequested;
        }
        catch (Exception) { return false; }
    }

    internal async Task<(bool Started, MemberResponseAdmission? Receipt)> WriteAsync(
        ISpaceMcpAggregatorGrain grain, Func<CancellationToken, Task<bool>> bound, Func<bool> ready,
        Func<ReadOnlyMemory<byte>, ValueTask> begin, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _used, 1) != 0) return default;
        bool allowed;
        try { allowed = await CanWriteAsync(grain, bound, ct) && ready() && start.Current() && !ct.IsCancellationRequested; }
        catch (Exception) { allowed = false; }
        if (!allowed)
        {
            await progress.RecordAsync("skipped");
            return default;
        }

        ValueTask write;
        try { write = begin(result.Bytes.Memory); }
        catch
        {
            await progress.RecordAsync("uncertain");
            throw;
        }
        // Release the edit barrier on invocation, before waiting for I/O.
        // A fault or partial body never advances to returned or confirmation.
        var invoked = await progress.RecordAsync("invoked");
        await write;
        var recorded = invoked && await progress.RecordAsync("returned");
        return (true, recorded ? receipt : null);
    }
}
