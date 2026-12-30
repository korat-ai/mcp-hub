using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static async Task CheckStartExitAsync()
    {
        foreach (var (stage, receipt) in new[]
        {
            ("reserved", "pending-before-invocation"),
            ("invoked", "pending-after-invocation"),
            ("committed", "started-without-ack")
        })
        {
            await CheckProcessExitAsync<StartExitReady, StartHistory>(
                StartReadyFile(stage), ["start-exit", stage],
                (ready, db, _, ct) => ReadStartExitAsync(ready, stage, db, ct));
            Signal($"start-exit.{stage}", receipt);
        }
        await CheckProcessExitAsync<RunningReady, (StartHistory Worker, StartHistory Peer)>(
            StartReadyFile("running"), ["start-exit", "running"],
            (ready, db, _, ct) => ReadRunningExitAsync(ready, db, ct));
        Signal("start-exit.running", "started-queued-peer-returned");
        await CheckReconfirmedStartAsync();
        Signal("start-exit.reconfirmed", "started-one-call");
    }

    // These fields stay inside the supervisor. A fresh read after process
    // loss must describe exactly the same worker, reservation and outcome.
    private sealed record StartHistory(Guid Reservation, Guid Organization, Guid Activation,
        Guid Version, string Grant, Guid Policy, string Session, Guid Execution,
        long Request, DateTimeOffset Reserved, DateTimeOffset? Finished)
    {
        public override string ToString() => nameof(StartHistory);
    }

    private static async Task<StartHistory> ReadStartExitAsync(StartExitReady ready, string stage,
        KoratDbContext db, CancellationToken ct)
    {
        var start = await db.Set<MemberActionStart>().AsNoTracking().SingleAsync(ct);
        Assert.Equal(ready.Attempt, start.AttemptId);
        Assert.NotEqual(Guid.Empty, start.ReservationId);
        var pending = stage != "committed";
        Assert.Equal(pending ? "pending" : "started", start.State);
        Assert.Equal(pending, start.FinishedAt is null);
        Assert.Equal(pending, await MemberActionStart.HasPendingForChangeAsync(
            db, start.ActivationId, start.GrantId, ct));
        Assert.Equal(pending, await MemberActionStart.HasOutstandingForRemovalAsync(
            db, start.ActivationId, start.GrantId, ct));

        // Even a committed start says nothing about the response or worker drain.
        Assert.False(await db.Set<MemberActionOutput>().AnyAsync(ct));
        Assert.Null(await db.Set<MemberHttpExecution>()
            .Where(e => e.SessionId == start.SessionId && e.ExecutionId == start.ExecutionId)
            .Select(e => e.ConfirmedAt).SingleAsync(ct));
        Assert.Null(await db.Set<MemberActivation>().Where(a => a.Id == start.ActivationId)
            .Select(a => a.InvalidationCompletedAt).SingleAsync(ct));
        return ReadStartHistory(start);
    }

    // A successful invocation is not a returned result or a drained worker.
    // Compare both grants from new read-only connections before and after exit.
    private static async Task<(StartHistory Worker, StartHistory Peer)> ReadRunningExitAsync(
        RunningReady ready, KoratDbContext db, CancellationToken ct)
    {
        var starts = await db.Set<MemberActionStart>().AsNoTracking().ToArrayAsync(ct);
        Assert.Equal(2, starts.Length);
        var worker = Assert.Single(starts, row => row.AttemptId == ready.Running);
        var peer = Assert.Single(starts, row => row.AttemptId == ready.Peer);
        Assert.DoesNotContain(starts, row => row.AttemptId == ready.Waiting);
        Assert.Equal(RunningRequest, worker.RequestId);
        Assert.Equal(WaitingRequest, peer.RequestId);
        Assert.Equal(worker.OrganizationId, peer.OrganizationId);
        Assert.NotEqual(worker.GrantId, peer.GrantId);
        Assert.NotEqual(worker.SessionId, peer.SessionId);
        Assert.NotEqual(worker.ExecutionId, peer.ExecutionId);
        Assert.All(starts, row =>
        {
            Assert.NotEqual(Guid.Empty, row.ReservationId);
            Assert.Equal("started", row.State);
            Assert.NotNull(row.FinishedAt);
        });
        Assert.False(await db.Set<MemberActionOutput>().AnyAsync(
            row => row.AttemptId == ready.Running || row.AttemptId == ready.Waiting, ct));
        Assert.Null(await db.Set<MemberHttpExecution>()
            .Where(e => e.SessionId == worker.SessionId && e.ExecutionId == worker.ExecutionId)
            .Select(e => e.ConfirmedAt).SingleAsync(ct));
        Assert.Null(await db.Set<MemberActivation>().Where(a => a.Id == worker.ActivationId)
            .Select(a => a.InvalidationCompletedAt).SingleAsync(ct));
        return (ReadStartHistory(worker), ReadStartHistory(peer));
    }

    private static StartHistory ReadStartHistory(MemberActionStart start) =>
        new(start.ReservationId, start.OrganizationId, start.ActivationId, start.ActivationVersion,
            start.GrantId, start.PolicyRevision, start.SessionId, start.ExecutionId, start.RequestId,
            start.ReservedAt, start.FinishedAt);
}
