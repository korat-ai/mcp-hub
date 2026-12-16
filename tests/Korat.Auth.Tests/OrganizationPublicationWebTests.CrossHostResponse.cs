using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ResponseHistory = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.ResponseHistory;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task RegisteredCrossHostResponseConfirmsOnlyTheInFlightWriteAfterWithdrawal() =>
        CheckRegisteredCrossHostResponseAsync(interruptWrite: false);

    [Fact]
    public Task RegisteredCrossHostResponseLeavesAnInterruptedWritePendingAfterWithdrawal() =>
        CheckRegisteredCrossHostResponseAsync(interruptWrite: true);

    private const string HeldRunbookHeader = "X-Test-Held-Runbook";

    private static Task CheckRegisteredCrossHostResponseAsync(bool interruptWrite)
    {
        var routes = new RegisteredRunbookRoutes();
        var held = new RegisteredResponseGate(interruptWrite);
        return WithRegisteredEntryAsync(async (ownerHost, responseHost, _, clock) =>
        {
            Assert.NotSame(responseHost, ownerHost);
            using var owner = await SignInAsync(ownerHost, "owner");
            using var reviewer = await SignInAsync(ownerHost, "reviewer");
            using var employee = await SignInAsync(ownerHost, "employee");
            using var colleague = await SignInAsync(ownerHost, "colleague");
            using var client = CreateRenewalClient(responseHost);
            var (organization, source, member, peer) = await ApproveRegisteredRunbooksAsync(
                ownerHost, responseHost, client, owner, reviewer, employee, colleague, clock);
            var (ownerPath, ownerTokens, ownerPrincipal) = await ApproveRegisteredRunbookOwnerAsync(
                ownerHost, responseHost, client, owner, fixedUrl: true);
            var databases = ownerHost.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            Assert.NotSame(member.Opening.Databases, databases);

            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = budget.Token;
            var reads = 0;
            var handle = await routes.OpenAsync(client, "/mcp", member.Tokens.Access!, member.Principal, async key =>
            {
                Assert.True(await member.Opening.HandleAsync(key, ct));
                return await MemberCatalogTests.RunbookFixtureAsync(member.Principal, member.Opening.Policy, _ =>
                {
                    Interlocked.Increment(ref reads);
                    return Task.FromResult(RunbookResult);
                });
            }, ct);
            var peerHandle = await routes.OpenAsync(client, "/mcp", peer.Tokens.Access!, peer.Principal, async key =>
            {
                Assert.True(await peer.Opening.HandleAsync(key, ct));
                return await MemberCatalogTests.RunbookFixtureAsync(peer.Principal, peer.Opening.Policy,
                    _ => Task.FromResult(AlternateRunbookResult));
            }, ct);
            var ownerId = SessionId.New();
            var ownerReceiver = Receiver(member.Opening, ownerId, enabled: false);
            var ownerHandle = await routes.OpenAsync(client, ownerPath, ownerTokens.Access!, ownerPrincipal, async key =>
            {
                await ReceiveAsync(ownerReceiver, await LegacyReceiverRequestAsync(member.Opening, key, ownerId, owner: true));
                return await MemberCatalogTests.RunbookFixtureAsync(ownerPrincipal, source,
                    new EfMetadataRepository(databases), null, _ => Task.FromResult(RunbookResult));
            }, ct);

            async Task AssertIndependentReadsAsync()
            {
                AssertRunbook(await ReadRegisteredRunbookAsync(client, ownerPath, ownerTokens.Access!, ownerHandle, ct));
                AssertRunbook(await ReadRegisteredRunbookAsync(client, "/mcp", peer.Tokens.Access!, peerHandle, ct),
                    alternate: true);
            }

            var earlier = await SendRegisteredRunbookAsync(client, "/mcp", member.Tokens.Access!, ReadRunbook, handle, ct);
            AssertRunbook((earlier.Status, earlier.Body));
            await AssertIndependentReadsAsync();

            await using var witness = await databases.CreateDbContextAsync(ct);
            var writes = witness.Set<MemberResponseWrite>().AsNoTracking().Where(w => w.Handle == handle);
            var baseline = await writes.ToDictionaryAsync(w => w.AttemptId, w => w.ConfirmedAt, ct);
            Assert.Equal(2, baseline.Count); // Initialization and the first read.
            Assert.All(baseline.Values, time => Assert.NotNull(time));

            var pin = member.Opening.Pin;
            var registry = RecoveryRegistry();
            var recoveryHandles = new List<(string Handle, MemberServicePin Pin)>();
            ISpaceMcpAggregatorGrain RecoveryPeer(string key) =>
                InvalidationFake<ISpaceMcpAggregatorGrain>((method, args) =>
                {
                    Assert.Equal(nameof(ISpaceMcpAggregatorGrain.TerminateMemberAsync), method.Name);
                    var requestedPin = Assert.IsType<MemberServicePin>(args![0]);
                    recoveryHandles.Add((key, requestedPin));
                    return Task.FromResult(key == handle && requestedPin == pin);
                });

            async Task CheckRecoveryAsync(ResponseHistory expected)
            {
                // These are fresh recovery services backed by the owner host's database factory.
                // Use the shortest supported retry interval so a second pass can run in this test.
                var page = Assert.IsType<MemberOpeningRecovery.Page>(
                    await new MemberOpeningRecovery(databases).ReadAsync(organization, pin.ActivationId, pin.GrantId, ct: ct));
                var item = Assert.Single(page.Items);
                Assert.Equal(handle, item.Handle);
                Assert.Equal(expected, item.ResponseWrites);

                var runner = new MemberInvalidationRunner(new(databases), new(databases,
                    _ => registry, RecoveryPeer, (_, _) => throw new InvalidOperationException("No backend was reserved.")),
                    RecoveryPublications(databases, clock))
                    { RetryDelay = TimeSpan.FromMilliseconds(1) };
                recoveryHandles.Clear();
                var pendingResponses = 0;
                var returnedResponses = 0;
                MemberInvalidationRunner.Turn turn;
                do
                {
                    turn = Assert.IsType<MemberInvalidationRunner.Turn>(await runner.RunOnceAsync(ct));
                    Assert.Equal((organization, pin.ActivationId), (turn.OrganizationId, turn.ActivationId));
                    Assert.True(turn.Saved);
                    Assert.Equal(0, turn.Page.BackendAttempts);
                    pendingResponses += turn.Page.PendingResponses;
                    returnedResponses += turn.Page.ReturnedResponses;
                }
                while (!turn.PassEnded);
                Assert.Equal((handle, pin), Assert.Single(recoveryHandles));
                Assert.Equal(expected == ResponseHistory.Pending ? (1, 0) : (0, 1),
                    (pendingResponses, returnedResponses));
            }

            using var request = RegisteredRunbookRequest("/mcp", member.Tokens.Access!, ReadRunbook, handle);
            request.Headers.Add(HeldRunbookHeader, "true");
            async Task<RegisteredRunbookResponse> SendHeldRequestAsync()
            {
                using var reply = await client.SendAsync(request, ct);
                var headers = reply.Headers.TryGetValues("Mcp-Session-Id", out var values) ? values.ToArray() : [];
                return new((int)reply.StatusCode, await reply.Content.ReadAsByteArrayAsync(ct), headers);
            }

            var responseTask = SendHeldRequestAsync();
            Guid inFlightAttempt;
            RegisteredRunbookResponse? response = null;
            Exception? responseError;
            try
            {
                var reached = await Task.WhenAny(held.WriteEntered.Task, responseTask).WaitAsync(ct);
                Assert.Same(held.WriteEntered.Task, reached);
                Assert.False(responseTask.IsCompleted);
                var pending = await writes.SingleAsync(w => w.ConfirmedAt == null, ct);
                inFlightAttempt = pending.AttemptId;
                Assert.Equal(pin.ActivationId, pending.ActivationId);
                Assert.Equal(pin.GrantId, pending.GrantId);
                Assert.DoesNotContain(inFlightAttempt, baseline.Keys);
                Assert.Equal(2, Volatile.Read(ref reads));
                Assert.Equal(0, held.BytesForwarded);

                await member.Opening.Withdraw().WaitAsync(ct);
                var denied = await SendRegisteredRunbookAsync(client, "/mcp", member.Tokens.Access!, ReadRunbook, handle, ct);
                Assert.Equal((404, 0, 0), denied.Summary);
                Assert.Equal(2, Volatile.Read(ref reads));

                await CheckRecoveryAsync(ResponseHistory.Pending);
                var unauthorized = await SendRegisteredRunbookAsync(client, "/mcp", member.Tokens.Access!, ReadRunbook, handle, ct);
                Assert.Equal((401, 0, 0), unauthorized.Summary);
                Assert.Equal(2, Volatile.Read(ref reads));
                await AssertIndependentReadsAsync();
                Assert.Equal(inFlightAttempt, await writes.Where(w => w.ConfirmedAt == null)
                    .Select(w => w.AttemptId).SingleAsync(ct));
                Assert.False(responseTask.IsCompleted);
                Assert.False(held.PipelineFinished.Task.IsCompleted);
                Assert.Equal(1, held.Writes);
                Assert.Equal(0, held.BytesForwarded);
            }
            finally
            {
                held.Release.TrySetResult();
                responseError = await Record.ExceptionAsync(async () => { response = await responseTask.WaitAsync(ct); });
            }

            if (interruptWrite)
            {
                Assert.NotNull(responseError);
                Assert.Same(held.Interruption, responseError.GetBaseException());
                Assert.Equal(earlier.Content.Length / 2, held.BytesForwarded);
            }
            else
            {
                Assert.Null(responseError);
                var reply = Assert.IsType<RegisteredRunbookResponse>(response);
                Assert.Equal(200, reply.Status);
                Assert.Empty(reply.SessionHandles);
                Assert.Equal(earlier.Content, reply.Content);
                Assert.Equal(reply.Content.Length, held.BytesForwarded);
            }
            await held.PipelineFinished.Task.WaitAsync(ct);
            Assert.Equal(2, Volatile.Read(ref reads));
            Assert.Equal(1, held.Writes);
            var final = await writes.ToDictionaryAsync(w => w.AttemptId, w => w.ConfirmedAt, ct);
            Assert.Equal(baseline.Keys.Append(inFlightAttempt).Order(), final.Keys.Order());
            Assert.All(baseline, attempt => Assert.Equal(attempt.Value, final[attempt.Key]));
            Assert.Equal(interruptWrite, final[inFlightAttempt] is null);
            Assert.Equal(3L, await witness.Set<MemberResponseCoverage>().Where(c => c.Handle == handle)
                .Select(c => c.AttemptCount).SingleAsync(ct));
            await CheckRecoveryAsync(interruptWrite ? ResponseHistory.Pending : ResponseHistory.AllReturned);
            var retry = await SendRegisteredRunbookAsync(client, "/mcp", member.Tokens.Access!, ReadRunbook, handle, ct);
            Assert.Equal((401, 0, 0), retry.Summary);
            Assert.Equal(2, Volatile.Read(ref reads));
        }, readerCluster: routes.Cluster, beforeReaderEntry: held.Attach);
    }

    private sealed class RegisteredResponseGate(bool interruptWrite)
    {
        private readonly bool _interruptWrite = interruptWrite;
        internal TaskCompletionSource WriteEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource PipelineFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal IOException Interruption { get; } = new("Synthetic interrupted response body.");
        internal int Writes { get; private set; }
        internal int BytesForwarded { get; private set; }

        internal void Attach(WebApplication app) => app.Use(async (context, next) =>
        {
            if (!HttpMethods.IsPost(context.Request.Method) || context.Request.Path != "/mcp" ||
                context.Request.Headers[HeldRunbookHeader] != "true")
            {
                await next(context);
                return;
            }

            var original = context.Response.Body;
            context.Response.Body = new HeldRunbookResponseStream(original, this);
            try { await next(context); }
            finally
            {
                context.Response.Body = original;
                PipelineFinished.TrySetResult();
            }
        });

        private sealed class HeldRunbookResponseStream(Stream inner, RegisteredResponseGate gate) : Stream
        {
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => inner.CanWrite;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush() => inner.Flush();
            public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
                WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
            {
                gate.Writes++;
                gate.WriteEntered.TrySetResult();
                await gate.Release.Task.WaitAsync(TimeSpan.FromSeconds(60), ct);
                var bytes = gate._interruptWrite ? buffer[..(buffer.Length / 2)] : buffer;
                await inner.WriteAsync(bytes, ct);
                gate.BytesForwarded += bytes.Length;
                if (gate._interruptWrite)
                {
                    await inner.FlushAsync(ct);
                    throw gate.Interruption;
                }
            }
        }
    }
}
