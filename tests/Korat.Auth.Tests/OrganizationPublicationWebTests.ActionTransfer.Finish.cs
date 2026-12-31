using System.Collections.Concurrent;
using System.Data.Common;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [SkippableTheory]
    [InlineData("before")]
    [InlineData("after")]
    [InlineData("both")]
    public Task ActionTransferRetriesOnlyTheOriginalFinishAfterAStorageFailure(string loss)
    {
        var fault = new TransferFinishFault(loss);
        return WithActionTransferAsync(async (source, queue, wire) =>
        {
            var ct = source.Token;
            var ticket = await QueuedTicketAsync(source);
            var first = QueuedOffer(ticket, 651);
            fault.Attempt = first.AttemptId;
            await queue.SendAsync(first);
            var packet = await wire.ReadPacketAsync(ct);
            Assert.Equal(first, packet.Reply.Dispatch);
            await queue.ReplyAsync(651, allowed: true);

            // Repeat both the worker offer and the packet. A subsequent reply
            // on this same FIFO proves the first handler finished even if
            // neither confirmation reached the database.
            await queue.SendAsync(first);
            await wire.PublishPacketAsync(packet, ct);
            Assert.Equal(packet.TransferId, (await wire.ReadPacketAsync(ct)).TransferId);
            await ReadFreshAsync(source, queue, 652);
            var next = await wire.ReadPacketAsync(ct);
            Assert.Equal(652, next.Reply.Dispatch.RequestId);
            Assert.Equal(first.ReceiverId, next.Reply.Dispatch.ReceiverId);
            var neighbor = await WaitForActionTransferAsync(source, next.Reply.Dispatch.AttemptId,
                r => r.FinishedAt.HasValue);
            Assert.False(neighbor.Withheld);
            await WaitForTransferStageAsync(source, next.Reply.Dispatch.AttemptId, "publication", "returned");
            await AssertTransferBindingAsync(source, next, neighbor, "returned", "returned");
            await AssertStartedAsync(source, first);
            queue.AssertReceived(source, 651, 652);
            Assert.Equal(new[] { first, next.Reply.Dispatch }, queue.OfferedReplies.Select(r => r.Dispatch));
            Assert.Equal(new[] { first, next.Reply.Dispatch }, queue.ReturnedReplies.Select(r => r.Dispatch));
            queue.AssertNoOrdinaryReply();
            wire.AssertNoPacket();

            await WaitForTransferStageAsync(source, first.AttemptId, "publication", "returned");
            var row = await WaitForActionTransferAsync(source, first.AttemptId, _ => true);
            await AssertTransferBindingAsync(source, packet, row, "returned", "returned");
            Assert.False(row.Withheld);
            var claim = Assert.IsType<Guid>(row.ActionClaimId);
            var writes = fault.Writes.ToArray();
            Assert.Equal(2, writes.Length);
            Assert.Equal(writes[0], writes[1]);
            var binding = new[] { row.AttemptId, first.AttemptId, packet.SourceReservationId,
                packet.PublicationId, first.ReceiverId, claim };
            var finish = Assert.Single(writes[0].Except(binding));
            Assert.NotEqual(Guid.Empty, finish);
            Assert.Equal(binding.Append(finish).Order(), writes[0]);

            var unresolved = loss == "both";
            Assert.Equal(!unresolved, row.FinishedAt.HasValue);
            Assert.Equal(unresolved ? (Guid?)null : finish, row.ActionFinishId);
            if (loss == "after")
            {
                // The first update committed. The retry affected zero rows and
                // re-read the exact confirmation, including the original claim.
                Assert.Equal(new[] { 1, 0 }, fault.Affected);
                Assert.Equal(writes[0], Assert.Single(fault.Readbacks));
            }
            else
            {
                Assert.Equal(unresolved ? Array.Empty<int>() : new[] { 1 }, fault.Affected);
                Assert.Empty(fault.Readbacks);
            }

            if (!unresolved)
            {
                // A new finish identity cannot take credit for a prior commit,
                // even with the exact packet, claim and outcome.
                var transfer = Assert.IsType<MemberActionTransfer>(
                    MemberActionTransfer.Bind(packet, source.Receiver.TransferTarget!));
                Assert.False(await wire.SourceStore.FinishActionAsync(transfer, claim, withheld: false));
            }

            var registration = Assert.IsType<SessionRoutingTable.AgentStreamRegistration>(queue.ReplyRegistration);
            await registration.CloseAsync().WaitAsync(ct);
            await registration.Cleanup.WaitAsync(ct);
            await source.Card.Withdraw().WaitAsync(ct);

            // The start and both outputs are complete in all three cases.
            // Draining the receiver cannot settle a missing transfer receipt.
            var transfers = await source.Card.Db.Set<MemberTransferAttempt>().AsNoTracking()
                .Where(t => t.ReceiverId == first.ReceiverId).ToListAsync(ct);
            var retained = Assert.Single(transfers, t => t.AttemptId == packet.TransferId);
            Assert.Equal(row.ActionFinishId, retained.ActionFinishId);
            Assert.Equal(row.FinishedAt, retained.FinishedAt);
            var remaining = transfers.Where(t => t.FinishedAt == null);
            if (unresolved) Assert.Equal(packet.TransferId, Assert.Single(remaining).AttemptId);
            else Assert.Empty(remaining);
            var pin = ticket.Scope.Pin;
            Assert.False(await MemberActionStart.HasOutstandingForRemovalAsync(source.Card.Db,
                pin.ActivationId, pin.GrantId, ct));
            var page = await new MemberOpeningRecovery(source.Card.Opening.Databases)
                .ReadAsync(ticket.Scope.Organization.Value, pin.ActivationId, pin.GrantId, ct: ct);
            Assert.NotNull(page);
            var item = Assert.Single(page.Items, i => i.Handle == row.Handle);
            Assert.Equal(MemberOpeningRecovery.ReceiverHistory.Drained, item.Receiver);
            Assert.Equal(unresolved ? MemberOpeningRecovery.TransferHistory.Pending
                : MemberOpeningRecovery.TransferHistory.AllSettled, item.Transfers);
        }, receiverInterceptor: fault);
    }

    private sealed class TransferFinishFault(string loss) : DbCommandInterceptor
    {
        internal Guid Attempt { get; set; }
        internal ConcurrentQueue<Guid[]> Writes { get; } = new();
        internal ConcurrentQueue<int> Affected { get; } = new();
        internal ConcurrentQueue<Guid[]> Readbacks { get; } = new();

        private bool Matches(DbCommand command) => HasAttempt(command, Attempt) &&
            command.CommandText.Contains("\"MemberTransferAttempts\"", StringComparison.Ordinal) &&
            command.CommandText.Contains("\"ActionFinishId\"", StringComparison.Ordinal);

        private static Guid[] Ids(DbCommand command) => command.Parameters.Cast<DbParameter>()
            .Select(p => p.Value).OfType<Guid>().Order().ToArray();

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (Matches(command))
            {
                Writes.Enqueue(Ids(command));
                if (loss == "both" || (loss == "before" && Writes.Count == 1))
                    throw new IOException("Synthetic unavailable finish write.");
            }
            return new(result);
        }

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken ct = default)
        {
            if (Matches(command))
            {
                Affected.Enqueue(result);
                if (loss == "after" && Affected.Count == 1)
                    throw new IOException("Synthetic lost finish acknowledgement.");
            }
            return new(result);
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, DbDataReader result, CancellationToken ct = default)
        {
            // The fixture also reads the row by action id. Only the store's
            // existence check can confirm the exact finish after a zero update.
            if (Matches(command) && command.CommandText.Contains("EXISTS", StringComparison.Ordinal))
                Readbacks.Enqueue(Ids(command));
            return new(result);
        }
    }
}
