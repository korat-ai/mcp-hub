using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static async Task CheckWriterExitAsync()
    {
        foreach (var (stage, receipt) in new[]
        {
            ("invoked", "progress-not-recorded"),
            ("returned", "returned-pending"),
            ("confirmed", "returned-confirmed")
        })
        {
            foreach (var mode in new[] { "off", "on" })
            {
                await CheckProcessExitAsync<WriterExitReady, WriterHistory>(
                    WriterReadyFile(stage, mode), ["writer-exit", stage, mode],
                    (ready, db, factory, ct) => ReadStoppedWriterAsync(ready, stage, db, factory, ct));
                Signal($"writer-exit.{stage}.{mode}", receipt);
            }
        }
    }

    private sealed record WriterHistory(DateTimeOffset Initialized, DateTimeOffset Reserved,
        DateTimeOffset Invoked, DateTimeOffset? Returned, DateTimeOffset? Confirmed);

    private static async Task<WriterHistory> ReadStoppedWriterAsync(WriterExitReady ready, string stage,
        KoratDbContext db, IDbContextFactory<KoratDbContext> factory, CancellationToken ct)
    {
        var start = await db.Set<MemberActionStart>().AsNoTracking().SingleAsync(a => a.AttemptId == ready.Attempt, ct);
        Assert.Equal("started", start.State);
        Assert.NotNull(start.FinishedAt);
        var id = start.ActivationId;
        var grant = start.GrantId;
        Assert.Single(await db.Set<MemberActionStart>().Where(a => a.ActivationId == id).ToListAsync(ct));
        var output = await db.Set<MemberActionOutput>().AsNoTracking()
            .SingleAsync(o => o.AttemptId == ready.Attempt && o.Stage == "http", ct);
        Assert.Equal((id, grant, ready.Write), (output.ActivationId, output.GrantId, output.ReservationId));
        Assert.NotNull(output.InvokedAt);
        Assert.Equal(stage == "invoked" ? "invoked" : "returned", output.State);
        Assert.Equal(stage != "invoked", output.FinishedAt.HasValue);
        var writes = await db.Set<MemberResponseWrite>().AsNoTracking().Where(w => w.ActivationId == id).ToListAsync(ct);
        Assert.Equal(2, writes.Count);
        var initial = Assert.Single(writes, w => w.AttemptId == ready.Initializer);
        Assert.NotNull(initial.ConfirmedAt);
        var write = Assert.Single(writes, w => w.AttemptId == ready.Write);
        Assert.NotEqual(initial.AttemptId, write.AttemptId);
        Assert.Equal((initial.Handle, grant, output.ReservedAt), (write.Handle, write.GrantId, write.ReservedAt));
        Assert.Equal(stage == "confirmed", write.ConfirmedAt.HasValue);
        Assert.Equal(2L, await db.Set<MemberResponseCoverage>().Where(c => c.Handle == write.Handle)
            .Select(c => c.AttemptCount).SingleAsync(ct));

        // The action itself may be settled while its HTTP receipt is still missing.
        Assert.False(await MemberActionStart.HasPendingForChangeAsync(db, id, grant, ct));
        Assert.Equal(stage == "invoked", await MemberActionStart.HasOutstandingForRemovalAsync(db, id, grant, ct));
        var page = Assert.IsType<MemberOpeningRecovery.Page>(await new MemberOpeningRecovery(factory)
            .ReadAsync(start.OrganizationId, id, grant, ct: ct));
        Assert.Null(page.Next);
        // PrepareEmployeeListScopeAsync created a separate observation handle
        // on this grant before the registered POST opened its own handle.
        var observation = await db.Set<MemberHandleIntent>()
            .Where(h => h.ActivationId == id && h.GrantId == grant && h.Handle != write.Handle)
            .Select(h => h.Handle).SingleAsync(ct);
        Assert.Equal(2, page.Items.Count);
        Assert.All(page.Items, row => Assert.Equal((id, grant), (row.Pin.ActivationId, row.Pin.GrantId)));
        var listing = Assert.Single(page.Items, row => row.Handle == observation);
        Assert.Equal(MemberOpeningRecovery.ResponseHistory.NoWrites, listing.ResponseWrites);
        var item = Assert.Single(page.Items, row => row.Handle == write.Handle);
        Assert.False(item.DisputedResponse);
        Assert.Equal(stage == "confirmed" ? MemberOpeningRecovery.ResponseHistory.AllReturned
            : MemberOpeningRecovery.ResponseHistory.Pending, item.ResponseWrites);
        Assert.Null(await db.Set<MemberActivation>().Where(a => a.Id == id)
            .Select(a => a.InvalidationCompletedAt).SingleAsync(ct));
        return new(initial.ConfirmedAt.Value, write.ReservedAt, output.InvokedAt.Value,
            output.FinishedAt, write.ConfirmedAt);
    }
}
