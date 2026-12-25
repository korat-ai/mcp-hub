using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ToolObservationCompletionTracksOnlyAcceptedCompleteLists() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var scope = new MemberToolScope(opening.Pin, opening.Consumer, session.Id.Value, Guid.NewGuid());
            var observer = new MemberToolObserver(opening.ReaderScopes);
            var streams = new MemberToolStreams(opening.ReceiverDatabases);
            Assert.True(await streams.OpenAsync(session.Id, session.AgentConnectionId, Guid.NewGuid(), default));
            await using var db = await opening.Databases.CreateDbContextAsync();
            var original = ObserveDefinitions("""[{"name":"sample_action","title":"First"}]""");
            var changed = ObserveDefinitions("""[{"name":"sample_action","title":"Changed"}]""");
            var empty = ObserveDefinitions("[]");

            opening.Clock.Now = DateTimeOffset.FromUnixTimeSeconds(opening.Clock.Now.ToUnixTimeSeconds() + 1);
            DateTimeOffset? last = null;
            async Task<MemberToolObservation> Complete(MemberToolDefinitions definitions)
            {
                var start = await observer.BeginAsync(scope, default);
                Assert.Equal(MemberToolStatus.Pending, start.Status);
                Assert.Equal(last, (await ReadToolObservationCompletionAsync(db, scope)).LastCompletedAt);
                // Keep application time on a different, deterministic clock from acceptance time.
                opening.Clock.Now = opening.Clock.Now.AddSeconds(1);
                var stored = await AssertToolObservationCompletionAsync(db, observer, scope, start.Revision,
                    definitions);
                Assert.Equal(opening.Clock.Now, stored.UpdatedAt);
                if (last.HasValue) Assert.True(stored.LastCompletedAt > last);
                last = stored.LastCompletedAt;
                return stored;
            }

            var first = await Complete(original);
            Assert.Equal(first.LastCompletedAt, first.SnapshotCapturedAt);
            Assert.Null(first.PreviousCapturedAt);
            opening.Clock.Now = opening.Clock.Now.AddSeconds(1);
            var read = await observer.ReadAsync(scope, default);
            Assert.Equal(MemberToolStatus.Current, read.Status);
            Assert.Equal(first.SnapshotId, read.SnapshotId);
            var afterRead = await ReadToolObservationCompletionAsync(db, scope);
            Assert.Equal((first.LastCompletedAt, first.UpdatedAt), (afterRead.LastCompletedAt, afterRead.UpdatedAt));

            var repeated = await Complete(original);
            Assert.Equal(first.SnapshotId, repeated.SnapshotId);
            Assert.Equal(first.SnapshotCapturedAt, repeated.SnapshotCapturedAt);
            Assert.Null(repeated.PreviousCapturedAt);
            var revised = await Complete(changed);
            Assert.NotEqual(repeated.SnapshotId, revised.SnapshotId);
            Assert.Equal(first.SnapshotCapturedAt, revised.PreviousCapturedAt);
            Assert.Equal(revised.LastCompletedAt, revised.SnapshotCapturedAt);
            var completedEmpty = await Complete(empty);
            Assert.NotEqual(revised.SnapshotId, completedEmpty.SnapshotId);
            Assert.Equal(revised.SnapshotCapturedAt, completedEmpty.PreviousCapturedAt);
            Assert.Equal(completedEmpty.LastCompletedAt, completedEmpty.SnapshotCapturedAt);
            Assert.Equal(0, (await observer.ReadAsync(scope, default)).Snapshot!.Count);

            opening.Clock.Now = opening.Clock.Now.AddSeconds(1);
            Assert.Equal(MemberToolStatus.Unavailable,
                (await observer.InvalidateAsync(scope, completedEmpty.Revision, default)).Status);
            var invalidated = await ReadToolObservationCompletionAsync(db, scope);
            Assert.Equal("unavailable", invalidated.Status);
            Assert.Equal(opening.Clock.Now, invalidated.UpdatedAt);
            Assert.Equal(completedEmpty.LastCompletedAt, invalidated.LastCompletedAt);
            Assert.Equal(completedEmpty.SnapshotId, invalidated.SnapshotId);
            Assert.Equal(MemberToolStatus.Unavailable, (await observer.ReadAsync(scope, default)).Status);

            var interrupted = await observer.BeginAsync(scope, default);
            Assert.Equal(MemberToolStatus.Pending, interrupted.Status);
            Assert.Equal(completedEmpty.LastCompletedAt, (await ReadToolObservationCompletionAsync(db, scope)).LastCompletedAt);
            opening.Clock.Now = opening.Clock.Now.AddSeconds(1);
            Assert.Equal(MemberToolStatus.Unavailable, (await observer.FailAsync(scope, interrupted.Revision, default)).Status);
            var failed = await ReadToolObservationCompletionAsync(db, scope);
            Assert.Equal("unavailable", failed.Status);
            Assert.Equal(completedEmpty.LastCompletedAt, failed.LastCompletedAt);
            Assert.Equal(completedEmpty.SnapshotId, failed.SnapshotId);
            Assert.Equal(completedEmpty.SnapshotCapturedAt, failed.SnapshotCapturedAt);
            Assert.Equal(completedEmpty.PreviousCapturedAt, failed.PreviousCapturedAt);
            var recovered = await Complete(original);
            Assert.NotEqual(completedEmpty.SnapshotId, recovered.SnapshotId);
            Assert.Equal(completedEmpty.SnapshotCapturedAt, recovered.PreviousCapturedAt);
            Assert.Equal(recovered.LastCompletedAt, recovered.SnapshotCapturedAt);
        });

    [Fact]
    public Task ToolObservationCompletionWaitsForStreamRetryAcceptance() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var scope = new MemberToolScope(opening.Pin, opening.Consumer, session.Id.Value, Guid.NewGuid());
            var observer = new MemberToolObserver(opening.ReaderScopes);
            var streams = new MemberToolStreams(opening.ReceiverDatabases);
            await using var db = await opening.Databases.CreateDbContextAsync();
            var old = ObserveDefinitions("""[{"name":"sample_before"}]""");
            var fresh = ObserveDefinitions("""[{"name":"sample_after"}]""");

            // Reserve a read before any notification stream marker exists.
            var start = await observer.BeginAsync(scope, default);
            Assert.Equal(MemberToolStatus.Pending, start.Status);
            Assert.Null((await ReadToolObservationCompletionAsync(db, scope)).LastCompletedAt);
            var stream = Guid.NewGuid();
            Assert.True(await streams.OpenAsync(session.Id, session.AgentConnectionId, stream, default));
            var retry = await observer.CompleteAsync(scope, start.Revision, old, default, allowStreamRetry: true);
            Assert.Equal(MemberToolStatus.Pending, retry.Status);
            Assert.NotEqual(start.Revision, retry.Revision);
            Assert.Null(retry.SnapshotId);
            var reserved = await ReadToolObservationCompletionAsync(db, scope);
            Assert.Equal("pending", reserved.Status);
            Assert.Equal(retry.Revision, reserved.Revision);
            Assert.Null(reserved.LastCompletedAt);
            Assert.Null(reserved.SnapshotCapturedAt);
            Assert.Null(reserved.PreviousCapturedAt);
            Assert.Equal(MemberToolStatus.Unavailable, (await observer.ReadAsync(scope, default)).Status);
            Assert.Equal(MemberToolStatus.Unavailable,
                (await observer.CompleteAsync(scope, start.Revision, old, default)).Status);
            Assert.Null((await ReadToolObservationCompletionAsync(db, scope)).LastCompletedAt);

            var accepted = await AssertToolObservationCompletionAsync(db, observer, scope, retry.Revision, fresh);
            Assert.NotNull((await observer.ReadAsync(scope, default)).Snapshot!.GenerationOf("sample_after"));
            Assert.Null((await observer.ReadAsync(scope, default)).Snapshot!.GenerationOf("sample_before"));

            var next = await observer.BeginAsync(scope, default);
            Assert.Equal(MemberToolStatus.Pending, next.Status);
            await streams.CloseAsync(session.Id, session.AgentConnectionId, stream);
            Assert.Equal(MemberToolStatus.Unavailable,
                (await observer.CompleteAsync(scope, next.Revision, old, default)).Status);
            Assert.Equal(accepted.LastCompletedAt, (await ReadToolObservationCompletionAsync(db, scope)).LastCompletedAt);
            Assert.True(await streams.OpenAsync(session.Id, session.AgentConnectionId, Guid.NewGuid(), default));
            var recovered = await observer.BeginAsync(scope, default);
            Assert.Equal(MemberToolStatus.Pending, recovered.Status);
            Assert.Equal(accepted.LastCompletedAt, (await ReadToolObservationCompletionAsync(db, scope)).LastCompletedAt);
            var restored = await AssertToolObservationCompletionAsync(db, observer, scope, recovered.Revision, fresh);
            Assert.True(restored.LastCompletedAt > accepted.LastCompletedAt);
            // The same definition after a stream gap starts a new retained instance.
            Assert.NotEqual(accepted.SnapshotId, restored.SnapshotId);
            Assert.Equal(accepted.LastCompletedAt, restored.PreviousCapturedAt);
            Assert.Equal(restored.LastCompletedAt, restored.SnapshotCapturedAt);
        });

    [Fact]
    public Task ToolObservationCompletionPreservesHistoryAcrossCompetingSessions() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var earlier = await OpenHttpDispatchSessionAsync(opening);
            var later = await OpenHttpDispatchSessionAsync(opening);
            Assert.NotEqual(earlier.Id, later.Id);
            Assert.Equal(earlier.GrantId, later.GrantId);
            var a = new MemberToolScope(opening.Pin, opening.Consumer, earlier.Id.Value, Guid.NewGuid());
            var b = new MemberToolScope(opening.Pin, opening.Consumer, later.Id.Value, Guid.NewGuid());
            var reader = new MemberToolObserver(opening.ReaderScopes);
            var writer = new MemberToolObserver(opening.WriterScopes);
            var old = ObserveDefinitions("""[{"name":"sample_before"}]""");
            var fresh = ObserveDefinitions("""[{"name":"sample_after"}]""");
            await using var db = await opening.Databases.CreateDbContextAsync();
            var original = await reader.BeginAsync(a, default);
            Assert.Equal(MemberToolStatus.Pending, original.Status);
            var initial = await AssertToolObservationCompletionAsync(db, reader, a, original.Revision, old);
            var first = await reader.BeginAsync(a, default);
            Assert.Equal(MemberToolStatus.Pending, first.Status);
            var second = await writer.BeginAsync(b, default);
            Assert.Equal(MemberToolStatus.Pending, second.Status);
            Assert.NotEqual(first.Revision, second.Revision);
            Assert.Equal(initial.LastCompletedAt, (await ReadToolObservationCompletionAsync(db, b)).LastCompletedAt);
            var accepted = await AssertToolObservationCompletionAsync(db, writer, b, second.Revision, fresh);
            Assert.True(accepted.LastCompletedAt > initial.LastCompletedAt);

            Assert.Equal(MemberToolStatus.Unavailable,
                (await reader.CompleteAsync(a, first.Revision, old, default)).Status);
            Assert.Equal(MemberToolStatus.Unavailable, (await reader.FailAsync(a, first.Revision, default)).Status);
            Assert.Equal(MemberToolStatus.Unavailable,
                (await writer.CompleteAsync(b, second.Revision, fresh, default)).Status);
            var durable = await ReadToolObservationCompletionAsync(db, b);
            Assert.Equal(accepted.LastCompletedAt, durable.SnapshotCapturedAt);
            Assert.Equal(initial.LastCompletedAt, durable.PreviousCapturedAt);
            Assert.Equal((accepted.LastCompletedAt, accepted.SnapshotId, accepted.Revision, accepted.SessionId),
                (durable.LastCompletedAt, durable.SnapshotId, durable.Revision, durable.SessionId));
            Assert.Equal(MemberToolStatus.Current, (await writer.ReadAsync(b, default)).Status);
            Assert.Equal(MemberToolStatus.Unavailable, (await reader.ReadAsync(a, default)).Status);

            // A replacement permission has no observation time before a new complete read.
            await opening.Withdraw();
            Assert.Equal(MemberToolStatus.Unavailable, (await writer.ReadAsync(b, default)).Status);
            var replacement = await opening.Reapprove();
            Assert.NotEqual(opening.Pin.ActivationId, replacement.Pin.ActivationId);
            Assert.NotEqual(opening.Pin.GrantId, replacement.Pin.GrantId);
            var session = await OpenHttpDispatchSessionAsync(replacement);
            var next = new MemberToolScope(replacement.Pin, replacement.Consumer, session.Id.Value, Guid.NewGuid());
            Assert.Equal(MemberToolStatus.Unavailable, (await writer.ReadAsync(next, default)).Status);
            var pending = await writer.BeginAsync(next, default);
            Assert.Equal(MemberToolStatus.Pending, pending.Status);
            var pendingRow = await ReadToolObservationCompletionAsync(db, next);
            Assert.Equal(replacement.Pin.GrantId, pendingRow.GrantId);
            Assert.Null(pendingRow.LastCompletedAt);
            Assert.Null(pendingRow.SnapshotId);
            Assert.Null(pendingRow.SnapshotCapturedAt);
            Assert.Null(pendingRow.PreviousCapturedAt);
            var replacementComplete = await AssertToolObservationCompletionAsync(db, writer, next, pending.Revision, fresh);
            Assert.True(replacementComplete.LastCompletedAt > accepted.LastCompletedAt);
            Assert.Equal(replacementComplete.LastCompletedAt, replacementComplete.SnapshotCapturedAt);
            Assert.Null(replacementComplete.PreviousCapturedAt);
            var retired = await ReadToolObservationCompletionAsync(db, b);
            Assert.Equal(accepted.LastCompletedAt, retired.LastCompletedAt);
            Assert.Equal(durable.SnapshotCapturedAt, retired.SnapshotCapturedAt);
            Assert.Equal(durable.PreviousCapturedAt, retired.PreviousCapturedAt);
        });

    private static Task<MemberToolObservation> ReadToolObservationCompletionAsync(KoratDbContext db, MemberToolScope scope) =>
        db.Set<MemberToolObservation>().AsNoTracking().SingleAsync(row => row.ActivationId == scope.Pin.ActivationId);

    private static async Task<MemberToolObservation> AssertToolObservationCompletionAsync(KoratDbContext db,
        MemberToolObserver observer, MemberToolScope scope, Guid revision, MemberToolDefinitions definitions)
    {
        var before = await db.Database.SqlQueryRaw<DateTimeOffset>("""SELECT clock_timestamp() AS "Value" """).SingleAsync();
        var current = await observer.CompleteAsync(scope, revision, definitions, default);
        var after = await db.Database.SqlQueryRaw<DateTimeOffset>("""SELECT clock_timestamp() AS "Value" """).SingleAsync();
        Assert.Equal(MemberToolStatus.Current, current.Status);
        var row = await ReadToolObservationCompletionAsync(db, scope);
        Assert.Equal("current", row.Status);
        var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == scope.Pin.ActivationId);
        Assert.Equal((scope.Pin.GrantId, activation.Version, scope.SessionId, scope.ObserverId),
            (row.GrantId, row.ActivationVersion, row.SessionId, row.ObserverId));
        Assert.Equal(revision, row.Revision);
        Assert.NotNull(current.SnapshotId);
        Assert.Equal(current.SnapshotId, row.SnapshotId);
        var completion = Assert.IsType<DateTimeOffset>(row.LastCompletedAt);
        Assert.Equal(TimeSpan.Zero, completion.Offset);
        Assert.InRange(completion, before, after);
        return row;
    }
}
