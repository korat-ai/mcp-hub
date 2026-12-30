using System.Text.Json;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private sealed record TransferPair(MemberTransfer First, MemberTransfer Next);

    private static async Task<int> HoldClaimedTransferAsync(string stage, ReceiverNeighborPlan plan,
        MemberReceiverReservation receiver,
        IDbContextFactory<KoratDbContext> databases, CancellationToken ct)
    {
        Assert.True(await receiver.StartAsync(ct));
        var target = Assert.IsType<MemberTransferTarget>(receiver.TransferTarget);
        var address = SpaceMcpConsumerIdentity.SyntheticConnectionId(target.Handle);
        var inbox = new SessionRoutingTableTests.ReceiverNatsSubscription();
        var transfers = new MemberTransferStore(databases);
        var inspector = new McpToolCallInspector(new NotificationsNoopSink(), NullLogger<McpToolCallInspector>.Instance);
        await using var table = new SessionRoutingTable(inbox.CreateBackplane(), null!, inspector,
            _ => throw new NotSupportedException(), _ => throw new NotSupportedException(),
            NullLogger<SessionRoutingTable>.Instance, transfers);
        // Setup timeouts must not return the write or dispose the subscription while
        // the supervisor independently reads the database before stopping this process.
        var writer = new HeldReceiverWriter(CancellationToken.None);
        var route = table.BeginMemberStreamRegistration(address, writer, CancellationToken.None, receiver);
        try
        {
            await route.Registered.WaitAsync(ct);
            Signal($"{stage}.handle", target.Handle);
            var id = new SessionId(await AwaitSignalAsync($"{stage}.session", 45));
            Assert.True(route.TryBindBackend(id.Value));
            async Task<MemberTransfer> ReserveAsync() =>
                Assert.IsType<MemberTransfer>(await transfers.ReserveAsync(address, id.Value, ct));
            var first = await ReserveAsync();
            var next = await ReserveAsync();
            var message = TransferFrame(id, 0x41);
            inbox.PushTransfer(message, first.AttemptId);
            Assert.Equal(message, await writer.Began.Task.WaitAsync(ct));
            inbox.PushTransfer(TransferFrame(id, 0x42), next.AttemptId);
            Assert.True(inbox.Messages.Reader.TryPeek(out var queued));
            Assert.NotNull(queued.Data);
            Signal($"{stage}.attempts", JsonSerializer.Serialize(new TransferPair(first, next)));

            Assert.Equal("revoked", await AwaitSignalAsync($"{stage}.close", 45));
            await receiver.CloseIndexAsync(ct);
            await using var db = await databases.CreateDbContextAsync(ct);
            var work = await db.Set<MemberInvalidationProgress>().AsNoTracking()
                .SingleAsync(p => p.ActivationId == plan.Pin.ActivationId, ct);
            Assert.False(await receiver.IsIndexedAsync(ct));
            Assert.True(route.IsActive);
            Assert.False(route.Cleanup.IsCompleted);
            Assert.Equal(1, writer.Count);
            Assert.False(writer.Release.Task.IsCompleted);
            // An unclaimed database row alone would also fit a dropped second frame.
            Assert.Equal(1, inbox.Messages.Reader.Count);
            Assert.True(inbox.Messages.Reader.TryPeek(out var remaining));
            Assert.Same(queued.Data, remaining.Data);
            var ready = new ReceiverExitReady(Environment.ProcessId, plan.Database, work.OrganizationId,
                work.ActivationId, target.Handle, target.ReceiverId);
            Signal(ReceiverReadyFile(stage), JsonSerializer.Serialize(ready));
            await Task.Delay(Timeout.InfiniteTimeSpan);
            return 5;
        }
        finally
        {
            writer.Release.TrySetResult();
        }
    }
}
