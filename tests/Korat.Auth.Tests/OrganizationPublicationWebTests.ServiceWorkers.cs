using Korat.Auth.Tests.SpaceMcp;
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
    public Task ServiceRecoveryStaleWorkerCannotCloseReapprovedServiceOrAdvanceNewClaim() =>
        WithRenewalHostsAsync(async (writer, reader, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var member = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, member);
            using var client = CreateRenewalClient(reader);
            var initial = BeginRenewalAuthorization(AdmissionResource, offline: true);
            var approved = await ApproveConfirmationAsync(writer, owner, member, browser, initial.Url);
            var first = await ExchangeRenewalCodeAsync(client, await ConfirmRenewalAsync(browser, approved));
            AssertRenewalSuccess(first, offline: true);
            var oldGrant = await ValidateRenewalMemberAsync(reader, first.Access!, approved, true);
            var oldEntry = await AssertMemberEntryAsync(reader, first.Access!, oldGrant, owner.Id);
            Assert.Equal(NoContent, await ActOnRequestAsync(member, approved, "withdraw"));

            var approval = await RequestRenewalApprovalAsync(browser, owner, member, approved.PublicationId, offline: true);
            var second = await ExchangeRenewalCodeAsync(client, await ConfirmRenewalAsync(browser, approval));
            AssertRenewalSuccess(second, offline: true);
            var newGrant = await ValidateRenewalMemberAsync(reader, second.Access!, approval, true);
            var entry = await AssertMemberEntryAsync(reader, second.Access!, newGrant, owner.Id);
            var old = oldEntry.Member!;
            var current = entry.Member!;
            Assert.Equal(oldEntry.ConsumerIdentity, entry.ConsumerIdentity);
            Assert.Equal((old.AccountId, old.ApplicationId, old.SpaceId, old.ServerId, old.ClientId),
                (current.AccountId, current.ApplicationId, current.SpaceId, current.ServerId, current.ClientId));
            Assert.NotEqual(old.GrantId, current.GrantId);
            Assert.NotEqual(old.ActivationId, current.ActivationId);
            var consumer = entry.ConsumerIdentity.Value;
            var dbs = reader.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            await using (var db = await dbs.CreateDbContextAsync())
            {
                db.Sessions.AddRange(InvalidationSession("old", old, consumer), InvalidationSession("new", current, consumer));
                await db.SaveChangesAsync();
            }

            var registry = RecoveryRegistry();
            await registry.RegisterAsync("reused-handle");
            var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var binding = new SpaceMcpBinding(consumer, old.SpaceId) { Member = old };
            var requests = new List<MemberServicePin?>();
            var closes = new List<string>();
            async Task<SpaceMcpBinding?> Read(bool hold)
            {
                var snapshot = binding;
                if (hold)
                {
                    observed.TrySetResult();
                    await release.Task;
                }
                return snapshot;
            }
            ISpaceMcpAggregatorGrain Peer(bool hold) => InvalidationFake<ISpaceMcpAggregatorGrain>((method, args) =>
            {
                if (method.Name == nameof(ISpaceMcpAggregatorGrain.GetBindingAsync)) return Read(hold);
                var expected = args?.FirstOrDefault() as MemberServicePin;
                requests.Add(expected);
                return Task.FromResult(binding.Member == expected);
            });
            Task Close(SessionId id, CancellationToken ct)
            {
                closes.Add(id.Value);
                return Task.CompletedTask;
            }
            MemberInvalidationRunner Worker(bool hold) => new(new(dbs),
                new(dbs, _ => registry, _ => Peer(hold), Close) { OperationTimeout = TimeSpan.FromMinutes(2) },
                RecoveryPublications(dbs, clock))
            { PageTimeout = TimeSpan.FromMinutes(3), ClaimLifetime = TimeSpan.FromMinutes(4) };

            var waiting = Worker(true).RunOnceAsync();
            try
            {
                await observed.Task.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.False(waiting.IsCompleted);
                Assert.Null(await Worker(false).RunOnceAsync());
                binding = binding with { Member = current };
                await MakeInvalidationDueAsync(dbs, old.ActivationId);
                var reclaimed = Assert.IsType<MemberInvalidationRunner.Turn>(await Worker(false).RunOnceAsync());
                Assert.True(reclaimed.Saved);
                Assert.Equal(1, reclaimed.Page.Inspected);
                Assert.Equal(0, reclaimed.Page.AggregatorAttempts);
                Assert.Empty(requests);
            }
            finally
            {
                release.TrySetResult();
            }
            var late = Assert.IsType<MemberInvalidationRunner.Turn>(await waiting);
            Assert.False(late.Saved);
            Assert.Equal(0, late.Page.AggregatorMatches);
            Assert.Equal(old, Assert.Single(requests));
            var backend = Assert.IsType<MemberInvalidationRunner.Turn>(await Worker(false).RunOnceAsync());
            Assert.True(backend.Saved && backend.Page.Backend && backend.PassEnded);
            Assert.Equal("old", Assert.Single(closes));
            Assert.False(await oldEntry.CanDeliverAsync(default));
            var policy = reader.Services.GetRequiredService<IMemberServicePolicy>();
            var handle = await ReserveFixtureHandleAsync(policy, entry);
            var fixture = await MemberCatalogTests.RunbookFixtureAsync(entry, policy, _ => Task.FromResult(RunbookResult));
            AssertRunbook(await DispatchFixtureAsync(reader, fixture, handle, second.Access!, ReadRunbook));
        }, EnableServiceEntry);

    [Fact]
    public Task ServiceRecoveryChecksLeaseAfterBothDatabaseLockWaits() =>
        WithWithdrawnServiceAsync(async (dbs, pin, _) =>
        {
            var queue = new MemberInvalidationQueue(dbs);
            foreach (var schedule in new[] { false, true })
            {
                await MakeInvalidationDueAsync(dbs, pin.ActivationId);
                var item = Assert.IsType<MemberInvalidationProgress>(
                    await queue.ClaimAsync(TimeSpan.FromMinutes(1), default));
                item.BackendNext = true;
                await using var blocker = await dbs.CreateDbContextAsync();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var ct = timeout.Token;
                await blocker.Database.OpenConnectionAsync(ct);
                // Change the lease before acquiring an unmodified row lock.
                // Writing the row while holding it would force a fresh predicate
                // check on release and mask a pre-lock expiry check in UPDATE.
                await blocker.Database.ExecuteSqlAsync($"""
                    UPDATE "MemberInvalidationProgress" SET "DueAt" = clock_timestamp() + interval '5 seconds'
                    WHERE "ActivationId" = {pin.ActivationId}
                    """, ct);
                await using var held = await blocker.Database.BeginTransactionAsync(ct);
                if (schedule)
                    await blocker.Database.ExecuteSqlAsync($"""
                        SELECT "OrganizationId" FROM "MemberInvalidationSchedules"
                        WHERE "OrganizationId" = {item.OrganizationId} FOR UPDATE
                        """, ct);
                else
                    await blocker.Database.ExecuteSqlAsync($"""
                        SELECT "ActivationId" FROM "MemberInvalidationProgress"
                        WHERE "ActivationId" = {item.ActivationId} FOR UPDATE
                        """, ct);
                var save = queue.SaveAsync(item, TimeSpan.Zero, ct);
                await WaitForActivationLockAsync(blocker, 1, ct, save);
                async Task<bool> Expired() => await blocker.Database.SqlQuery<bool>($"""
                    SELECT "DueAt" <= clock_timestamp() AS "Value" FROM "MemberInvalidationProgress"
                    WHERE "ActivationId" = {item.ActivationId}
                    """).SingleAsync(ct);
                Assert.False(await Expired());
                await blocker.Database.ExecuteSqlAsync($"""
                    SELECT pg_sleep(GREATEST(0, EXTRACT(epoch FROM "DueAt" - clock_timestamp())::double precision))
                    FROM "MemberInvalidationProgress" WHERE "ActivationId" = {item.ActivationId}
                    """, ct);
                Assert.True(await Expired());
                Assert.False(save.IsCompleted);
                await held.CommitAsync(ct);
                Assert.False(await save);
                var stored = await blocker.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync(ct);
                Assert.Equal(item.ClaimId, stored.ClaimId);
                Assert.False(stored.BackendNext);
            }
        });
}
