using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ServiceFairnessSkipsLockedOrganizationAndYieldsWithOlderWorkStillDue() =>
        WithServiceFairnessAsync(async (databases, north, south, clock) =>
        {
            var busy = north[0];
            var waiting = north[1];
            await OrderFairnessWorkAsync(databases, busy, waiting, south);
            await using (var db = await databases.CreateDbContextAsync())
            {
                db.Sessions.Add(InvalidationSession("south-live", south.Pin, south.Binding.ConsumerId));
                await db.SaveChangesAsync();
            }

            var generation = Guid.NewGuid();
            var registryReads = new List<(string Consumer, int Limit)>();
            var aggregatorCloses = new List<string>();
            var backendCloses = new List<string>();
            MemberInvalidationRunner Runner() => new(new(databases), new(databases,
                consumer => InvalidationFake<ISpaceMcpConsumerSessionsGrain>((method, args) =>
                {
                    if (method.Name != nameof(ISpaceMcpConsumerSessionsGrain.ReadPageAsync))
                        throw new InvalidOperationException(method.Name);
                    var limit = (int)args![1]!;
                    registryReads.Add((consumer, limit));
                    ConsumerSessionEntry[] entries = consumer == busy.Binding.ConsumerId
                        ? [new(1, "north-first"), new(2, "north-second")]
                        : [];
                    return Task.FromResult(new ConsumerSessionPage(generation, entries.Length,
                        [.. entries.Take(limit)], entries.Length > limit));
                }),
                id => InvalidationFake<ISpaceMcpAggregatorGrain>((method, _) =>
                {
                    if (method.Name == nameof(ISpaceMcpAggregatorGrain.GetBindingAsync))
                        return Task.FromResult<SpaceMcpBinding?>(busy.Binding);
                    aggregatorCloses.Add(id);
                    return Task.FromResult(true);
                }),
                (id, _) =>
                {
                    backendCloses.Add(id.Value);
                    return Task.CompletedTask;
                }), RecoveryPublications(databases, clock)) { PageSize = 1 };

            await using (var db = await databases.CreateDbContextAsync())
            await using (var locked = await db.Database.BeginTransactionAsync())
            {
                await db.Database.ExecuteSqlAsync($"""
                    SELECT "OrganizationId" FROM "MemberInvalidationSchedules"
                    WHERE "OrganizationId" = {busy.Organization} FOR UPDATE
                    """);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var skipped = await AssertFairnessTurnAsync(Runner(), south, timeout.Token);
                Assert.False(skipped.Page.Backend);
                Assert.Equal([(south.Binding.ConsumerId, 1)], registryReads);
                Assert.Empty(aggregatorCloses);
                Assert.Empty(backendCloses);
            }

            var first = await AssertFairnessTurnAsync(Runner(), busy);
            Assert.Equal(1, first.Page.Inspected);
            Assert.Equal(1, first.Page.AggregatorMatches);
            Assert.False(first.PassEnded);
            Assert.Equal(["north-first"], aggregatorCloses);

            // The older north activation is still ready when south receives another turn.
            await using (var db = await databases.CreateDbContextAsync())
            {
                var remaining = await db.Set<MemberInvalidationProgress>()
                    .SingleAsync(row => row.ActivationId == waiting.Pin.ActivationId);
                Assert.Equal(DateTimeOffset.UnixEpoch.AddDays(1), remaining.DueAt);
                Assert.Null(remaining.ClaimId);
                Assert.False(remaining.BackendNext);
            }
            var next = await AssertFairnessTurnAsync(Runner(), south);
            Assert.True(next.Page.Backend);
            Assert.Equal(1, next.Page.BackendAttempts);
            Assert.Equal(["south-live"], backendCloses);
            Assert.Equal([(south.Binding.ConsumerId, 1), (busy.Binding.ConsumerId, 1)], registryReads);
        }, northCount: 2);

    [Fact]
    public Task ServiceFairnessOtherOrganizationSavesWhileFirstWorkerAwaitsRegistry() =>
        WithServiceFairnessAsync(async (databases, north, south, clock) =>
        {
            var busy = Assert.Single(north);
            await OrderFairnessWorkAsync(databases, busy, south);
            using var firstDeadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource<ConsumerSessionPage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var page = new ConsumerSessionPage(Guid.NewGuid(), 0, [], false);
            MemberInvalidationRunner Runner() => new(new(databases), new(databases,
                consumer => InvalidationFake<ISpaceMcpConsumerSessionsGrain>((method, _) =>
                {
                    if (method.Name == nameof(ISpaceMcpConsumerSessionsGrain.ReadPageAsync))
                    {
                        if (consumer == busy.Binding.ConsumerId)
                        {
                            entered.TrySetResult();
                            return resume.Task;
                        }
                        if (consumer == south.Binding.ConsumerId) return Task.FromResult(page);
                    }
                    throw new InvalidOperationException(method.Name);
                }),
                _ => throw new InvalidOperationException("The registry page is empty."),
                (_, _) => throw new InvalidOperationException("Only the registry phase is due."))
                { OperationTimeout = TimeSpan.FromMinutes(1) }, RecoveryPublications(databases, clock))
            {
                PageTimeout = TimeSpan.FromMinutes(1),
                ClaimLifetime = TimeSpan.FromMinutes(2),
            };

            await using var db = await databases.CreateDbContextAsync(firstDeadline.Token);
            Task<MemberInvalidationProgress> ProgressAsync(FairnessActivation target, CancellationToken ct) =>
                db.Set<MemberInvalidationProgress>().AsNoTracking()
                    .SingleAsync(row => row.ActivationId == target.Pin.ActivationId, ct);

            var ongoing = AssertFairnessTurnAsync(Runner(), busy, firstDeadline.Token);
            try
            {
                using var overlapDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var ct = overlapDeadline.Token;
                await entered.Task.WaitAsync(ct);
                var second = await AssertFairnessTurnAsync(Runner(), south, ct);
                Assert.False(second.Page.Backend);
                Assert.Equal(0, second.Page.Unknown);

                var saved = await ProgressAsync(south, ct);
                Assert.Null(saved.ClaimId);
                Assert.True(saved.RegistryDone);
                Assert.True(saved.BackendNext);
                var waiting = await ProgressAsync(busy, ct);
                Assert.NotNull(waiting.ClaimId);
                Assert.False(waiting.RegistryDone);
                Assert.False(waiting.BackendNext);
                Assert.False(ongoing.IsCompleted);
            }
            finally
            {
                resume.TrySetResult(page);
                await ongoing;
            }

            var resumed = await ongoing;
            Assert.False(resumed.Page.Backend);
            Assert.Equal(0, resumed.Page.Unknown);
            var finished = await ProgressAsync(busy, firstDeadline.Token);
            Assert.Null(finished.ClaimId);
            Assert.True(finished.RegistryDone);
            Assert.True(finished.BackendNext);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ServiceFairnessReorderedOrganizationsCloseOnlyTheirMatchingBindings(bool southFirst) =>
        WithServiceFairnessAsync(async (databases, north, south, clock) =>
        {
            var first = southFirst ? south : Assert.Single(north);
            var second = southFirst ? Assert.Single(north) : south;
            Assert.Equal(first.Pin.AccountId, second.Pin.AccountId);
            Assert.Equal(first.Pin.ApplicationId, second.Pin.ApplicationId);
            Assert.Equal(first.Pin.ClientId, second.Pin.ClientId);
            Assert.NotEqual(first.Pin.OwnerId, second.Pin.OwnerId);
            Assert.NotEqual(first.Binding.ConsumerId, second.Binding.ConsumerId);

            var registry = new Dictionary<string, string[]>();
            var bindings = new Dictionary<string, SpaceMcpBinding>();
            var expected = new Dictionary<string, SessionStatus>();
            string Handle(FairnessActivation target) => target.Name + "-aggregator";
            string Backend(FairnessActivation target) => target.Name + "-backend";
            await using (var db = await databases.CreateDbContextAsync())
            {
                foreach (var (target, peer) in new[] { (first, second), (second, first) })
                {
                    var mismatched = target.Name + "-wrong-authorization";
                    bindings.Add(Handle(target), target.Binding);
                    bindings.Add(mismatched, target.Binding with
                    {
                        Member = target.Pin with { AuthorizationId = peer.Pin.AuthorizationId },
                    });
                    registry.Add(target.Binding.ConsumerId, southFirst
                        ? [Handle(target), mismatched, Handle(peer)]
                        : [Handle(peer), mismatched, Handle(target)]);

                    var own = InvalidationSession(Backend(target), target.Pin, target.Binding.ConsumerId);
                    var crossedSpace = InvalidationSession(own.Id + "-space", target.Pin, target.Binding.ConsumerId);
                    crossedSpace.SpaceId = peer.Pin.SpaceId;
                    var crossedServer = InvalidationSession(own.Id + "-server", target.Pin, target.Binding.ConsumerId);
                    crossedServer.McpServerId = peer.Pin.ServerId;
                    var crossedConsumer = InvalidationSession(own.Id + "-consumer", target.Pin, peer.Binding.ConsumerId);
                    var crossedGrant = InvalidationSession(own.Id + "-grant", target.Pin, target.Binding.ConsumerId);
                    crossedGrant.GrantId = peer.Pin.GrantId;
                    db.Sessions.AddRange(own, crossedSpace, crossedServer, crossedConsumer, crossedGrant);
                    expected.Add(own.Id, SessionStatus.Closed);
                    foreach (var row in new[] { crossedSpace, crossedServer, crossedConsumer, crossedGrant })
                        expected.Add(row.Id, SessionStatus.Active);
                }
                await db.SaveChangesAsync();
            }

            var generation = Guid.NewGuid();
            var registryCalls = new List<(string Consumer, string Operation)>();
            var bindingReads = new List<string>();
            var aggregatorCloses = new List<(string Id, string Operation, MemberServicePin? Pin)>();
            var backendCloses = new List<string>();
            MemberInvalidationRunner Runner() => new(new(databases), new(databases,
                consumer => InvalidationFake<ISpaceMcpConsumerSessionsGrain>((method, _) =>
                {
                    registryCalls.Add((consumer, method.Name));
                    if (method.Name != nameof(ISpaceMcpConsumerSessionsGrain.ReadPageAsync))
                        throw new InvalidOperationException(method.Name);
                    var handles = registry[consumer];
                    return Task.FromResult(new ConsumerSessionPage(generation, handles.Length,
                        [.. handles.Select((id, index) => new ConsumerSessionEntry(index + 1, id))], false));
                }),
                id => InvalidationFake<ISpaceMcpAggregatorGrain>((method, args) =>
                {
                    if (method.Name == nameof(ISpaceMcpAggregatorGrain.GetBindingAsync))
                    {
                        bindingReads.Add(id);
                        return Task.FromResult<SpaceMcpBinding?>(bindings[id]);
                    }
                    var pin = args?.FirstOrDefault() as MemberServicePin;
                    aggregatorCloses.Add((id, method.Name, pin));
                    return Task.FromResult(bindings[id].Member == pin);
                }),
                async (id, ct) =>
                {
                    backendCloses.Add(id.Value);
                    await using var db = await databases.CreateDbContextAsync(ct);
                    var row = await db.Sessions.SingleAsync(session => session.Id == id.Value, ct);
                    row.Status = SessionStatus.Closed;
                    await db.SaveChangesAsync(ct);
                }), RecoveryPublications(databases, clock));

            await OrderFairnessWorkAsync(databases, first, second);
            foreach (var target in new[] { first, second })
            {
                var turn = await AssertFairnessTurnAsync(Runner(), target);
                Assert.False(turn.Page.Backend);
                Assert.Equal([(target.Binding.ConsumerId, nameof(ISpaceMcpConsumerSessionsGrain.ReadPageAsync))],
                    registryCalls);
                Assert.Equal(registry[target.Binding.ConsumerId], bindingReads);
                Assert.Equal([(Handle(target), nameof(ISpaceMcpAggregatorGrain.TerminateMemberAsync), target.Pin)],
                    aggregatorCloses);
                Assert.Empty(backendCloses);
                registryCalls.Clear();
                bindingReads.Clear();
                aggregatorCloses.Clear();
            }
            await OrderFairnessWorkAsync(databases, second, first);
            foreach (var target in new[] { second, first })
            {
                var turn = await AssertFairnessTurnAsync(Runner(), target);
                Assert.True(turn.Page.Backend);
                Assert.True(turn.PassEnded);
                Assert.Equal([Backend(target)], backendCloses);
                Assert.Empty(registryCalls);
                Assert.Empty(bindingReads);
                Assert.Empty(aggregatorCloses);
                backendCloses.Clear();
            }
            await using var check = await databases.CreateDbContextAsync();
            var ids = expected.Keys.ToArray();
            var actual = await check.Sessions.Where(row => ids.Contains(row.Id))
                .ToDictionaryAsync(row => row.Id, row => row.Status);
            Assert.Equal(expected.OrderBy(pair => pair.Key), actual.OrderBy(pair => pair.Key));
        });

    private sealed record FairnessActivation(string Name, Guid Organization, SpaceMcpBinding Binding)
    {
        public MemberServicePin Pin => Binding.Member!;
    }

    private static Task WithServiceFairnessAsync(
        Func<IDbContextFactory<KoratDbContext>, FairnessActivation[], FairnessActivation, TimeProvider, Task> run,
        int northCount = 1) =>
        WithRenewalHostsAsync(async (writer, reader, clock) =>
        {
            using var north = await SignInAsync(writer, "owner");
            using var south = await SignInAsync(writer, "south");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, employee);
            using var client = CreateRenewalClient(reader);

            async Task<FairnessActivation[]> WithdrawAsync(Account owner, string organization, int count)
            {
                var space = await EnableAsync(owner, organization);
                var review = await InviteAsync(owner, space, reviewer);
                var assignment = await InviteAsync(owner, space, employee);
                var approvals = new FairnessActivation[count];
                for (var index = 0; index < count; index++)
                {
                    var source = await AddSourceAsync(writer, space.SpaceId, name: $"{AdmissionSourceName} {index}");
                    var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
                    var approval = await RequestRenewalApprovalAsync(browser, owner, employee, publication, offline: true);
                    var tokens = await ExchangeRenewalCodeAsync(client, await ConfirmRenewalAsync(browser, approval));
                    AssertRenewalSuccess(tokens, offline: true);
                    var live = await ValidateRenewalMemberAsync(reader, tokens.Access!, approval, true);
                    var principal = await AssertMemberEntryAsync(reader, tokens.Access!, live, owner.Id);
                    approvals[index] = new(organization + "-" + index, space.OrganizationId!.Value,
                        new(principal.ConsumerIdentity.Value, principal.SpaceId.Value) { Member = principal.Member });
                    Assert.Equal(NoContent, await ActOnRequestAsync(employee, approval, "withdraw"));
                    // Keep one eligible publication in the next consent form.
                    Assert.Equal(NoContent, await ActAsync(owner, publication, "withdraw"));
                }
                return approvals;
            }

            var oldWork = await WithdrawAsync(north, "North", northCount);
            var peer = Assert.Single(await WithdrawAsync(south, "South", 1));
            Assert.NotEqual(oldWork[0].Organization, peer.Organization);
            var databases = reader.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            await run(databases, oldWork, peer, clock);
        }, EnableServiceEntry);

    private static async Task OrderFairnessWorkAsync(IDbContextFactory<KoratDbContext> databases,
        params FairnessActivation[] order)
    {
        await using var db = await databases.CreateDbContextAsync();
        var organizations = new HashSet<Guid>();
        for (var index = 0; index < order.Length; index++)
        {
            var target = order[index];
            var due = DateTimeOffset.UnixEpoch.AddDays(index);
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                UPDATE "MemberInvalidationProgress" SET "DueAt" = {due}
                WHERE "ActivationId" = {target.Pin.ActivationId} AND "OrganizationId" = {target.Organization}
                """));
            if (organizations.Add(target.Organization))
                Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                    UPDATE "MemberInvalidationSchedules" SET "DueAt" = {due} WHERE "OrganizationId" = {target.Organization}
                    """));
        }
    }

    private static async Task<MemberInvalidationRunner.Turn> AssertFairnessTurnAsync(
        MemberInvalidationRunner runner, FairnessActivation expected, CancellationToken ct = default)
    {
        var turn = Assert.IsType<MemberInvalidationRunner.Turn>(await runner.RunOnceAsync(ct));
        Assert.Equal(expected.Organization, turn.OrganizationId);
        Assert.Equal(expected.Pin.ActivationId, turn.ActivationId);
        Assert.True(turn.Saved);
        return turn;
    }
}
