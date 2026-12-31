using System.Text.Json.Nodes;
using Google.Protobuf;
using Korat.Cloud;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Mcp;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using NATS.Client.Core;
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
            var (_, ownerSession, ownerPrincipal) = await ApproveRegisteredRunbookOwnerAsync(
                writer, reader, client, owner, fixedUrl: false);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var dispatches = new List<(ConnectionId, SessionId)>();
            await WithTransferExampleAsync(url, accounts.Member.Opening, async old =>
            {
                try
                {
                    await using var link = new NatsConnection(NatsUrl.ToOpts(url, "owner-guides") with
                        { RetryOnInitialConnect = false, MaxReconnectRetry = 0 });
                    await using var routes = Broker.NewTable(link);
                    var write = await OpenOwnerWriterAsync(old.Opening, ownerPrincipal, old.Sender, routes, old.Token);
                    await link.PingAsync(old.Token);
                    var delivered = new List<(int Id, bool OriginalAccess, bool Released)>();
                    async Task OwnerGuideAsync(int requestId)
                    {
                        // Observe the state at the read itself. A delayed second
                        // read could otherwise see the same three IDs in order.
                        var access = await accounts.Member.Principal.CanDeliverAsync(old.Token);
                        var released = release.Task.IsCompleted;
                        var bytes = await write(TransferGuideBytes(requestId));
                        Assert.Equal(released, release.Task.IsCompleted);
                        var response = JsonNode.Parse(bytes.Span)!;
                        AssertRunbookResult(response["result"]);
                        delivered.Add((response["id"]!.GetValue<int>(), access, released));
                    }

                    await OwnerGuideAsync(71);
                    await CheckQueuedErrorAsync(old, accounts, release, dispatches, () => OwnerGuideAsync(72));
                    await AssertAdmissionOwnerAsync(reader, owner, ownerSession.Access!);
                    await OwnerGuideAsync(73);
                    Assert.Equal(new[] { (71, true, false), (72, false, false), (73, false, true) }, delivered);
                }
                finally { release.TrySetResult(); }
            }, release.Task, (address, session) => dispatches.Add((address, session)));
        }));

    private static async Task CheckQueuedErrorAsync(TransferExample old, QueuedRemovalAccounts accounts,
        TaskCompletionSource release, List<(ConnectionId, SessionId)> dispatches, Func<Task> readOwner)
    {
        var ct = old.Token;
        await using var peer = await RegisterTransferAsync(accounts.Peer.Opening,
            old.Sender, old.Recipient, old.Network, ct);
        await ReceiveTransferGuideAsync(peer, 39);

        // The first write has entered the application. Its callback still holds the NATS reader.
        await ReceiveTransferGuideAsync(old, 40);
        var first = Assert.Single(await TransferAttemptsAsync(old));
        Assert.NotNull(first.ClaimedAt);
        Assert.Null(first.FinishedAt);

        var delayed = await ReadSourceGuideAsync(old, "before-removal");
        var (errorId, guideId) = await QueueErrorAndGuideAsync(old, delayed);
        Assert.NotEqual(errorId, guideId);
        Assert.Equal((old.Address, old.Session.Id), Assert.Single(dispatches));
        await AssertHeldAsync();
        await accounts.Revoke();
        Assert.True(await old.Reservation.IsIndexedAsync(ct));
        Assert.True(old.Route.IsActive);

        // The original callback still owns the writer. Neither queued attempt
        // can have been claimed, even after a new approval for the same employee.
        async Task AssertHeldAsync()
        {
            Assert.False(release.Task.IsCompleted);
            var current = await TransferAttemptsAsync(old);
            Assert.Equal(3, current.Length);
            Assert.All(current, item => Assert.Null(item.FinishedAt));
            Assert.Equal(first.ClaimedAt, Assert.Single(current, a => a.AttemptId == first.AttemptId).ClaimedAt);
            Assert.Null(Assert.Single(current, a => a.AttemptId == errorId).ClaimedAt);
            Assert.Null(Assert.Single(current, a => a.AttemptId == guideId).ClaimedAt);
        }

        await AssertHeldAsync();
        await readOwner();
        await AssertHeldAsync();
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
        var renewed = await ReadSourceGuideAsync(fresh, "after-approval");
        Assert.NotEqual(delayed.Frame.Ciphertext, renewed.Frame.Ciphertext);
        Assert.True(await SendTransferAsync(fresh.Sender, fresh.Address, fresh.Reservation, renewed, ct));
        Assert.Equal(renewed, await fresh.Output.ReadAsync(ct));
        Assert.True(old.Route.IsActive);
        await AssertHeldAsync();
        release.SetResult();
        Assert.Equal(new[] { old.End }, await old.Output.ReadThroughAsync(old.End, ct));
        await ReceiveTransferGuideAsync(peer, 43);
        await fresh.EndQueueAsync();
        await peer.EndQueueAsync();

        var completed = await TransferAttemptsAsync(old);
        Assert.Equal(3, completed.Length);
        var admitted = Assert.Single(completed, a => a.AttemptId == first.AttemptId);
        Assert.Equal(first.ClaimedAt, admitted.ClaimedAt);
        AssertSettled(admitted, withheld: false);
        AssertSettled(Assert.Single(completed, a => a.AttemptId == errorId), withheld: true);
        AssertSettled(Assert.Single(completed, a => a.AttemptId == guideId), withheld: true);
        var replacementRows = await TransferAttemptsAsync(fresh);
        Assert.Equal(2, replacementRows.Length);
        Assert.All(replacementRows, row => AssertSettled(row, withheld: false));
        var peerRows = await TransferAttemptsAsync(peer);
        Assert.Equal(3, peerRows.Length);
        Assert.All(peerRows, row => AssertSettled(row, withheld: false));
        // Finishing the old callback must not disturb the replacement approval or the peer.
        await accounts.CheckReapproved();

        static void AssertSettled(MemberTransferAttempt attempt, bool withheld)
        {
            Assert.Null(attempt.ActionId);
            Assert.NotNull(attempt.ClaimedAt);
            Assert.NotNull(attempt.FinishedAt);
            Assert.Equal(withheld, attempt.Withheld);
        }
    }

    private static ByteString TransferGuideBytes(int requestId) =>
        ByteString.CopyFromUtf8(JsonRpcMessage.Result(requestId, RunbookResult) + "\n");

    private static async Task ReceiveTransferGuideAsync(TransferExample e, int requestId)
    {
        var reply = e.Frame;
        reply.Frame.Ciphertext = TransferGuideBytes(requestId);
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
