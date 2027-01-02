using System.Diagnostics.Metrics;
using Korat.Cloud.Maintenance;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MemberRecoveryWorkerPicksUpExpiryAndRetriesAfterLosingTheCheckpoint(bool claimedElsewhere) =>
        WithRenewalHostsAsync(async (writer, reader, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var employee = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, employee);
            using var client = CreateRenewalClient(reader);
            var start = BeginRenewalAuthorization(AdmissionResource, offline: true);
            var approval = await ApproveConfirmationAsync(writer, owner, employee, browser, start.Url);
            var credentials = await ExchangeRenewalCodeAsync(client, await ConfirmRenewalAsync(browser, approval));
            AssertRenewalSuccess(credentials, offline: true);
            var live = await ValidateRenewalMemberAsync(reader, credentials.Access!, approval, true);
            var user = await AssertMemberEntryAsync(reader, credentials.Access!, live, owner.Id);
            var pin = Assert.IsType<MemberServicePin>(user.Member);
            var dbs = reader.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            await using var db = await dbs.CreateDbContextAsync(ct);
            await DateIssuedAccessAsync(db, ct);
            var progress = db.Set<MemberInvalidationProgress>().AsNoTracking();
            Assert.Empty(await progress.ToListAsync(ct));

            // Stop the expiry service before starting recovery in a new host.
            // No browser action or in-memory dispatch connects the two.
            var timer = new IdleNotificationClock(clock.Now);
            var interval = TimeSpan.FromSeconds(30);
            using (var expiry = new MemberExpiryService(writer.Services.GetRequiredService<IServiceScopeFactory>(),
                timer, NullLogger<MemberExpiryService>.Instance))
            {
                await expiry.StartAsync(ct);
                try
                {
                    clock.Now = approval.ExpiresAt;
                    await AdvanceRecoveryAsync(timer, interval, interval, ct);
                }
                finally { await expiry.StopAsync(ct); }
            }
            Assert.False(await user.CanDeliverAsync(ct));
            Assert.Equal(pin.ActivationId, (await progress.SingleAsync(ct)).ActivationId);

            // Lose the first checkpoint after contacting the peer, either
            // through a database failure or a replacement claim.
            if (!claimedElsewhere)
                await db.Database.ExecuteSqlRawAsync("""
                    ALTER TABLE "MemberInvalidationProgress" ADD CONSTRAINT "RejectCheckpoint"
                    CHECK ("ClaimId" IS NOT NULL) NOT VALID
                    """, ct);
            using var measurements = new RecoveryMeasurements(throwAfterRecord: true);
            var registry = RecoveryRegistry();
            await registry.RegisterAsync("original");
            var calls = new List<MemberServicePin>();
            Guid? replacementClaim = null;
            async Task<bool> AcknowledgeAsync(MemberServicePin expected)
            {
                calls.Add(expected);
                if (claimedElsewhere && calls.Count == 1)
                {
                    await MakeInvalidationDueAsync(dbs, pin.ActivationId);
                    replacementClaim = (await new MemberInvalidationQueue(dbs)
                        .ClaimAsync(TimeSpan.FromMinutes(1), ct))?.ClaimId;
                }
                return true;
            }
            var original = new SpaceMcpBinding(user.ConsumerIdentity.Value, pin.SpaceId) { Member = pin };
            var peer = InvalidationFake<ISpaceMcpAggregatorGrain>((method, args) =>
            {
                if (method.Name == nameof(ISpaceMcpAggregatorGrain.GetBindingAsync))
                    return Task.FromResult<SpaceMcpBinding?>(original);
                if (method.Name != nameof(ISpaceMcpAggregatorGrain.TerminateMemberAsync))
                    throw new NotSupportedException(method.Name);
                return AcknowledgeAsync(Assert.IsType<MemberServicePin>(args![0]));
            });
            using var recovery = RecoveryWorkerHost(dbs, timer, _ => registry, _ => peer,
                (_, _) => throw new InvalidOperationException("No backend session was created."));
            await recovery.StartAsync(ct);
            try
            {
                await AdvanceRecoveryAsync(timer, RecoveryPoll, RecoveryPoll, ct);
                Assert.Equal(pin, Assert.Single(calls));
                var failed = await progress.SingleAsync(ct);
                Assert.NotNull(failed.ClaimId);
                Assert.False(failed.RegistryDone);
                if (claimedElsewhere)
                    Assert.Equal(replacementClaim, failed.ClaimId);
                else
                    await db.Database.ExecuteSqlRawAsync("""
                        ALTER TABLE "MemberInvalidationProgress" DROP CONSTRAINT "RejectCheckpoint"
                        """, ct);
                await AdvanceRecoveryAsync(timer, RecoveryPoll, RecoveryPoll, ct);
                Assert.Equal(failed.ClaimId, (await progress.SingleAsync(ct)).ClaimId);
                Assert.Single(calls);
                await MakeInvalidationDueAsync(dbs, pin.ActivationId);
                await AdvanceRecoveryAsync(timer, RecoveryPoll, RecoveryContinue, ct);
                var saved = await progress.SingleAsync(ct);
                Assert.Null(saved.ClaimId);
                Assert.True(saved.RegistryDone);
                Assert.Equal(new[] { pin, pin }, calls);
                measurements.AssertOutcomes(claimedElsewhere ? "lost_claim" : "failed", "idle", "checkpointed");
                Assert.Null(await db.Set<MemberActivation>().Select(a => a.InvalidationCompletedAt).SingleAsync(ct));
                Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Action == AuditActions.MemberActivationRevoked, ct));
            }
            finally { await recovery.StopAsync(ct); }
        }, EnableServiceEntry);

    private sealed class RecoveryMeasurements : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<(long Count, KeyValuePair<string, object?>[] Tags)> _seen = [];

        internal RecoveryMeasurements(bool throwAfterRecord = false,
            string name = "korat.member.recovery.turns")
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "Korat.Cloud.Relay" && instrument.Name == name)
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((_, count, tags, _) =>
            {
                _seen.Add((count, tags.ToArray()));
                if (throwAfterRecord) throw new InvalidOperationException("Synthetic listener failure");
            });
            _listener.Start();
        }

        internal void AssertOutcomes(params string[] expected) =>
            AssertMeasurements(expected.Select(outcome => (outcome, 1L)).ToArray());

        internal void AssertMeasurements(params (string Outcome, long Count)[] expected) =>
            Assert.Equal(expected, _seen.Select(item =>
            {
                var tag = Assert.Single(item.Tags);
                Assert.Equal("korat.outcome", tag.Key);
                return (Assert.IsType<string>(tag.Value), item.Count);
            }));

        public void Dispose() => _listener.Dispose();
    }
}
