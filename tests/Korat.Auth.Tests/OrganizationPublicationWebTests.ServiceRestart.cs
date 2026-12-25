using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ServiceRestartSealsEveryWithdrawnAttemptWithoutAnOpenSessionOrRegistryEntry() =>
        WithApprovedOpeningAsync(async original =>
        {
            const int pageSize = 64;
            var handle = MintIntentHandle();
            Assert.True(await original.HandleAsync(handle));
            var reserved = Enumerable.Range(1, pageSize + 1).Select(i => new SessionId(i.ToString("x32"))).ToArray();
            foreach (var id in reserved.Reverse()) Assert.True(await original.BackendAsync(handle, id));

            var registryBeforeRestart = RecoveryRegistry();
            await registryBeforeRestart.RegisterAsync(handle);
            Assert.Equal(handle, Assert.Single(await registryBeforeRestart.ListAsync()));
            var transports = new RestartTransports();
            Assert.Empty(await transports.Registry.ListAsync());

            var ownerId = SessionId.New();
            var owner = await LegacyReceiverRequestAsync(original, MintIntentHandle(), ownerId, owner: true);
            var ownerReceiver = Receiver(original, ownerId);
            await ReceiveAsync(ownerReceiver, owner);
            await AssertReceiverActiveAsync(original, ownerReceiver, owner);
            await original.Withdraw();

            var fresh = await original.Reapprove();
            Assert.Equal((original.Consumer, original.Pin.ServerId), (fresh.Consumer, fresh.Pin.ServerId));
            Assert.NotEqual(original.Pin.GrantId, fresh.Pin.GrantId);
            Assert.NotEqual(original.Pin.ActivationId, fresh.Pin.ActivationId);
            var freshHandle = MintIntentHandle();
            var freshId = SessionId.New();
            Assert.True(await fresh.HandleAsync(freshHandle));
            Assert.True(await fresh.BackendAsync(freshHandle, freshId));

            var ids = reserved.Select(id => id.Value).ToArray();
            async Task<HashSet<string>> ReadSealedAttemptsAsync()
            {
                await using var db = await original.Databases.CreateDbContextAsync();
                Assert.False(await db.Sessions.AnyAsync(s => ids.Contains(s.Id) || s.Id == freshId.Value));
                Assert.False(await db.Set<MemberSessionReceipt>().AnyAsync(r => r.SessionId == freshId.Value));
                return (await db.Set<MemberSessionReceipt>().Where(r => ids.Contains(r.SessionId) && r.Sealed)
                    .Select(r => r.SessionId).ToArrayAsync()).ToHashSet();
            }

            Assert.Empty(await ReadSealedAttemptsAsync());
            var sawPartialPage = false;
            await RunRestartPassAsync(original, transports, async _ =>
            {
                var sealedIds = await ReadSealedAttemptsAsync();
                sawPartialPage |= sealedIds.Count > 0 && sealedIds.Count < reserved.Length;
            });
            Assert.Equal(ids.Order(), (await ReadSealedAttemptsAsync()).Order());
            Assert.True(sawPartialPage);

            var lateId = reserved[^1];
            await AssertReceiverRejectedAsync(original, Receiver(original, lateId), ReceiverRequest(original, handle, lateId));
            await RetryRestartPassAsync(original, transports);
            Assert.Equal(ids.Order(), (await ReadSealedAttemptsAsync()).Order());
            await AssertReceiverActiveAsync(original, ownerReceiver, owner);
            Assert.Null((await ReadAdmissionReceiverAsync(original, ownerId)).Receipt);
            var freshRequest = ReceiverRequest(fresh, freshHandle, freshId);
            var freshReceiver = Receiver(fresh, freshId);
            await ReceiveAsync(freshReceiver, freshRequest);
            await AssertReceiverActiveAsync(fresh, freshReceiver, freshRequest);
            Assert.False(Assert.IsType<MemberSessionReceipt>((await ReadAdmissionReceiverAsync(fresh, freshId)).Receipt).Sealed);
            Assert.Empty(transports.BackendCalls);
            Assert.Contains(transports.AggregatorCalls, call => call.Method == "TerminateMemberAsync");
            Assert.All(transports.AggregatorCalls, call =>
            {
                Assert.Equal(handle, call.Handle);
                if (call.Method == "TerminateMemberAsync") Assert.Equal(original.Pin, call.Pin);
                else Assert.Equal("GetBindingAsync", call.Method);
            });
            await AssertRestartStillPendingAsync(original);
        });

    [Fact]
    public Task ServiceRestartLeavesAnAttemptWithTheWrongHistoricalStampPending() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var handle = new string('F', 32);
            var templateId = SessionId.New();
            Assert.True(await opening.HandleAsync(handle));
            Assert.True(await opening.BackendAsync(handle, templateId));

            var mismatchedHandle = new string('A', 32);
            var mismatchedId = SessionId.New();
            await using (var db = await opening.Databases.CreateDbContextAsync())
            {
                var parent = await db.Set<MemberHandleIntent>().SingleAsync();
                var backend = await db.Set<MemberBackendIntent>().SingleAsync();
                var wrongStamp = (parent.Stamp[0] == 'A' ? "B" : "A") + parent.Stamp[1..];
                db.Add(new MemberHandleIntent
                {
                    Handle = mismatchedHandle, ActivationId = parent.ActivationId, GrantId = parent.GrantId,
                    Stamp = wrongStamp, ActivationVersion = parent.ActivationVersion, ConsumerId = parent.ConsumerId,
                    CreatedAt = parent.CreatedAt
                });
                db.Add(new MemberBackendIntent
                {
                    Handle = mismatchedHandle, SessionId = mismatchedId.Value, ExecutionBinding = backend.ExecutionBinding,
                    Transport = backend.Transport, DefinitionDigest = backend.DefinitionDigest,
                    PublisherNodeId = backend.PublisherNodeId, CreatedAt = backend.CreatedAt
                });
                await db.SaveChangesAsync();
            }

            await opening.Withdraw();
            var transports = new RestartTransports();
            var unresolved = false;
            await RunRestartPassAsync(opening, transports, turn =>
            {
                unresolved |= turn.Page.Unknown > 0;
                return Task.CompletedTask;
            });
            var (templateRow, templateReceipt) = await ReadAdmissionReceiverAsync(opening, templateId);
            Assert.Null(templateRow);
            Assert.True(Assert.IsType<MemberSessionReceipt>(templateReceipt).Sealed);
            await RetryRestartPassAsync(opening, transports);

            var (row, receipt) = await ReadAdmissionReceiverAsync(opening, mismatchedId);
            Assert.Null(row);
            Assert.Null(receipt);
            Assert.Empty(transports.BackendCalls);
            Assert.DoesNotContain(transports.AggregatorCalls, call => call.Handle == mismatchedHandle);
            Assert.True(unresolved);
            await AssertRestartStillPendingAsync(opening);
        });

    [Fact]
    public Task ServiceRestartContinuesPastAnUnresponsiveHandleWithNoBackend() =>
        WithApprovedOpeningAsync(async opening =>
        {
            const int pageSize = 2;
            var handles = Enumerable.Range(1, 5).Select(i => i.ToString("X32")).ToArray();
            var beforeRestart = RecoveryRegistry();
            foreach (var handle in handles.Reverse())
            {
                Assert.True(await opening.HandleAsync(handle));
                await beforeRestart.RegisterAsync(handle);
            }
            Assert.Equal(handles.Order(), (await beforeRestart.ListAsync()).Order());
            await opening.Withdraw();

            var slowReply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var slowHandle = handles[2];
            // An unfinished task hits the actual timeout immediately. Completed replies still succeed.
            var transports = new RestartTransports(pageSize, TimeSpan.Zero,
                handle => handle == slowHandle ? slowReply.Task : Task.FromResult(true));
            Assert.Empty(await transports.Registry.ListAsync());
            var unknown = 0;
            await RunRestartPassAsync(opening, transports, turn =>
            {
                Assert.InRange(turn.Page.Inspected, 0, pageSize);
                unknown += turn.Page.Unknown;
                return Task.CompletedTask;
            });

            Assert.False(slowReply.Task.IsCompleted);
            Assert.Equal(1, unknown);
            Assert.Equal(handles, transports.AggregatorCalls.Select(call => call.Handle));
            Assert.All(transports.AggregatorCalls, call =>
            {
                Assert.Equal("TerminateMemberAsync", call.Method);
                Assert.Equal(opening.Pin, call.Pin);
            });
            Assert.Empty(transports.BackendCalls);
            await using var db = await opening.Databases.CreateDbContextAsync();
            Assert.False(await db.Set<MemberBackendIntent>().AnyAsync());
            Assert.False(await db.Set<MemberSessionReceipt>().AnyAsync());
            Assert.False(await db.Sessions.AnyAsync());
            await AssertRestartStillPendingAsync(opening);
        });

    [Fact]
    public Task ServiceRestartReplaysASealedPageAfterLosingTheCheckpointAndPreservesTheCommittedSession() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var handle = MintIntentHandle();
            var active = SessionId.New();
            var missing = SessionId.New();
            Assert.True(await opening.HandleAsync(handle));
            Assert.True(await opening.BackendAsync(handle, active));
            Assert.True(await opening.BackendAsync(handle, missing));
            var receiver = Receiver(opening, active);
            var request = ReceiverRequest(opening, handle, active);
            await ReceiveAsync(receiver, request);
            await AssertReceiverActiveAsync(opening, receiver, request);
            await opening.Withdraw();

            // Simulate loss of the worker between the durable decision and
            // saving its position. A transport request is not a close ack.
            using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            var first = new RestartTransports(closeHandle: _ =>
            {
                cancel.Cancel();
                return Task.FromResult(false);
            });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                MemberInvalidationRunner.Turn turn;
                do
                {
                    turn = Assert.IsType<MemberInvalidationRunner.Turn>(
                        await first.NewRunner(opening).RunOnceAsync(cancel.Token));
                }
                while (!turn.PassEnded);
            });
            Assert.Equal(opening.Pin, Assert.Single(first.AggregatorCalls).Pin);
            Assert.Equal(active, Assert.Single(first.BackendCalls));
            Assert.True(Assert.IsType<MemberSessionReceipt>(
                (await ReadAdmissionReceiverAsync(opening, missing)).Receipt).Sealed);
            var replacement = new RestartTransports(closeHandle: _ => Task.FromResult(false));
            Assert.Null(await replacement.NewRunner(opening).RunOnceAsync());
            await MakeInvalidationDueAsync(opening.Databases, opening.Pin.ActivationId);
            await RunRestartPassAsync(opening, replacement);
            Assert.Equal(opening.Pin, Assert.Single(replacement.AggregatorCalls).Pin);
            Assert.Empty(replacement.BackendCalls);
            var (absent, blocked) = await ReadAdmissionReceiverAsync(opening, missing);
            Assert.Null(absent);
            Assert.True(Assert.IsType<MemberSessionReceipt>(blocked).Sealed);

            // A committed session keeps its transport clean-up path. Only
            // the receiver can acknowledge the end of this session.
            var (row, receipt) = await ReadAdmissionReceiverAsync(opening, active);
            Assert.Equal(SessionStatus.Active, Assert.IsType<SessionRecord>(row).Status);
            Assert.False(Assert.IsType<MemberSessionReceipt>(receipt).Sealed);
            await RetryRestartPassAsync(opening, replacement);
            Assert.Equal(active, Assert.Single(replacement.BackendCalls));
            await receiver.CloseAsync(SessionCloseReason.Revoked);
            var (closed, ended) = await ReadAdmissionReceiverAsync(opening, active);
            AssertAdmissionReceiverClosed(closed, ended);
            await AssertRestartStillPendingAsync(opening);
        });

    private static async Task RunRestartPassAsync(ApprovedOpening opening, RestartTransports transports,
        Func<MemberInvalidationRunner.Turn, Task>? observe = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        MemberInvalidationRunner.Turn turn;
        do
        {
            // Every turn starts with a new worker and queue and can only resume from durable state.
            turn = Assert.IsType<MemberInvalidationRunner.Turn>(await transports.NewRunner(opening).RunOnceAsync(timeout.Token));
            Assert.Equal(opening.Pin.ActivationId, turn.ActivationId);
            Assert.True(turn.Saved);
            if (observe is not null) await observe(turn);
        }
        while (!turn.PassEnded);
    }

    private static async Task RetryRestartPassAsync(ApprovedOpening opening, RestartTransports transports)
    {
        Assert.Null(await transports.NewRunner(opening).RunOnceAsync());
        await MakeInvalidationDueAsync(opening.Databases, opening.Pin.ActivationId);
        await RunRestartPassAsync(opening, transports);
    }

    private static async Task AssertRestartStillPendingAsync(ApprovedOpening opening)
    {
        await using var db = await opening.Databases.CreateDbContextAsync();
        var activation = await db.Set<MemberActivation>().SingleAsync(a => a.Id == opening.Pin.ActivationId);
        Assert.NotNull(activation.RevokedAt);
        Assert.Null(activation.InvalidationCompletedAt);
        Assert.True(await db.Set<MemberInvalidationProgress>().AnyAsync(p => p.ActivationId == activation.Id));
    }

    private sealed class RestartTransports(int pageSize = 64, TimeSpan? operationTimeout = null,
        Func<string, Task<bool>>? closeHandle = null)
    {
        public ISpaceMcpConsumerSessionsGrain Registry { get; } = RecoveryRegistry();
        public List<(string Handle, string Method, MemberServicePin? Pin)> AggregatorCalls { get; } = [];
        public List<SessionId> BackendCalls { get; } = [];

        private ISpaceMcpAggregatorGrain Aggregator(string handle) => InvalidationFake<ISpaceMcpAggregatorGrain>((method, args) =>
        {
            AggregatorCalls.Add((handle, method.Name, args?.FirstOrDefault() as MemberServicePin));
            return method.Name switch
            {
                "GetBindingAsync" => Task.FromResult<SpaceMcpBinding?>(null),
                "TerminateMemberAsync" => closeHandle?.Invoke(handle) ?? Task.FromResult(true),
                _ => throw new NotSupportedException(method.Name)
            };
        });

        public MemberInvalidationRunner NewRunner(ApprovedOpening opening) => new(new(opening.Databases),
            new(opening.Databases, _ => Registry, Aggregator, (id, _) =>
            {
                BackendCalls.Add(id);
                return Task.CompletedTask;
            }) { OperationTimeout = operationTimeout ?? TimeSpan.FromSeconds(3) },
            RecoveryPublications(opening.Databases, opening.Clock))
        {
            PageSize = pageSize,
            PageTimeout = TimeSpan.FromMinutes(1), ClaimLifetime = TimeSpan.FromMinutes(2),
            RetryDelay = TimeSpan.FromHours(1)
        };
    }
}
