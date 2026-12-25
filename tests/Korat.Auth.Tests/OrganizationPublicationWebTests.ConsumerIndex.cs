using System.Data.Common;
using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using ReceiverHistory = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.ReceiverHistory;
using RegistrationHistory = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.RegistrationHistory;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ConsumerIndexReservationSharesCommitWithOpeningAndReceiverStop(bool beforeCommit)
    {
        var handle = MintIntentHandle();
        var fault = new ConsumerIndexReserveFault(handle, beforeCommit);
        return WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = timeout.Token;
            var policy = Assert.IsAssignableFrom<IMemberReceiverPolicy>(opening.Policy);
            await Assert.ThrowsAsync<IOException>(() => policy.ReserveReceiverAsync(opening.Pin, opening.Consumer, handle, ct));
            Assert.Equal(1, fault.Observed);

            var legacyHandle = MintIntentHandle();
            Assert.True(await opening.HandleAsync(legacyHandle, ct));
            await using (var db = await opening.Databases.CreateDbContextAsync(ct))
            {
                var parent = await db.Set<MemberHandleIntent>().AsNoTracking().SingleOrDefaultAsync(h => h.Handle == handle, ct);
                var stop = await db.Set<MemberReceiverStop>().AsNoTracking().SingleOrDefaultAsync(s => s.Handle == handle, ct);
                var registrations = await db.Set<MemberConsumerRegistration>().AsNoTracking().ToArrayAsync(ct);
                if (beforeCommit)
                {
                    Assert.Null(parent);
                    Assert.Null(stop);
                    Assert.Empty(registrations);
                }
                else
                {
                    Assert.NotNull(parent);
                    Assert.Equal((opening.Pin.ActivationId, opening.Pin.GrantId, opening.Consumer.Value),
                        (parent.ActivationId, parent.GrantId, parent.ConsumerId));
                    Assert.NotNull(stop);
                    Assert.NotEqual(Guid.Empty, stop.ReceiverId);
                    Assert.Null(stop.StartedAt);
                    Assert.Null(stop.BlockedAt);
                    Assert.Null(stop.DrainedAt);
                    var registration = Assert.Single(registrations);
                    // The caller never obtained an owner. Its best-effort cleanup can
                    // still close the committed registration using the original receiver ID.
                    Assert.Equal((handle, stop.ReceiverId, parent.ConsumerId, true),
                        (registration.Handle, registration.ReceiverId, registration.ConsumerId, registration.Closed));
                }
            }

            if (!beforeCommit)
                Assert.Null(await policy.ReserveReceiverAsync(opening.Pin, opening.Consumer, handle, ct));
            await opening.Withdraw();
            var page = await SealOpeningEvidenceAsync(opening, ct: ct);
            var legacy = Assert.Single(page.Items, item => item.Handle == legacyHandle);
            Assert.Equal(RegistrationHistory.Unknown, legacy.Registration);
            Assert.Equal(ReceiverHistory.Unknown, legacy.Receiver);
            if (beforeCommit)
            {
                Assert.Single(page.Items);
                Assert.Empty(await ReadConsumerIndexAsync(opening, ct));
            }
            else
            {
                var recovered = Assert.Single(page.Items, item => item.Handle == handle);
                Assert.Equal((RegistrationHistory.Closed, ReceiverHistory.Blocked),
                    (recovered.Registration, recovered.Receiver));
                Assert.True(Assert.Single(await ReadConsumerIndexAsync(opening, ct)).Closed);
                await using var db = await opening.Databases.CreateDbContextAsync(ct);
                var stop = await db.Set<MemberReceiverStop>().AsNoTracking().SingleAsync(ct);
                Assert.Null(stop.StartedAt);
                Assert.NotNull(stop.BlockedAt);
                Assert.Null(stop.DrainedAt);
            }
        }, fault);
    }

    [Fact]
    public Task ConsumerIndexExactClosePreventsStartAndKeepsDrainIndependentAcrossReapproval() =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = timeout.Token;
            var plannedHandle = MintIntentHandle();
            var runningHandle = MintIntentHandle();
            var neighborHandle = MintIntentHandle();
            var planned = await ReserveReceiverAsync(opening, plannedHandle, ct);
            var running = await ReserveReceiverAsync(opening, runningHandle, ct);
            var neighbor = await ReserveReceiverAsync(opening, neighborHandle, ct);
            var policy = Assert.IsAssignableFrom<IMemberReceiverPolicy>(opening.Policy);
            Assert.Null(await policy.ReserveReceiverAsync(opening.Pin, opening.Consumer, plannedHandle, ct));
            Assert.True(await planned.IsIndexedAsync(ct));
            Assert.True(await running.StartAsync(ct));

            await planned.CloseIndexAsync(ct);
            Assert.False(await planned.IsIndexedAsync(ct));
            Assert.False(await planned.StartAsync(ct));
            await running.CloseIndexAsync(ct);
            Assert.False(await running.IsIndexedAsync(ct));
            Assert.True(await neighbor.IsIndexedAsync(ct));
            Assert.True(await neighbor.StartAsync(ct));

            var beforeWithdrawal = await ReadConsumerIndexAsync(opening, ct);
            Assert.Equal(3, beforeWithdrawal.Count);
            Assert.True(Assert.Single(beforeWithdrawal, row => row.Handle == plannedHandle).Closed);
            Assert.True(Assert.Single(beforeWithdrawal, row => row.Handle == runningHandle).Closed);
            Assert.False(Assert.Single(beforeWithdrawal, row => row.Handle == neighborHandle).Closed);
            await using (var db = await opening.Databases.CreateDbContextAsync(ct))
            {
                var stops = await db.Set<MemberReceiverStop>().AsNoTracking().ToDictionaryAsync(s => s.Handle, ct);
                Assert.Null(stops[plannedHandle].StartedAt);
                Assert.Null(stops[plannedHandle].BlockedAt);
                Assert.Null(stops[plannedHandle].DrainedAt);
                Assert.NotNull(stops[runningHandle].StartedAt);
                Assert.Null(stops[runningHandle].DrainedAt);
                Assert.NotNull(stops[neighborHandle].StartedAt);
                Assert.Null(stops[neighborHandle].DrainedAt);
            }

            await opening.Withdraw();
            var fresh = await opening.Reapprove();
            Assert.Equal(opening.Consumer, fresh.Consumer);
            Assert.NotEqual(opening.Pin.ActivationId, fresh.Pin.ActivationId);
            var freshPolicy = Assert.IsAssignableFrom<IMemberReceiverPolicy>(fresh.Policy);
            Assert.Null(await freshPolicy.ReserveReceiverAsync(fresh.Pin, fresh.Consumer, plannedHandle, ct));
            var freshHandle = MintIntentHandle();
            var replacement = await ReserveReceiverAsync(fresh, freshHandle, ct);

            await planned.CloseIndexAsync(ct);
            await running.CloseIndexAsync(ct);
            var sealedPage = await SealOpeningEvidenceAsync(opening, ct: ct);
            Assert.Equal(new[] { plannedHandle, runningHandle, neighborHandle }.Order(),
                sealedPage.Items.Select(item => item.Handle).Order());
            Assert.All(sealedPage.Items, item => Assert.Equal(RegistrationHistory.Closed, item.Registration));
            Assert.True(await replacement.IsIndexedAsync(ct));
            Assert.True(await replacement.StartAsync(ct));

            var registrations = await ReadConsumerIndexAsync(opening, ct);
            Assert.Equal(4, registrations.Count);
            Assert.All(registrations.Where(row => row.Handle != freshHandle), row => Assert.True(row.Closed));
            Assert.False(Assert.Single(registrations, row => row.Handle == freshHandle).Closed);
            Assert.All(registrations, row => Assert.Equal(opening.Consumer.Value, row.ConsumerId));
            Assert.Equal(4, registrations.Select(row => row.ReceiverId).Distinct().Count());

            await running.ConfirmAsync(ct);
            await using var check = await opening.Databases.CreateDbContextAsync(ct);
            var after = await check.Set<MemberReceiverStop>().AsNoTracking().ToDictionaryAsync(s => s.Handle, ct);
            Assert.Null(after[plannedHandle].StartedAt);
            Assert.NotNull(after[plannedHandle].BlockedAt);
            Assert.NotNull(after[runningHandle].DrainedAt);
            Assert.Null(after[neighborHandle].DrainedAt);
            Assert.Null(after[freshHandle].DrainedAt);
        });

    [Fact]
    public Task ConsumerIndexRecoveryReadsWithoutMutationAndSealsOnlyTheSelectedPage() =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var ct = timeout.Token;
            var handles = Enumerable.Range(1, 65).Select(i => i.ToString("X32")).ToArray();
            var final = await ReserveReceiverAsync(opening, handles[^1], ct);
            // Discard the other returned owners as if their process were lost after reserve.
            foreach (var handle in handles[..64].Reverse())
                _ = await ReserveReceiverAsync(opening, handle, ct);
            await opening.Withdraw();

            var progress = await ReadOpeningEvidenceProgressAsync(opening, ct);
            var recovery = new MemberOpeningRecovery(opening.Databases);
            var firstRead = Assert.IsType<MemberOpeningRecovery.Page>(await recovery.ReadAsync(
                progress.OrganizationId, opening.Pin.ActivationId, opening.Pin.GrantId, ct: ct));
            Assert.Equal(64, firstRead.Items.Count);
            Assert.NotNull(firstRead.Next);
            var lastRead = Assert.IsType<MemberOpeningRecovery.Page>(await new MemberOpeningRecovery(opening.Databases)
                .ReadAsync(progress.OrganizationId, opening.Pin.ActivationId, opening.Pin.GrantId, firstRead.Next, ct));
            Assert.Single(lastRead.Items);
            Assert.Null(lastRead.Next);
            Assert.Equal(handles, firstRead.Items.Concat(lastRead.Items).Select(item => item.Handle));
            Assert.All(firstRead.Items.Concat(lastRead.Items), item =>
                Assert.Equal((RegistrationHistory.Open, ReceiverHistory.Planned), (item.Registration, item.Receiver)));
            var beforeSeal = await ReadConsumerIndexAsync(opening, ct);
            Assert.Equal(handles, beforeSeal.Select(row => row.Handle));
            Assert.All(beforeSeal, row => Assert.False(row.Closed));
            await using (var witness = await opening.Databases.CreateDbContextAsync(ct))
            {
                Assert.Equal(handles.Length, await witness.Set<MemberReceiverStop>().CountAsync(ct));
                Assert.False(await witness.Set<MemberReceiverStop>().AnyAsync(stop => stop.BlockedAt != null, ct));
            }

            var firstSeal = await SealOpeningEvidenceAsync(opening, ct: ct);
            Assert.Equal(handles[..64], firstSeal.Items.Select(item => item.Handle));
            Assert.All(firstSeal.Items, item =>
                Assert.Equal((RegistrationHistory.Closed, ReceiverHistory.Blocked), (item.Registration, item.Receiver)));
            var betweenPages = await ReadConsumerIndexAsync(opening, ct);
            Assert.Equal(handles[^1], Assert.Single(betweenPages, row => !row.Closed).Handle);
            Assert.True(await final.IsIndexedAsync(ct));

            var checkpoint = Assert.IsType<string>(firstSeal.Checkpoint);
            var lastSeal = await SealOpeningEvidenceAsync(opening, checkpoint: checkpoint, ct: ct);
            var item = Assert.Single(lastSeal.Items);
            Assert.Equal((handles[^1], RegistrationHistory.Closed, ReceiverHistory.Blocked),
                (item.Handle, item.Registration, item.Receiver));
            Assert.Null(lastSeal.Next);
            Assert.False(await final.IsIndexedAsync(ct));
            Assert.False(await final.StartAsync(ct));

            var registrations = await ReadConsumerIndexAsync(opening, ct);
            Assert.Equal(handles, registrations.Select(row => row.Handle));
            Assert.All(registrations, row => Assert.True(row.Closed));
            await using var db = await opening.Databases.CreateDbContextAsync(ct);
            var stops = await db.Set<MemberReceiverStop>().AsNoTracking().OrderBy(s => s.Handle).ToArrayAsync(ct);
            Assert.Equal(registrations.Select(row => (row.Handle, row.ReceiverId)),
                stops.Select(stop => (stop.Handle, stop.ReceiverId)));
            Assert.All(stops, stop =>
            {
                Assert.NotNull(stop.BlockedAt);
                Assert.Null(stop.StartedAt);
                Assert.Null(stop.DrainedAt);
            });
        });

    private static async Task<IReadOnlyList<MemberConsumerRegistration>> ReadConsumerIndexAsync(
        ApprovedOpening opening, CancellationToken ct)
    {
        await using var db = await opening.Databases.CreateDbContextAsync(ct);
        return await db.Set<MemberConsumerRegistration>().AsNoTracking().OrderBy(row => row.Handle).ToArrayAsync(ct);
    }

    private sealed class ConsumerIndexReserveFault(string handle, bool beforeCommit) : DbTransactionInterceptor
    {
        internal int Observed { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (beforeCommit) Interrupt(eventData);
            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (!beforeCommit) Interrupt(eventData);
            return Task.CompletedTask;
        }

        private void Interrupt(TransactionEventData eventData)
        {
            if (Observed != 0 || eventData.Context?.ChangeTracker.Entries<MemberHandleIntent>()
                    .Any(entry => entry.Entity.Handle == handle) != true) return;
            Observed++;
            throw new IOException("Synthetic interruption at receiver reservation commit.");
        }
    }
}
