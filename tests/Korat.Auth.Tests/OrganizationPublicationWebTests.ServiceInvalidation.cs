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
        WithRenewalHostsAsync(async (writer, reader, clock) =>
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
            Assert.Null(reader.Services.GetService<MemberInvalidationRunner>());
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
            string[] visible = ["a", "b", "owner", "missing"];
            var generation = Guid.NewGuid();
            var registry = InvalidationFake<ISpaceMcpConsumerSessionsGrain>((method, _) => method.Name switch
            {
                "ReadPageAsync" => registryUnavailable
                    ? new TaskCompletionSource<ConsumerSessionPage>(TaskCreationOptions.RunContinuationsAsynchronously).Task
                    : Task.FromResult(new ConsumerSessionPage(generation, visible.Length,
                        [.. visible.Select((id, i) => new ConsumerSessionEntry(i + 1, id))], false)),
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
            MemberInvalidationRunner Runner() => new(new(dbs), new(dbs, _ => registry, Aggregator, CloseBackend)
            { OperationTimeout = registryUnavailable ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromSeconds(5) },
                RecoveryPublications(dbs, clock))
            {
                PageTimeout = TimeSpan.FromMinutes(1), ClaimLifetime = TimeSpan.FromMinutes(2),
                RetryDelay = TimeSpan.FromHours(1)
            };
            // Recreate both the worker and its store for each page. The only
            // continuation available to the next invocation is in PostgreSQL.
            async Task<MemberSessionInvalidation.Page> Run(bool end = false)
            {
                var turn = Assert.IsType<MemberInvalidationRunner.Turn>(await Runner().RunOnceAsync());
                Assert.True(turn.Saved);
                Assert.Equal(end, turn.PassEnded);
                Assert.InRange(turn.Page.Inspected, 0, 64);
                return turn.Page;
            }
            async Task NextPass()
            {
                Assert.Null(await Runner().RunOnceAsync());
                await MakeInvalidationDueAsync(dbs, pin.ActivationId);
            }

            Assert.Null(await Runner().RunOnceAsync());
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
            var page = await Run();
            Assert.Equal(1, page.AggregatorAttempts);
            Assert.Equal(0, page.AggregatorMatches);
            Assert.True(page.Unknown > 0);
            Assert.Equal(0, page.BackendAttempts);
            Assert.All(requestedPins, p => Assert.Equal(pin, p));

            visible = [];
            var firstPage = await Run();
            Assert.Equal(64, firstPage.BackendAttempts);
            Assert.Equal(1, firstPage.Unknown);
            var resumed = await Run(end: true);
            Assert.Equal(1, resumed.BackendAttempts);
            Assert.Equal(65, backendCalls.Distinct().Count());
            await NextPass();
            Assert.Equal(0, (await Run()).Inspected);
            var repeated = await Run();
            Assert.Equal(64, repeated.StoredTerminal);
            Assert.Equal(0, repeated.BackendAttempts);
            Assert.Equal(1, (await Run(end: true)).StoredTerminal);

            // A delayed admission can persist after the earlier snapshot. The pending
            // work survives; later invocation finds it without closing service B.
            await using (var db = Database(writer))
            {
                db.Sessions.Add(InvalidationSession("late-open", pin, a.ConsumerIdentity.Value));
                await db.SaveChangesAsync();
            }
            visible = ["a", "b", "owner"];
            await NextPass();
            var retry = await Run();
            Assert.Equal(replaceBinding ? 0 : 1, retry.AggregatorMatches);
            Assert.Equal(64, (await Run()).StoredTerminal);
            var retryEnd = await Run(end: true);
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
            await MakeInvalidationDueAsync(dbs, pin.ActivationId);
            var turns = new List<MemberInvalidationRunner.Turn>();
            while (await Runner().RunOnceAsync() is { } turn)
            {
                turns.Add(turn);
                Assert.True(turn.Saved);
                if (!turn.Page.Backend) Assert.True(turn.Page.Unknown > 0);
                Assert.InRange(turns.Count, 1, 5);
            }
            Assert.Equal(2, turns.Count(t => t.PassEnded));
            Assert.Equal(2, turns.Take(2).Select(t => t.ActivationId).Distinct().Count());
            Assert.Contains("independent", backendCalls);
            Assert.DoesNotContain("legacy-owner", backendCalls);
        }, EnableServiceEntry);

    // Move only the scheduling deadlines. Leave grants, revocations and
    // saved cursors intact. This avoids sleeping for the retry delay in a test.
    private static async Task MakeInvalidationDueAsync(IDbContextFactory<KoratDbContext> databases, Guid id)
    {
        await using var db = await databases.CreateDbContextAsync();
        // A running worker must not reschedule the organization against the old item deadline.
        await using var tx = await db.Database.BeginTransactionAsync();
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            UPDATE "MemberInvalidationSchedules" SET "DueAt" = statement_timestamp()
            WHERE "OrganizationId" = (SELECT "OrganizationId" FROM "MemberInvalidationProgress" WHERE "ActivationId" = {id})
            """));
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            UPDATE "MemberInvalidationProgress" SET "DueAt" = statement_timestamp() WHERE "ActivationId" = {id}
            """));
        await tx.CommitAsync();
    }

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
