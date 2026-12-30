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
            ("pending", "invocation-not-recorded"),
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

    private static string WriterOutputState(string stage) => stage == "confirmed" ? "returned" : stage;

    private sealed record WriteHistory(Guid Attempt, string Handle, Guid Activation, Guid Version,
        string Grant, string Consumer, string Stamp, DateTimeOffset Reserved, DateTimeOffset? Confirmed)
    {
        public override string ToString() => nameof(WriteHistory);
    }

    private static WriteHistory ReadWriteHistory(MemberResponseWrite w) =>
        new(w.AttemptId, w.Handle, w.ActivationId, w.ActivationVersion, w.GrantId, w.ConsumerId,
            w.Stamp, w.ReservedAt, w.ConfirmedAt);

    private sealed record WriterHistory(StartHistory Start, WriteHistory Initializer, WriteHistory Write,
        string Digest, DateTimeOffset? Invoked, DateTimeOffset? Returned, Guid Assignment, DateTimeOffset Due)
    {
        public override string ToString() => nameof(WriterHistory);
    }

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
        Assert.Equal(WriterOutputState(stage), output.State);
        Assert.Equal(stage != "pending", output.InvokedAt.HasValue);
        Assert.Equal(stage is "returned" or "confirmed", output.FinishedAt.HasValue);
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
        Assert.Equal(stage == "pending", await MemberActionStart.HasPendingForChangeAsync(db, id, grant, ct));
        Assert.Equal(stage is "pending" or "invoked",
            await MemberActionStart.HasOutstandingForRemovalAsync(db, id, grant, ct));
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
        // The owner closed this assignment. Retiring its activation is separate
        // maintenance work, which this process never runs.
        Assert.True(await db.ClosedRecipientActivations().AnyAsync(candidate => candidate == id, ct));
        var work = await db.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync(w => w.ActivationId == id, ct);
        Assert.Equal(start.OrganizationId, work.OrganizationId);
        Assert.Null(work.ClaimId);
        AssertFreshAssignmentScan(work);
        var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == id, ct);
        Assert.Null(activation.InvalidationCompletedAt);
        return new(ReadStartHistory(start), ReadWriteHistory(initial), ReadWriteHistory(write),
            output.Digest, output.InvokedAt, output.FinishedAt, activation.AssignmentId, work.DueAt);
    }
}
