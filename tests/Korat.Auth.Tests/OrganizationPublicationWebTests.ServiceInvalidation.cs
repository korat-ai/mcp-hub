using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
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
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ServiceInvalidationRestartsAndRetriesOnlyTheWithdrawnActivation(bool replaceBinding) =>
        WithRenewalHostsAsync(async (writer, reader, _) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var member = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, member);
            using var tokens = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, member);
            var first = await AddSourceAsync(writer, space.SpaceId, name: "Synthetic rollback");
            var firstPublication = await PublishForRenewalAsync(owner, reviewer, review, assignment, first.Id.Value);
            var firstApproval = await RequestRenewalApprovalAsync(browser, owner, member, firstPublication, offline: true);
            var firstTokens = await ExchangeRenewalCodeAsync(tokens, await ConfirmRenewalAsync(browser, firstApproval));
            AssertRenewalSuccess(firstTokens, offline: true);
            var firstBinding = await ValidateRenewalMemberAsync(reader, firstTokens.Access!, firstApproval, true);
            var a = await AssertMemberEntryAsync(reader, firstTokens.Access!, firstBinding, owner.Id);
            var second = await AddSourceAsync(writer, space.SpaceId, name: "Synthetic rollback alternate");
            var secondPublication = await PublishForRenewalAsync(owner, reviewer, review, assignment, second.Id.Value);
            var secondApproval = await RequestRenewalApprovalAsync(browser, owner, member, secondPublication, offline: true);
            var secondTokens = await ExchangeRenewalCodeAsync(tokens, await ConfirmRenewalAsync(browser, secondApproval));
            AssertRenewalSuccess(secondTokens, offline: true);
            var secondBinding = await ValidateRenewalMemberAsync(reader, secondTokens.Access!, secondApproval, true);
            var b = await AssertMemberEntryAsync(reader, secondTokens.Access!, secondBinding, owner.Id);
            var ownerTokens = await ExchangeRenewalCodeAsync(tokens,
                await ConfirmRenewalOwnerAsync(writer, owner, AdmissionResource, false));
            AssertRenewalSuccess(ownerTokens, offline: true);
            var ownerPrincipal = await AssertAdmissionOwnerAsync(reader, owner, ownerTokens.Access!);
            Assert.Equal(a.ConsumerIdentity, b.ConsumerIdentity);
            Assert.Equal(a.SpaceId, b.SpaceId);

            Assert.Null(reader.Services.GetService<MemberSessionInvalidation>());
            var dbs = reader.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            var pin = a.Member!;
            var sibling = b.Member!;
            SpaceMcpBinding? current = new(a.ConsumerIdentity.Value, space.SpaceId) { Member = pin };
            var siblingSession = new SpaceMcpBinding(b.ConsumerIdentity.Value, space.SpaceId) { Member = sibling };
            var ownerSession = new SpaceMcpBinding(ownerPrincipal.ConsumerIdentity.Value, space.SpaceId);
            var lostReply = true;
            var registryUnavailable = false;
            var siblingWithdrawn = false;
            var requestedPins = new List<MemberServicePin>();
            var visible = ImmutableArray.Create("a", "b", "owner", "missing");
            var registry = InvalidationFake<ISpaceMcpConsumerSessionsGrain>((method, _) => method.Name switch
            {
                "ListAsync" => registryUnavailable
                    ? new TaskCompletionSource<ImmutableArray<string>>(TaskCreationOptions.RunContinuationsAsynchronously).Task
                    : Task.FromResult(visible),
                _ => throw new InvalidOperationException("No consumer-wide termination is allowed.")
            });
            ISpaceMcpAggregatorGrain Aggregator(string id) => InvalidationFake<ISpaceMcpAggregatorGrain>((method, args) =>
            {
                if (method.Name == "GetBindingAsync")
                {
                    var observed = id switch { "a" => current, "b" => siblingSession, "owner" => ownerSession, _ => null };
                    if (replaceBinding && id == "a") current = siblingSession;
                    return Task.FromResult(observed);
                }
                Assert.Equal("TerminateMemberAsync", method.Name);
                Assert.Equal("a", id);
                var expected = Assert.IsType<MemberServicePin>(args![0]);
                requestedPins.Add(expected);
                if (current?.Member != expected) return Task.FromResult(false);
                if (lostReply)
                {
                    lostReply = false;
                    return Task.FromException<bool>(new TimeoutException("Synthetic uncertain reply"));
                }
                current = null;
                return Task.FromResult(true);
            });
            var backendCalls = new List<string>();
            async Task CloseBackend(SessionId id, CancellationToken ct)
            {
                backendCalls.Add(id.Value);
                await using var db = await dbs.CreateDbContextAsync(ct);
                var row = await db.Sessions.SingleAsync(s => s.Id == id.Value, ct);
                Assert.True(row.GrantId == pin.GrantId || siblingWithdrawn && row.GrantId == sibling.GrantId);
                row.Status = SessionStatus.Closed;
                await db.SaveChangesAsync(ct);
                // Persisted terminal state is deliberately NOT an upstream ACK.
                if (id.Value == "invalidated-000") throw new TimeoutException("Synthetic lost close reply");
            }
            MemberSessionInvalidation Sweep() => new(dbs, _ => registry, Aggregator, CloseBackend)
            { OperationTimeout = registryUnavailable ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromSeconds(5) };
            Assert.Equal(0, (await Sweep().SweepAsync()).Pending);
            await using (var db = Database(writer))
            {
                for (var i = 0; i < 65; i++) db.Sessions.Add(InvalidationSession($"invalidated-{i:D3}", pin, a.ConsumerIdentity.Value));
                db.Sessions.Add(InvalidationSession("independent", sibling, b.ConsumerIdentity.Value));
                // Migrated/legacy row with no member grant must never be selected.
                db.Sessions.Add(new SessionRecord { Id = "legacy-owner", SpaceId = space.SpaceId,
                    ConsumerId = ownerPrincipal.ConsumerIdentity.Value, McpServerId = first.Id.Value,
                    Status = SessionStatus.Active, StartedAt = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync();
            }
            Assert.Equal(NoContent, await ActOnRequestAsync(member, firstApproval, "withdraw"));
            var page = await Sweep().SweepAsync(pageSize: 1);
            Assert.Equal(1, page.Pending);
            Assert.Equal(1, page.AggregatorAttempts);
            Assert.Equal(0, page.AggregatorMatches);
            Assert.True(page.Unknown > 0);
            Assert.Equal(64, page.BackendAttempts);
            Assert.NotNull(page.Next);
            Assert.All(requestedPins, p => Assert.Equal(pin, p));

            // New service instance, empty volatile registry, same durable queue.
            visible = [];
            var resumed = await Sweep().SweepAsync(page.Next, pageSize: 1);
            Assert.Equal(1, resumed.BackendAttempts);
            Assert.Null(resumed.Next);
            Assert.Equal(65, backendCalls.Distinct().Count());
            var repeated = await Sweep().SweepAsync(pageSize: 1);
            Assert.Equal(64, repeated.StoredTerminal);
            Assert.Equal(0, repeated.BackendAttempts);
            var repeatedEnd = await Sweep().SweepAsync(repeated.Next, pageSize: 1);
            Assert.Equal(1, repeatedEnd.StoredTerminal);
            Assert.Null(repeatedEnd.Next);

            // A delayed admission can persist after the earlier snapshot. The pending
            // work survives; later invocation finds it without closing service B.
            await using (var db = Database(writer))
            {
                db.Sessions.Add(InvalidationSession("late-open", pin, a.ConsumerIdentity.Value));
                await db.SaveChangesAsync();
            }
            visible = ["a", "b", "owner"];
            var retry = await Sweep().SweepAsync(pageSize: 1);
            Assert.Equal(replaceBinding ? 0 : 1, retry.AggregatorMatches);
            var retryEnd = await Sweep().SweepAsync(retry.Next, pageSize: 1);
            Assert.Equal(1, retryEnd.BackendAttempts);
            Assert.Contains("late-open", backendCalls);
            await using (var db = Database(reader))
            {
                var retired = await db.Set<MemberActivation>().SingleAsync(x => x.Id == pin.ActivationId);
                Assert.NotNull(retired.RevokedAt);
                Assert.Null(retired.InvalidationCompletedAt);
                Assert.Equal(SessionStatus.Active, (await db.Sessions.SingleAsync(s => s.Id == "independent")).Status);
                Assert.Equal(SessionStatus.Active, (await db.Sessions.SingleAsync(s => s.Id == "legacy-owner")).Status);
                Assert.Null((await db.Set<MemberActivation>().SingleAsync(x => x.Id == sibling.ActivationId)).RevokedAt);
            }
            Assert.False(await a.CanDeliverAsync(default));
            Assert.True(await b.CanDeliverAsync(default));
            Assert.Equal(ownerPrincipal, await AssertAdmissionOwnerAsync(reader, owner, ownerTokens.Access!));
            Assert.Equal(secondBinding, await ValidateRenewalMemberAsync(reader, secondTokens.Access!, secondApproval, true));

            // A permanently pending first activation cannot starve a later one.
            Assert.Equal(NoContent, await ActOnRequestAsync(member, secondApproval, "withdraw"));
            siblingWithdrawn = true;
            registryUnavailable = true;
            MemberSessionInvalidation.Cursor? cursor = null;
            var pages = 0;
            do
            {
                var result = await Sweep().SweepAsync(cursor, pageSize: 1);
                Assert.True(result.Unknown > 0);
                cursor = result.Next;
                Assert.True(++pages <= 4, "Continuation did not advance past pending work.");
            } while (cursor != null);
            Assert.Contains("independent", backendCalls);
            Assert.DoesNotContain("legacy-owner", backendCalls);
        }, EnableServiceEntry);

    private static SessionRecord InvalidationSession(string id, MemberServicePin pin, string consumer) => new()
    {
        Id = id, SpaceId = pin.SpaceId, GrantId = pin.GrantId, ConsumerId = consumer,
        McpServerId = pin.ServerId, Status = SessionStatus.Active, StartedAt = DateTimeOffset.UtcNow,
        AgentConnectionId = SpaceMcpConsumerIdentity.SyntheticConnectionId("a").Value
    };

    private static T InvalidationFake<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        var proxy = DispatchProxy.Create<T, InvalidationProxy>();
        ((InvalidationProxy)(object)proxy).Handler = handler;
        return proxy;
    }

    public class InvalidationProxy : DispatchProxy
    {
        internal Func<MethodInfo, object?[]?, object?> Handler = null!;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Handler(targetMethod!, args);
    }

    [Fact]
    public async Task ServiceInvalidationConditionalTeardownChecksReplacementAndSetsTombstoneBeforeAwait()
    {
        var pin = new MemberServicePin(Guid.NewGuid(), "auth", Guid.NewGuid(), "app", "client",
            "space", "server", "grant", Guid.NewGuid(), "stamp");
        var grain = new SpaceMcpAggregatorGrain(null!, null!, null!, null!, null!, null!,
            NullLogger<SpaceMcpAggregatorGrain>.Instance);
        InvalidationBinding(grain) = new(SpaceMcpConsumerIdentity.DeriveOAuth(pin.ClientId,
            new(pin.AccountId), new(pin.SpaceId)).Value, pin.SpaceId) { Member = pin };
        Assert.False(await grain.TerminateMemberAsync(pin with { ActivationId = Guid.NewGuid() }));
        Assert.NotNull(await grain.GetBindingAsync());
        var binding = InvalidationBinding(grain)!;
        InvalidationBinding(grain) = binding with { ConsumerId = "another-consumer" };
        Assert.False(await grain.TerminateMemberAsync(pin));
        InvalidationBinding(grain) = binding with { SpaceId = "another-space" };
        Assert.False(await grain.TerminateMemberAsync(pin));
        InvalidationBinding(grain) = binding with { Member = null };
        Assert.False(await grain.TerminateMemberAsync(pin));
        InvalidationBinding(grain) = binding;
        // With no Orleans host, final DeactivateOnIdle fails. The tombstone must
        // already block a second lookup even when teardown cannot finish.
        var stopping = grain.TerminateMemberAsync(pin);
        Assert.Null(await grain.GetBindingAsync());
        await Assert.ThrowsAnyAsync<Exception>(async () => await stopping);
        Assert.False(await grain.TerminateMemberAsync(pin));
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_binding")]
    private static extern ref SpaceMcpBinding? InvalidationBinding(SpaceMcpAggregatorGrain grain);
}
