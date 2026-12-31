using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Broker = Korat.Auth.Tests.NatsRecipientIntegrationTests;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private sealed record ReceiverNeighborCase(string Stage, RemovalScope Removal, string Reason, string Receipt);

    private static readonly ReceiverNeighborCase[] ReceiverNeighborCases =
    [
        new("neighbors", RemovalScope.OwnerRevocation, "owner_revoked", "fresh-replies-original-pending"),
        new("neighbors-withdraw", RemovalScope.EmployeeWithdrawal, "withdrawn", "withdrawn-fresh-replies-original-pending"),
        new("neighbors-rejoin", RemovalScope.Assignment, "assignment_closed", "assignment-closed-fresh-replies-original-pending")
    ];

    private static ReceiverNeighborCase? NeighborCase(string stage) =>
        ReceiverNeighborCases.SingleOrDefault(sample => sample.Stage == stage);

    private static Task CheckReceiverNeighborsAsync(ReceiverNeighborCase sample) =>
        WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            var stage = sample.Stage;
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var client = CreateRenewalClient(reader);
            var accounts = await OpenQueuedRemovalAccountsAsync(writer, reader, client, owner, reviewer,
                employee, colleague, clock, sample.Removal);
            var old = accounts.Member.Opening;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            var ct = deadline.Token;
            await using var routes = ReceiverExitRoutes(old.ReceiverDatabases);
            var (_, ownerSession, ownerPrincipal) = await ApproveRegisteredRunbookOwnerAsync(
                writer, reader, client, owner, fixedUrl: false);
            var ownerFrames = new List<byte>();
            var ownerReply = await OpenOwnerDeliveryAsync(old, ownerPrincipal, routes, routes, ownerFrames, ct);
            await ownerReply(0x61);

            // Keep the same writer, route and bound session in the supervisor across both child processes.
            async Task<Func<byte, Task>> OpenNeighborAsync(ApprovedOpening opening, Broker.RecordingWriter output)
            {
                var handle = MintIntentHandle();
                var address = SpaceMcpConsumerIdentity.SyntheticConnectionId(handle);
                var receiver = await ReserveReceiverAsync(opening, handle, ct);
                Assert.True(await receiver.StartAsync(ct));
                var route = routes.BeginMemberStreamRegistration(address, output, ct, receiver);
                await route.Registered.WaitAsync(ct);
                var session = SessionId.New();
                Assert.True(await opening.BackendAsync(handle, session, ct));
                await ReceiveAsync(Receiver(opening, session), ReceiverRequest(opening, handle, session));
                Assert.True(route.TryBindBackend(session.Value));
                return async marker =>
                {
                    Assert.True(route.IsActive);
                    Assert.True(await receiver.IsIndexedAsync(ct));
                    var reply = TransferFrame(session, marker);
                    Assert.True(await routes.SendToConnectionAsync(address, reply, ct));
                    Assert.Equal(reply, await output.ReadAsync(ct));
                };
            }

            await using var db = Database(reader);
            // A second app shares the employee and publication, but keeps its original
            // approval, receiver, writer and bound backend throughout a targeted revocation.
            using var otherClient = CreateRenewalClient(reader);
            var otherOutput = new Broker.RecordingWriter();
            Func<byte, Task>? otherReply = null;
            if (accounts.ApproveSibling is { } approve)
            {
                var sibling = await approve(otherClient);
                var app = sibling.Opening;
                Assert.Equal(accounts.Member.PublicationId, sibling.PublicationId);
                Assert.Equal((old.Pin.AccountId, old.Pin.SpaceId, old.Pin.ServerId),
                    (app.Pin.AccountId, app.Pin.SpaceId, app.Pin.ServerId));
                Assert.NotEqual(old.Pin.ClientId, app.Pin.ClientId);
                Assert.NotEqual(old.Pin.ApplicationId, app.Pin.ApplicationId);
                Assert.NotEqual(old.Consumer, app.Consumer);
                Assert.NotEqual(old.Pin.GrantId, app.Pin.GrantId);
                Assert.NotEqual(old.Pin.ActivationId, app.Pin.ActivationId);
                var send = await OpenNeighborAsync(app, otherOutput);
                otherReply = async marker =>
                {
                    Assert.True(await sibling.Principal.CanDeliverAsync(ct));
                    await send(marker);
                    Assert.False(otherOutput.HasPendingMessages);
                };
                await otherReply(0x41);
            }
            var plan = new ReceiverNeighborPlan(db.Database.GetDbConnection().Database, clock.Now,
                old.Pin, old.Consumer.Value);
            Signal($"{stage}.plan", JsonSerializer.Serialize(plan));
            var peerOutput = new Broker.RecordingWriter();
            var freshOutput = new Broker.RecordingWriter();
            var peerReply = await OpenNeighborAsync(accounts.Peer.Opening, peerOutput);
            Func<byte, Task>? freshReply = null;
            RegisteredRunbookApproval? fresh = null;
            async Task BeforeExitAsync(Task exit)
            {
                Assert.Equal("active", await AwaitSignalAsync($"{stage}.registered", 45, exit));
                await accounts.Revoke();
                if (otherReply is not null) await otherReply(0x42);
                fresh = await accounts.Reapprove();
                freshReply = await OpenNeighborAsync(fresh.Opening, freshOutput);
                await peerReply(0x21);
                await ownerReply(0x62);
                await freshReply(0x31);
                Assert.False(peerOutput.HasPendingMessages);
                Assert.False(freshOutput.HasPendingMessages);
                Signal($"{stage}.close", "revoked");
            }

            var (ready, original) = await CheckProcessExitAsync<ReceiverExitReady, (DateTimeOffset, DateTimeOffset?)>(
                ReceiverReadyFile(stage), ["receiver-exit", stage],
                (item, snapshot, _, token) => ReadReceiverExitAsync(item, snapshot, stage, resumed: false, token), prepare: BeforeExitAsync);
            Assert.Equal((plan.Database, accounts.Organization, old.Pin.ActivationId),
                (ready.Database, ready.Organization, ready.Activation));
            Assert.NotNull(fresh);
            Assert.NotNull(freshReply);
            if (otherReply is not null) await otherReply(0x43);

            await ownerReply(0x63);

            // An actual receipt from another opening of the new approval must not settle the lost one.
            var other = MintIntentHandle();
            var replacement = await ReserveReceiverAsync(fresh.Opening, other, ct);
            Assert.True(await replacement.StartAsync(ct));
            var stopped = routes.BeginMemberStreamRegistration(SpaceMcpConsumerIdentity.SyntheticConnectionId(other),
                new Broker.RecordingWriter(), ct, replacement);
            await stopped.Registered.WaitAsync(ct);
            await replacement.CloseIndexAsync(ct);
            stopped.Close();
            await stopped.Cleanup.WaitAsync(ct);
            var target = Assert.IsType<MemberTransferTarget>(replacement.TransferTarget);
            Assert.NotEqual(ready.Receiver, target.ReceiverId);
            Assert.Equal(fresh.Opening.Pin.ActivationId, await db.Set<MemberHandleIntent>()
                .Where(h => h.Handle == other).Select(h => h.ActivationId).SingleAsync(ct));
            var receipt = await db.Set<MemberReceiverStop>().AsNoTracking()
                .SingleAsync(s => s.Handle == other && s.ReceiverId == target.ReceiverId, ct);
            Assert.NotNull(receipt.DrainedAt);

            await CheckReceiverResumeAsync(ready, stage);
            if (otherReply is not null) await otherReply(0x44);
            await freshReply(0x32);
            await peerReply(0x22);
            Assert.False(peerOutput.HasPendingMessages);
            Assert.False(freshOutput.HasPendingMessages);
            await accounts.CheckReapproved();
            await AssertAdmissionOwnerAsync(reader, owner, ownerSession.Access!);
            await ownerReply(0x64);
            Assert.True(await fresh.Principal.CanDeliverAsync(ct));
            Assert.False(await accounts.Member.Principal.CanDeliverAsync(ct));
            Assert.Equal(new byte[] { 0x61, 0x62, 0x63, 0x64 }, ownerFrames);
            Signal($"owner-replies.{stage}", $"{stage}:{Convert.ToHexString(ownerFrames.ToArray())}");
            var after = await ReadExitSnapshotAsync(ready, (item, snapshot, _, token) =>
                ReadReceiverExitAsync(item, snapshot, stage, resumed: true, token));
            Assert.Equal(original, after);
            if (otherReply is not null)
                Signal("receiver-exit.sibling", "same-app-session-original-pending");
        });
}
