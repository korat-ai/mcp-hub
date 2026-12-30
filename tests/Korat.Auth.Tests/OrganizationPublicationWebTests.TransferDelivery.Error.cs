using System.Text.Json.Nodes;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Mcp;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Broker = Korat.Auth.Tests.NatsRecipientIntegrationTests;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TransferDeliveryWithholdsTheQueuedHttpErrorAcrossReapproval(bool self) =>
        QueuedHttpErrorAsync(self ? RemovalScope.EmployeeWithdrawal : RemovalScope.Assignment);

    [SkippableFact]
    public Task TransferDeliveryWithholdsTheQueuedHttpErrorAfterOwnerRevokesOneApproval() =>
        QueuedHttpErrorAsync(RemovalScope.OwnerRevocation);

    private static Task QueuedHttpErrorAsync(RemovalScope removal) =>
        Broker.WithBrokerAsync(url => WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var client = CreateRenewalClient(reader);
            var accounts = await OpenQueuedRemovalAccountsAsync(writer, reader, client, owner, reviewer,
                employee, colleague, clock, removal);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var dispatches = new List<(ConnectionId, SessionId)>();
            await WithTransferExampleAsync(url, accounts.Member.Opening, async old =>
            {
                try
                {
                    await CheckQueuedErrorAsync(old, accounts, release, dispatches);
                }
                finally { release.TrySetResult(); }
            }, release.Task, (address, session) => dispatches.Add((address, session)));
        }));

    private static async Task CheckQueuedErrorAsync(TransferExample old, QueuedRemovalAccounts accounts,
        TaskCompletionSource release, List<(ConnectionId, SessionId)> dispatches)
    {
        var ct = old.Token;
        await using var peer = await RegisterTransferAsync(accounts.Peer.Opening,
            old.Sender, old.Recipient, old.Network, ct);

        // The first write has entered the application. Its callback still holds the NATS reader.
        await ReceiveTransferGuideAsync(old, 40);
        var first = Assert.Single(await TransferAttemptsAsync(old));
        Assert.NotNull(first.ClaimedAt);
        Assert.Null(first.FinishedAt);

        // The dispatch exception creates a data frame. Queue the close on the same subject
        // before withdrawal, so neither a stalled reader nor a dropped subscription can pass.
        await DispatchToFailedWorkerAsync(old);
        Assert.Equal((old.Address, old.Session.Id), Assert.Single(dispatches));
        Assert.True(await old.Sender.SendToConnectionAsync(old.Address, old.End, ct));
        var pending = await TransferAttemptsAsync(old);
        Assert.Equal(2, pending.Length);
        Assert.All(pending, item => Assert.Null(item.FinishedAt));
        Assert.Equal(first.AttemptId, Assert.Single(pending, a => a.ClaimedAt != null).AttemptId);
        var queued = Assert.Single(pending, a => a.ClaimedAt == null);
        await accounts.Revoke();
        Assert.True(await old.Reservation.IsIndexedAsync(ct));
        Assert.True(old.Route.IsActive);

        await ReceiveTransferGuideAsync(peer, 42);
        var replacement = await accounts.Reapprove();
        await using var fresh = await RegisterTransferAsync(replacement.Opening,
            old.Sender, old.Recipient, old.Network, ct);
        Assert.NotEqual(old.Address, fresh.Address);
        Assert.NotEqual(old.Session.Id, fresh.Session.Id);

        // Same request and dispatch failure under the new approval, before the old reader resumes.
        await DispatchToFailedWorkerAsync(fresh);
        Assert.Equal(new[] { (old.Address, old.Session.Id), (fresh.Address, fresh.Session.Id) }, dispatches);
        await ReceiveWorkerErrorAsync(fresh);
        Assert.True(old.Route.IsActive);
        release.SetResult();
        Assert.Equal(new[] { old.End }, await old.Output.ReadThroughAsync(old.End, ct));
        await fresh.EndQueueAsync();
        await peer.EndQueueAsync();

        var completed = await TransferAttemptsAsync(old);
        Assert.Equal(2, completed.Length);
        AssertSettled(Assert.Single(completed, a => a.AttemptId == first.AttemptId), withheld: false);
        AssertSettled(Assert.Single(completed, a => a.AttemptId == queued.AttemptId), withheld: true);
        AssertSettled(Assert.Single(await TransferAttemptsAsync(fresh)), withheld: false);
        AssertSettled(Assert.Single(await TransferAttemptsAsync(peer)), withheld: false);
        // Finishing the old callback must not disturb the replacement approval or the peer.
        await accounts.CheckReapproved();

        static void AssertSettled(MemberTransferAttempt attempt, bool withheld)
        {
            Assert.NotNull(attempt.ClaimedAt);
            Assert.NotNull(attempt.FinishedAt);
            Assert.Equal(withheld, attempt.Withheld);
        }
    }

    private static async Task ReceiveTransferGuideAsync(TransferExample e, int requestId)
    {
        var reply = e.Frame;
        reply.Frame.Ciphertext = Google.Protobuf.ByteString.CopyFromUtf8(
            JsonRpcMessage.Result(requestId, RunbookResult) + "\n");
        Assert.True(await SendTransferAsync(e.Sender, e.Address, e.Reservation, reply, e.Token));
        var received = await e.Output.ReadAsync(e.Token);
        Assert.Equal(reply, received);
        AssertRunbookResult(JsonNode.Parse(received.Frame.Ciphertext.ToStringUtf8())!["result"]);
    }

    private static async Task<MemberTransferAttempt[]> TransferAttemptsAsync(TransferExample e)
    {
        await using var db = await e.Opening.Databases.CreateDbContextAsync(e.Token);
        var attempts = await db.Set<MemberTransferAttempt>().AsNoTracking()
            .Where(a => a.SessionId == e.Session.Id.Value).ToArrayAsync(e.Token);
        var target = Assert.IsType<MemberTransferTarget>(e.Reservation.TransferTarget);
        Assert.All(attempts, row => Assert.Equal((target.Handle, target.ReceiverId), (row.Handle, row.ReceiverId)));
        return attempts;
    }
}
