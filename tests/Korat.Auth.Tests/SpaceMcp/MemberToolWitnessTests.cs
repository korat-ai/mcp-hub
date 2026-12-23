using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.GrainInterfaces;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed class MemberToolWitnessTests
{
    [Fact]
    public void CompleteReadConfirmsOnlyTheExactLiveObservation()
    {
        var scope = Scope();
        var current = Confirmed(scope);
        var stamp = Stamp();
        var captured = new MemberToolReadStamp(scope, current.Revision, stamp);
        var witness = MemberToolWitness.Create(scope, current, captured, captured)!;
        var key = Key(scope, current, stamp);

        Assert.Equal(stamp, witness.Confirm(scope, current, key));
        Assert.Null(witness.Confirm(scope, current, key with { Pin = key.Pin with { GrantId = "other" } }));
        Assert.Null(witness.Confirm(scope, current, key with { ConsumerId = "other" }));
        Assert.Null(witness.Confirm(scope, current, key with { SessionId = "other" }));
        Assert.Null(witness.Confirm(scope, current, key with { ObserverId = Guid.NewGuid() }));
        Assert.Null(witness.Confirm(scope, current, key with { Revision = Guid.NewGuid() }));
        Assert.Null(witness.Confirm(scope, current, key with { SnapshotId = Guid.NewGuid() }));
        Assert.Null(witness.Confirm(scope, current, key with { StreamId = Guid.NewGuid() }));
        Assert.Null(witness.Confirm(scope, current with { Status = MemberToolStatus.Pending }, key));
        Assert.Null(witness.Confirm(scope, current with { SnapshotId = Guid.NewGuid() }, key));

        // Copying the persisted fields never reconstructs the live observer.
        var restored = scope with { };
        Assert.Null(witness.Confirm(restored, current, key));
        Assert.Null(MemberToolWitness.Create(restored, current, captured, captured));
    }

    [Theory]
    [InlineData("execution")]
    [InlineData("stream")]
    [InlineData("activation")]
    [InlineData("change")]
    public void AWorkerVersionChangeBetweenEndpointsPreventsAWitness(string changed)
    {
        var scope = Scope();
        var current = Confirmed(scope);
        var before = Stamp();
        var after = changed switch
        {
            "execution" => before with { ExecutionId = Guid.NewGuid() },
            "stream" => before with { StreamId = Guid.NewGuid() },
            "activation" => before with { ActivationVersion = Guid.NewGuid() },
            "change" => before with { ChangeVersion = Guid.NewGuid() },
            _ => throw new ArgumentOutOfRangeException(nameof(changed))
        };

        Assert.Null(MemberToolWitness.Create(scope, current, new(scope, current.Revision, before),
            new(scope, current.Revision, after)));
    }

    [Fact]
    public void MissingStampAndUnacceptedCompletionLeaveNoWitness()
    {
        var scope = Scope();
        var current = Confirmed(scope);
        var stamp = new MemberToolReadStamp(scope, current.Revision, Stamp());
        var unestablished = stamp with { Worker = stamp.Worker with { StreamId = Guid.Empty } };

        Assert.Null(MemberToolWitness.Create(scope, current, null, stamp));
        Assert.Null(MemberToolWitness.Create(scope, current, stamp, null));
        Assert.Null(MemberToolWitness.Create(scope, current, unestablished, unestablished));
        Assert.Null(MemberToolWitness.Create(scope, current with { Status = MemberToolStatus.Pending }, stamp, stamp));
        Assert.Null(MemberToolWitness.Create(scope, current with { SnapshotId = null }, stamp, stamp));
    }

    [Fact]
    public void RetryCannotReuseStampsFromTheRetiredRead()
    {
        var scope = Scope();
        var firstRevision = Guid.NewGuid();
        var (ticket, _) = scope.Start();
        scope.Started(ticket, firstRevision);
        var firstStamp = new MemberToolReadStamp(scope, firstRevision, Stamp());

        var retryRevision = Guid.NewGuid();
        scope.Finish(firstRevision, success: false, retryRevision);
        var retryWorker = Stamp() with { ExecutionId = firstStamp.Worker.ExecutionId };
        var retryStamp = new MemberToolReadStamp(scope, retryRevision, retryWorker);
        scope.Finish(retryRevision, success: true);
        var retry = new MemberToolReading(MemberToolStatus.Current, retryRevision, Guid.NewGuid());

        Assert.Null(MemberToolWitness.Create(scope, retry, firstStamp, firstStamp));
        Assert.Null(MemberToolWitness.Create(scope, retry, firstStamp, retryStamp));
        Assert.Null(MemberToolWitness.Create(scope, retry, retryStamp, firstStamp));
        var witness = MemberToolWitness.Create(scope, retry, retryStamp, retryStamp)!;
        Assert.Equal(retryWorker, witness.Confirm(scope, retry, Key(scope, retry, retryWorker)));
    }

    [Fact]
    public void InvalidatedOrOverlappingReadsCannotRestoreTheirEvidence()
    {
        var scope = Scope();
        var current = Confirmed(scope);
        var worker = Stamp();
        var captured = new MemberToolReadStamp(scope, current.Revision, worker);
        var witness = MemberToolWitness.Create(scope, current, captured, captured)!;
        var key = Key(scope, current, worker);

        // Notification or close forgets the scope before any database update.
        scope.Forget();
        Assert.Null(witness.Confirm(scope, current, key));
        Assert.Null(MemberToolWitness.Create(scope, current, captured, captured));

        var (oldTicket, _) = scope.Start();
        var staleRevision = Guid.NewGuid();
        var (newTicket, _) = scope.Start();
        var newRevision = Guid.NewGuid();
        scope.Started(newTicket, newRevision);
        scope.Started(oldTicket, staleRevision); // late reservation reply
        scope.Finish(staleRevision, success: true); // late completion reply
        Assert.False(scope.Confirms(staleRevision));
        Assert.False(scope.Confirms(current.Revision));
        scope.Finish(newRevision, success: true);
        Assert.True(scope.Confirms(newRevision));
        Assert.Null(witness.Confirm(scope, current, key));
    }

    [Fact]
    public void IndependentObserverScopesCannotLendOrInvalidateEachOthersWitnesses()
    {
        var scope = Scope();
        var other = Scope();
        var current = Confirmed(scope);
        var worker = Stamp();
        var captured = new MemberToolReadStamp(scope, current.Revision, worker);
        var witness = MemberToolWitness.Create(scope, current, captured, captured)!;
        var key = Key(scope, current, worker);
        other.Forget();

        Assert.Equal(worker, witness.Confirm(scope, current, key));
        Assert.Null(witness.Confirm(other, current, key));
        Assert.Null(MemberToolWitness.Create(scope, current, captured, captured with { Scope = other }));
    }

    [Fact]
    public async Task OptionalStampAbsenceAndFaultAreIndependentOfTheCaller()
    {
        Assert.Null(await MemberToolWitness.ReadStampAsync(null, default));
        Assert.Null(await MemberToolWitness.ReadStampAsync(_ => Task.FromResult<MemberToolWorkerStamp?>(null), default));
        Assert.Null(await MemberToolWitness.ReadStampAsync(_ => throw new InvalidOperationException(), default));
        Assert.Null(await MemberToolWitness.ReadStampAsync(_ => Task.FromException<MemberToolWorkerStamp?>(new InvalidOperationException()), default));
        var worker = Stamp();
        Assert.Equal(worker, await MemberToolWitness.ReadStampAsync(_ => Task.FromResult<MemberToolWorkerStamp?>(worker), default));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var invoked = false;
        Assert.Null(await MemberToolWitness.ReadStampAsync(_ =>
        {
            invoked = true;
            return Task.FromResult<MemberToolWorkerStamp?>(worker);
        }, canceled.Token));
        Assert.False(invoked);
    }

    [Fact]
    public async Task OptionalReadDoesNotWaitForAWorkerWhichIgnoresCancellation()
    {
        var pending = new TaskCompletionSource<MemberToolWorkerStamp?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var read = MemberToolWitness.ReadStampAsync(_ => pending.Task, cancellation.Token);
        cancellation.Cancel();

        Assert.Null(await read.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(pending.Task.IsCompleted);
        pending.SetResult(Stamp());
        Assert.Null(await read);
    }

    [Fact]
    public async Task OptionalReadHasItsOwnDeadline()
    {
        var pending = new TaskCompletionSource<MemberToolWorkerStamp?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = MemberToolWitness.ReadStampAsync(_ => pending.Task, default);

        Assert.Null(await read.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(pending.Task.IsCompleted);
        pending.SetResult(Stamp());
    }

    private static MemberToolScope Scope() => new(
        new(Guid.NewGuid(), "authorization", Guid.NewGuid(), "application", "client", "space", "server",
            Guid.NewGuid().ToString(), Guid.NewGuid(), "stamp"), new ConsumerId("employee"), "session", Guid.NewGuid());

    private static MemberToolWorkerStamp Stamp() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

    private static MemberToolReading Confirmed(MemberToolScope scope)
    {
        var (ticket, _) = scope.Start();
        var revision = Guid.NewGuid();
        scope.Started(ticket, revision);
        scope.Finish(revision, success: true);
        return new(MemberToolStatus.Current, revision, Guid.NewGuid());
    }

    private static MemberToolWitnessKey Key(MemberToolScope scope, MemberToolReading reading, MemberToolWorkerStamp stamp) =>
        new(scope.Pin, scope.Consumer.Value, "handle", Guid.NewGuid(), scope.SessionId, "connection", scope.ObserverId,
            reading.Revision, reading.SnapshotId!.Value, stamp.StreamId);
}
