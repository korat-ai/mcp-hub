using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ServiceRecoveryVisitsEachHandleOncePerPassAcrossWorkerRestarts() =>
        WithWithdrawnServiceAsync(async (dbs, pin, consumer, clock) =>
        {
            var registry = RecoveryRegistry();
            var handles = Enumerable.Range(0, 1024).Select(i => $"live-{i:D4}").ToArray();
            var targets = handles.Where((_, i) => i % 67 == 0).ToHashSet();
            foreach (var id in handles) await registry.RegisterAsync(id);
            var persisted = Enumerable.Range(0, 65).Select(i => $"row-{i:D3}").ToArray();
            async Task AddSessions(params string[] ids)
            {
                await using var db = await dbs.CreateDbContextAsync();
                foreach (var id in ids) db.Sessions.Add(InvalidationSession(id, pin, consumer));
                await db.SaveChangesAsync();
            }
            await AddSessions(persisted);
            var reads = new List<string>();
            var closes = new List<(string Id, object? Expected)>();
            var relays = new List<string>();
            var other = pin with { ActivationId = Guid.NewGuid() };
            ISpaceMcpAggregatorGrain Aggregator(string id) =>
                InvalidationFake<ISpaceMcpAggregatorGrain>((method, args) =>
                {
                    if (method.Name == "GetBindingAsync")
                    {
                        reads.Add(id);
                        var active = targets.Contains(id) || id == "new-live" ? pin : other;
                        return Task.FromResult<SpaceMcpBinding?>(new(consumer, pin.SpaceId) { Member = active });
                    }
                    closes.Add((id, args![0]));
                    return Task.FromResult(true);
                });
            Task Close(SessionId id, CancellationToken ct)
            {
                relays.Add(id.Value);
                return Task.CompletedTask;
            }
            async Task Pass(bool insert)
            {
                for (var turn = 0; ; turn++)
                {
                    Assert.True(turn < 24, "A fixed snapshot must drain despite new registrations.");
                    var atStart = reads.Count + relays.Count;
                    // Reconstruct the runner and both of its dependencies every time.
                    var runner = RecoveryRunner(dbs, clock, registry, Aggregator, Close);
                    var result = Assert.IsType<MemberInvalidationRunner.Turn>(await runner.RunOnceAsync());
                    Assert.True(result.Saved);
                    Assert.Equal(pin.ActivationId, result.ActivationId);
                    Assert.Equal(0, result.Page.Unknown);
                    Assert.Equal(reads.Count + relays.Count - atStart, result.Page.Inspected);
                    Assert.InRange(result.Page.Inspected, 1, 64);
                    if (insert && turn == 0)
                    {
                        Assert.False(result.Page.Backend);
                        Assert.Equal(64, reads.Count);
                        await registry.RegisterAsync("new-live");
                    }
                    if (insert && turn == 1)
                    {
                        Assert.True(result.Page.Backend);
                        Assert.Equal(64, relays.Count);
                        await AddSessions("earlier", "z-later");
                    }
                    if (result.PassEnded) break;
                }
                Assert.Null(await RecoveryRunner(dbs, clock, registry, Aggregator, Close).RunOnceAsync());
                Assert.All(closes, c => Assert.Equal(pin, c.Expected));
            }

            await Pass(true);
            Assert.Equal(handles, reads);
            Assert.Equal(targets.Order(), closes.Select(c => c.Id).Order());
            Assert.Equal(persisted, relays);
            reads.Clear();
            closes.Clear();
            relays.Clear();
            await MakeInvalidationDueAsync(dbs, pin.ActivationId);
            await Pass(false);
            Assert.Equal(handles.Append("new-live"), reads);
            Assert.Equal(targets.Append("new-live").Order(), closes.Select(c => c.Id).Order());
            Assert.Equal(persisted.Append("earlier").Append("z-later").Order(), relays.Order());

            await using var check = await dbs.CreateDbContextAsync();
            var original = await check.Set<MemberActivation>().SingleAsync(x => x.Id == pin.ActivationId);
            Assert.NotNull(original.RevokedAt);
            Assert.Null(original.InvalidationCompletedAt);
        });

    [Fact]
    public Task ServiceRecoveryFencesExpiredAndReplacedClaimsAfterCancellation() =>
        WithWithdrawnServiceAsync(async (dbs, pin, consumer, clock) =>
        {
            using var cancel = new CancellationTokenSource();
            var registry = RecoveryRegistry();
            await registry.RegisterAsync("first");
            await registry.RegisterAsync("second");
            var inspected = new List<string>();
            ISpaceMcpAggregatorGrain Lookup(string id) =>
                InvalidationFake<ISpaceMcpAggregatorGrain>((method, _) =>
                {
                    inspected.Add(id);
                    if (inspected.Count == 1) cancel.Cancel();
                    return Task.FromResult<SpaceMcpBinding?>(new(consumer, pin.SpaceId));
                });
            var runner = RecoveryRunner(dbs, clock, registry, Lookup, (_, _) => throw new InvalidOperationException());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunOnceAsync(cancel.Token));
            Assert.Equal(new[] { "first" }, inspected);
            await using var db = await dbs.CreateDbContextAsync();
            var abandoned = await db.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync();
            Assert.NotNull(abandoned.ClaimId);
            Assert.Equal(0, abandoned.RegistryAfter);
            Assert.False(abandoned.RegistryDone);
            Assert.Null(await runner.RunOnceAsync());

            await MakeInvalidationDueAsync(dbs, pin.ActivationId);
            var queue = new MemberInvalidationQueue(dbs);
            abandoned.BackendNext = true;
            Assert.False(await queue.SaveAsync(abandoned, TimeSpan.Zero, default));
            var newer = Assert.IsType<MemberInvalidationProgress>(
                await queue.ClaimAsync(TimeSpan.FromMinutes(2), default));
            Assert.NotEqual(abandoned.ClaimId, newer.ClaimId);
            Assert.False(await queue.SaveAsync(abandoned, TimeSpan.Zero, default));
            Assert.False(newer.BackendNext);
            Assert.True(await queue.SaveAsync(newer, TimeSpan.Zero, default));
            Assert.False(await queue.SaveAsync(newer, TimeSpan.Zero, default));
            var replay = Assert.IsType<MemberInvalidationRunner.Turn>(await runner.RunOnceAsync());
            Assert.True(replay.Saved);
            Assert.Equal(0, replay.Page.Unknown);
            Assert.Equal(new[] { "first", "first", "second" }, inspected);
        });

    [Fact]
    public Task ServiceRecoverySurvivesAStuckHandleAndARegistryGenerationChange() =>
        WithWithdrawnServiceAsync(async (dbs, pin, consumer, clock) =>
        {
            var registry = RecoveryRegistry();
            await registry.RegisterAsync("stuck");
            await registry.RegisterAsync("lost-with-index");
            var seen = new List<string>();
            var closed = new List<string>();
            ISpaceMcpAggregatorGrain Lookup(string id) =>
                InvalidationFake<ISpaceMcpAggregatorGrain>((method, _) =>
                {
                    if (method.Name == "GetBindingAsync")
                    {
                        seen.Add(id);
                        if (id == "stuck")
                            return new TaskCompletionSource<SpaceMcpBinding?>(
                                TaskCreationOptions.RunContinuationsAsynchronously).Task;
                        return Task.FromResult<SpaceMcpBinding?>(new(consumer, pin.SpaceId) { Member = pin });
                    }
                    closed.Add(id);
                    return Task.FromResult(true);
                });
            async Task<MemberInvalidationRunner.Turn> Next()
            {
                var result = Assert.IsType<MemberInvalidationRunner.Turn>(await RecoveryRunner(dbs, clock, registry,
                    Lookup, (_, _) => throw new InvalidOperationException(), 1).RunOnceAsync());
                Assert.True(result.Saved);
                return result;
            }

            var stuck = await Next();
            Assert.Equal(1, stuck.Page.Unknown);
            Assert.False(stuck.Page.Backend);
            Assert.True((await Next()).Page.Backend);
            registry = RecoveryRegistry();
            await registry.RegisterAsync("replacement-1");
            await registry.RegisterAsync("replacement-2");
            var reset = await Next();
            Assert.True(reset.PassEnded);
            Assert.Equal(1, reset.Page.Unknown);
            Assert.Equal(new[] { "replacement-1" }, closed);
            await MakeInvalidationDueAsync(dbs, pin.ActivationId);
            Assert.True((await Next()).Page.Backend);
            var continued = await Next();
            Assert.True(continued.PassEnded);
            Assert.Equal(new[] { "stuck", "replacement-1", "replacement-2" }, seen);
            Assert.Equal(new[] { "replacement-1", "replacement-2" }, closed);
        });

    [Fact]
    public Task ServiceRecoveryPageDeadlineCheckpointsOnlyAttemptedEntries() =>
        WithWithdrawnServiceAsync(async (dbs, pin, consumer, clock) =>
        {
            var registry = RecoveryRegistry();
            await registry.RegisterAsync("slow");
            await registry.RegisterAsync("remaining");
            using var deadline = new CancellationTokenSource();
            var reads = new List<string>();
            ISpaceMcpAggregatorGrain Lookup(string id) =>
                InvalidationFake<ISpaceMcpAggregatorGrain>((method, _) =>
                {
                    reads.Add(id);
                    if (id != "slow")
                        return Task.FromResult<SpaceMcpBinding?>(new(consumer, pin.SpaceId));
                    deadline.Cancel();
                    return new TaskCompletionSource<SpaceMcpBinding?>(
                        TaskCreationOptions.RunContinuationsAsynchronously).Task;
                });
            var queue = new MemberInvalidationQueue(dbs);
            var claimed = Assert.IsType<MemberInvalidationProgress>(
                await queue.ClaimAsync(TimeSpan.FromMinutes(2), default));
            var sweep = new MemberSessionInvalidation(dbs, _ => registry, Lookup,
                (_, _) => throw new InvalidOperationException());
            var partial = await sweep.ProcessAsync(claimed, 64, deadline.Token, default);
            Assert.Equal(1, partial.Inspected);
            Assert.Equal(1, partial.Unknown);
            Assert.Equal(1, claimed.RegistryAfter);
            Assert.True(await queue.SaveAsync(claimed, TimeSpan.Zero, default));
            var runner = RecoveryRunner(dbs, clock, registry, Lookup, (_, _) => throw new InvalidOperationException());
            var backend = Assert.IsType<MemberInvalidationRunner.Turn>(await runner.RunOnceAsync());
            Assert.True(backend.Page.Backend && backend.PassEnded && backend.Saved);
            await MakeInvalidationDueAsync(dbs, pin.ActivationId);
            var next = Assert.IsType<MemberInvalidationRunner.Turn>(await runner.RunOnceAsync());
            Assert.True(next.Saved);
            Assert.Equal(1, next.Page.Inspected);
            Assert.Equal(new[] { "slow", "remaining" }, reads);
        });

    private static SpaceMcpConsumerSessionsGrain RecoveryRegistry() =>
        new(NullLogger<SpaceMcpConsumerSessionsGrain>.Instance);

    private static MemberInvalidationRunner RecoveryRunner(IDbContextFactory<KoratDbContext> dbs, TimeProvider clock,
        ISpaceMcpConsumerSessionsGrain registry, Func<string, ISpaceMcpAggregatorGrain> lookup,
        Func<SessionId, CancellationToken, Task> close, int pageSize = 64) =>
        new(new(dbs), new(dbs, _ => registry, lookup, close) { OperationTimeout = TimeSpan.FromMilliseconds(200) },
            RecoveryPublications(dbs, clock))
        {
            PageSize = pageSize, PageTimeout = TimeSpan.FromMinutes(1),
            ClaimLifetime = TimeSpan.FromMinutes(2), RetryDelay = TimeSpan.FromHours(1)
        };

    private static Task WithWithdrawnServiceAsync(
        Func<IDbContextFactory<KoratDbContext>, MemberServicePin, string, Task> verify) =>
        WithWithdrawnServiceAsync((dbs, pin, consumer, _) => verify(dbs, pin, consumer));

    private static Task WithWithdrawnServiceAsync(
        Func<IDbContextFactory<KoratDbContext>, MemberServicePin, string, TimeProvider, Task> verify) =>
        WithRenewalHostsAsync(async (writer, reader, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var member = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, member);
            using var client = CreateRenewalClient(reader);
            var initial = BeginRenewalAuthorization(AdmissionResource, offline: true);
            var approval = await ApproveConfirmationAsync(writer, owner, member, browser, initial.Url);
            var pair = await ExchangeRenewalCodeAsync(client, await ConfirmRenewalAsync(browser, approval));
            AssertRenewalSuccess(pair, offline: true);
            var binding = await ValidateRenewalMemberAsync(reader, pair.Access!, approval, true);
            var principal = await AssertMemberEntryAsync(reader, pair.Access!, binding, owner.Id);
            Assert.Equal(NoContent, await ActOnRequestAsync(member, approval, "withdraw"));
            Assert.False(await principal.CanDeliverAsync(default));
            await verify(reader.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>(),
                principal.Member!, principal.ConsumerIdentity.Value, clock);
        }, EnableServiceEntry);
}
