using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.GrainInterfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    // A timed-out waiter does not imply that the worker has stopped. Cover
    // either side of the page and of the one permitted notification retry.
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    public Task EmployeeMaintenanceCapacityWaitsForTheRealStampTaskWithoutDelayingListing(int delayed, bool retry) =>
        WithEmployeeListStatusAsync(async card =>
        {
            var org = (await ReadToolObservationCompletionAsync(card.Db, card.Scope)).OrganizationId;
            var session = await OpenHttpDispatchSessionAsync(card.Opening);
            var peer = new MemberToolScope(card.Scope.Pin, card.Scope.Consumer, session.Id.Value, Guid.NewGuid());
            if (retry)
            {
                var stream = Guid.NewGuid();
                card.Reads.Stamp = card.Reads.Stamp with { StreamId = stream };
                card.Reads.Key = card.Reads.Key with { StreamId = stream };
            }
            var outstanding = new TaskCompletionSource<MemberToolWorkerStamp?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            var watch = new MemberToolWatch(card.Observer, card.Scope, _ =>
                ++calls == delayed ? outstanding.Task : Task.FromResult<MemberToolWorkerStamp?>(card.Reads.Stamp));
            var connection = new ConnectionId(card.Reads.Key.ConnectionId);
            var backend = await CreateCapacityStreamBackendAsync(card, card.Scope, connection, watch, async (page, ct) =>
            {
                if (retry && page == 1)
                    Assert.True(await card.WriterServices.GetRequiredService<MemberToolStreams>().OpenAsync(
                        new SessionId(card.Scope.SessionId), connection, card.Reads.Stamp.StreamId, ct));
            });

            try
            {
                var listing = await backend.ReadToolListingAsync(true, default).WaitAsync(TimeSpan.FromSeconds(8));
                AssertCapacityStreamListing(listing, retry ? "Synthetic page 2" : "Synthetic page 1");
                Assert.False(outstanding.Task.IsCompleted);
                Assert.Equal(delayed, calls);
                Assert.Null(listing.Witness);
                Assert.Equal(1, await ActiveEmployeeObservationsAsync(card.Db, org));
                await ReadCapacityCatalogAsync(card.ReaderServices, peer, session.AgentConnectionId.Value, false);
                Assert.False(outstanding.Task.IsCompleted);
                Assert.Equal(1, await ActiveEmployeeObservationsAsync(card.Db, org));
                Assert.Equal(MemberToolStatus.Unavailable, (await card.Observer.ReadAsync(card.Scope, default)).Status);
            }
            finally
            {
                if (delayed == 2) outstanding.TrySetException(new InvalidOperationException("Late synthetic reply"));
                else if (delayed == 3) outstanding.TrySetCanceled();
                else outstanding.TrySetResult(card.Reads.Stamp);
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            while (await ActiveEmployeeObservationsAsync(card.Db, org) != 0)
                await Task.Delay(20, timeout.Token);
            Assert.Equal(MemberToolStatus.Unavailable, (await card.Observer.ReadAsync(card.Scope, default)).Status);
            await AssertCapacityRecoveryAsync(card);
        }, stream: !retry, maintenance: true, budget: true, capacity: true);
}
