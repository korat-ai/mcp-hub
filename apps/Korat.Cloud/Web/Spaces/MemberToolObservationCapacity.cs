using Korat.Cloud.Mcp.Space;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

// A disposable host can own only provisioned slots. The database, not this
// process, decides admission. The local map bounds cleanup after an uncertain commit.
internal sealed class MemberToolObservationCapacity(Guid installationId, Guid workerId)
{
    internal Guid WorkerId => workerId;
    private readonly object _gate = new();
    private readonly Dictionary<int, Admission> _leases = new();
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _recovery;

    internal Task Stop()
    {
        lock (_gate)
        {
            _stopped.TrySetResult();
            _leases.Clear();
            return _recovery ?? Task.CompletedTask;
        }
    }

    internal sealed class Admission(MemberToolObservationCapacity capacity, IDbContextFactory<KoratDbContext> factory,
        int slot, MemberToolScope scope, Guid attempt)
    {
        internal int Slot => slot;
        internal Guid Activation => scope.Pin.ActivationId;
        internal Guid Attempt => attempt;
        internal IDbContextFactory<KoratDbContext> Factory => factory;
        internal bool Retry;
        private bool _finished, _startingStamp;
        private Task? _stamp;

        internal bool Matches(MemberToolScope original) => ReferenceEquals(original, scope);

        // A retry uses the same permit. A timed-out probe may still be running,
        // so skip another probe until the actual task settles. Never invoke
        // external code while holding the host's lock.
        internal Task<MemberToolWorkerStamp?> StartStamp(Func<CancellationToken, Task<MemberToolWorkerStamp?>> read,
            CancellationToken ct)
        {
            lock (capacity._gate)
            {
                if (_finished || capacity._stopped.Task.IsCompleted || !StampSettled())
                    return Task.FromResult<MemberToolWorkerStamp?>(null);
                _startingStamp = true;
            }
            Task<MemberToolWorkerStamp?>? actual = null;
            try { return actual = read(ct); }
            finally
            {
                lock (capacity._gate)
                {
                    _stamp = actual;
                    _startingStamp = false;
                }
            }
        }

        // Called under the host lock. A fixed slot holds at most one probe,
        // including when cancellation and shutdown race its synchronous start.
        internal bool StampSettled()
        {
            if (_startingStamp || _stamp is { IsCompleted: false }) return false;
            _ = _stamp?.Exception;
            _stamp = null;
            return true;
        }

        internal Task FinishAsync()
        {
            lock (capacity._gate)
            {
                if (_finished) return Task.CompletedTask;
                _finished = true;
            }
            return capacity.FinishAsync(this);
        }
    }

    internal async Task<Admission?> TryAdmitAsync(KoratDbContext db, IDbContextFactory<KoratDbContext> factory,
        Guid organization, MemberToolScope scope, Guid attempt, CancellationToken ct)
    {
        if (!await RunningAsync(db, ct)) return null;
        var activation = scope.Pin.ActivationId;
        var slot = await db.Database.SqlQuery<int>($"""
            SELECT s."Slot" AS "Value" FROM public."SyntheticEmployeeObservationSlots" s
            JOIN public."MemberActivations" a ON a."Id" = {activation}
            JOIN public."MemberServiceRequests" r ON r."Id" = a."RequestId" AND r."OrganizationId" = s."OrganizationId"
            JOIN public."SyntheticEmployeeMaintenanceKeys" k ON k."ActivationId" = a."Id"
                AND k."InstallationId" = s."InstallationId" AND k."BudgetOrganizationId" = r."OrganizationId"
            WHERE s."InstallationId" = {installationId} AND s."OrganizationId" = {organization} AND s."WorkerId" IS NULL
            ORDER BY s."Slot" LIMIT 1 FOR UPDATE OF s SKIP LOCKED
            """).SingleOrDefaultAsync(ct);
        if (slot == 0) return null;
        if (await db.Database.ExecuteSqlAsync($"""
            UPDATE public."SyntheticEmployeeObservationSlots" SET "WorkerId" = {workerId}, "ActivationId" = {activation},
                "AttemptId" = {attempt}, "Revision" = {attempt}, "StartedAt" = clock_timestamp()
            WHERE "Slot" = {slot} AND "InstallationId" = {installationId} AND "WorkerId" IS NULL
            """, ct) != 1) throw new InvalidOperationException("Observation slot changed during admission.");

        // Register before sending COMMIT. A response can disappear after the
        // server installs the slot. An earlier occupant of this fixed row was
        // positively gone in the locked transaction that selected it above.
        var admission = new Admission(this, factory, slot, scope, attempt);
        lock (_gate)
        {
            if (_stopped.Task.IsCompleted) return null;
            _leases[slot] = admission;
        }
        return admission;
    }

    private async Task<bool> RunningAsync(KoratDbContext db, CancellationToken ct) =>
        await db.Database.SqlQuery<Guid>($"""
            SELECT "WorkerId" AS "Value" FROM public."SyntheticEmployeeObservationWorkers"
            WHERE "InstallationId" = {installationId} AND "WorkerId" = {workerId} AND "StoppedAt" IS NULL
            FOR SHARE SKIP LOCKED
            """).SingleOrDefaultAsync(ct) == workerId;

    // Lock the current permit for the entire evidence/byte decision, including
    // stream negotiation. No lock or connection is returned to the page reader.
    internal async Task<bool> OwnsRevisionAsync(KoratDbContext db, Guid organization, Guid activation, Guid revision,
        CancellationToken ct) => await RunningAsync(db, ct) && await db.Database.SqlQuery<int>($"""
            SELECT "Slot" AS "Value" FROM public."SyntheticEmployeeObservationSlots"
            WHERE "InstallationId" = {installationId} AND "OrganizationId" = {organization}
                AND "ActivationId" = {activation} AND "WorkerId" = {workerId} AND "Revision" = {revision}
            FOR UPDATE SKIP LOCKED
            """).SingleOrDefaultAsync(ct) > 0;

    internal async Task MoveRevisionAsync(KoratDbContext db, Guid organization, Guid activation, Guid previous,
        Guid next, CancellationToken ct)
    {
        if (await db.Database.ExecuteSqlAsync($"""
            UPDATE public."SyntheticEmployeeObservationSlots" SET "Revision" = {next}
            WHERE "InstallationId" = {installationId} AND "OrganizationId" = {organization}
                AND "WorkerId" = {workerId} AND "ActivationId" = {activation} AND "Revision" = {previous}
            """, ct) != 1) throw new InvalidOperationException("Observation slot changed during stream negotiation.");
    }

    private async Task FinishAsync(Admission admission)
    {
        if (await TryReleaseAsync(admission) || await TryReleaseAsync(admission)) return;
        lock (_gate)
        {
            if (_leases.GetValueOrDefault(admission.Slot) != admission) return;
            admission.Retry = true;
            _recovery ??= RecoverAsync();
        }
    }

    private async Task RecoverAsync()
    {
        while (true)
        {
            await Task.WhenAny(_stopped.Task, Task.Delay(TimeSpan.FromSeconds(2)));
            Admission[] pending;
            lock (_gate)
            {
                pending = _leases.Values.Where(a => a.Retry).ToArray();
                if (pending.Length == 0)
                {
                    _recovery = null;
                    return;
                }
            }
            foreach (var admission in pending)
            {
                if (_stopped.Task.IsCompleted) return;
                await TryReleaseAsync(admission);
            }
        }
    }

    private async Task<bool> TryReleaseAsync(Admission admission)
    {
        lock (_gate)
        {
            if (_stopped.Task.IsCompleted || _leases.GetValueOrDefault(admission.Slot) != admission) return true;
            // Finishing the listing never waits for an uncooperative probe.
            // The single bounded recovery loop rechecks its actual task before
            // opening a database connection. Shutdown leaves such a slot occupied.
            if (!admission.StampSettled()) return false;
        }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            var ct = timeout.Token;
            await using var db = await admission.Factory.CreateDbContextAsync(ct);
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
            // Filtering by AttemptId in the initial lock could miss a committing
            // Begin whose previous visible version was free. Lock by fixed address
            // first, then use a fresh READ COMMITTED statement for the exact owner.
            await db.Database.SqlQuery<int>($"""
                SELECT "Slot" AS "Value" FROM public."SyntheticEmployeeObservationSlots"
                WHERE "InstallationId" = {installationId} AND "Slot" = {admission.Slot} FOR UPDATE
                """).SingleAsync(ct);
            await db.Database.ExecuteSqlAsync($"""
                UPDATE public."SyntheticEmployeeObservationSlots" SET "WorkerId" = NULL, "AttemptId" = NULL,
                    "ActivationId" = NULL, "Revision" = NULL, "StartedAt" = NULL
                WHERE "InstallationId" = {installationId} AND "Slot" = {admission.Slot}
                    AND "WorkerId" = {workerId} AND "AttemptId" = {admission.Attempt}
                    AND "ActivationId" = {admission.Activation}
                """, ct);
            await tx.CommitAsync(ct);
        }
        catch (Exception)
        {
            // Even a disposed connection is an uncertain finish. Only explicit
            // host shutdown stops recovery; the supervisor separately verifies exit.
            return false;
        }

        lock (_gate)
            if (_leases.GetValueOrDefault(admission.Slot) == admission) _leases.Remove(admission.Slot);
        return true;
    }

    // Private supervisor only, after process exit has been positively observed.
    // Marking the worker and reclaiming its rows commit together. A deadline,
    // notification, closing a session or a superseding read never calls this.
    internal static async Task FenceStoppedWorkerAsync(KoratDbContext db, Guid installationId, Guid workerId,
        CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        ct = timeout.Token;
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        await db.Database.ExecuteSqlAsync($"""
            UPDATE public."SyntheticEmployeeObservationWorkers" SET "StoppedAt" = coalesce("StoppedAt", clock_timestamp())
            WHERE "InstallationId" = {installationId} AND "WorkerId" = {workerId};
            UPDATE public."SyntheticEmployeeObservationSlots" SET "WorkerId" = NULL, "AttemptId" = NULL,
                "ActivationId" = NULL, "Revision" = NULL, "StartedAt" = NULL
            WHERE "InstallationId" = {installationId} AND "WorkerId" = {workerId};
            """, ct);
        await tx.CommitAsync(ct);
    }
}
