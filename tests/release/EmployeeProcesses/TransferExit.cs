using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Broker = Korat.Auth.Tests.NatsRecipientIntegrationTests;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private sealed record TransferExitCase(string Stage, RemovalScope Removal, string Reason, string Receipt);

    private static readonly TransferExitCase[] TransferLossCases =
    [
        new("claimed", RemovalScope.OwnerRevocation, "owner_revoked",
            "owner-revoked-first-unfinished-next-unclaimed-peer-and-fresh-replied"),
        new("claimed-withdraw", RemovalScope.EmployeeWithdrawal, "withdrawn",
            "withdrawn-first-unfinished-next-unclaimed-peer-and-fresh-replied")
    ];

    private static bool IsTransferExit(string stage) => TransferLossCases.Any(sample => sample.Stage == stage);

    private static Task CheckTransferExitAsync(TransferExitCase sample) =>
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
            await using var db = Database(reader);
            await using var routes = ReceiverExitRoutes(old.ReceiverDatabases);
            var output = new Broker.RecordingWriter();
            var peerReply = await OpenNeighborAsync(routes, accounts.Peer.Opening, output, ct);
            var plan = new ReceiverNeighborPlan(db.Database.GetDbConnection().Database, clock.Now,
                old.Pin, old.Consumer.Value);
            Signal($"{stage}.plan", JsonSerializer.Serialize(plan));
            var session = SessionId.New();
            TransferPair? pair = null;
            TransferTimes? live = null;

            async Task BeforeExitAsync(Task exit)
            {
                var handle = await AwaitSignalAsync($"{stage}.handle", 45, exit);
                Assert.True(await old.BackendAsync(handle, session, ct));
                var request = ReceiverRequest(old, handle, session);
                request.Status = SessionStatus.Active;
                var store = new EfMetadataRepository(old.ReceiverDatabases, old.Authority, new MemberHttpCoverage(true));
                Assert.Equal(SessionAdmissionKind.Member, await store.CreateSessionAsync(request, ct));
                Signal($"{stage}.session", session.Value);
                pair = JsonSerializer.Deserialize<TransferPair>(await AwaitSignalAsync($"{stage}.attempts", 45, exit))!;
                Assert.Equal((handle, session.Value), (pair.First.Target.Handle, pair.First.SessionId));
                live = await ReadTransferTimesAsync(db, pair, ct);

                await accounts.Revoke();
                Assert.False(await accounts.Member.Principal.CanDeliverAsync(ct));
                // Even an ended backend and closed index do not mean the receiver returned.
                Assert.Equal(SessionStatus.Closed,
                    (await store.EndSessionAsync(session, request, SessionCloseReason.Revoked, ct))?.Status);
                await peerReply(0x51);
                Signal($"{stage}.close", "revoked");
            }

            async Task<DateTimeOffset> ReadAsync(ReceiverExitReady ready, KoratDbContext snapshot,
                bool resumed, CancellationToken token)
            {
                Assert.NotNull(pair);
                Assert.NotNull(live);
                Assert.Equal((plan.Database, accounts.Organization, old.Pin.ActivationId),
                    (ready.Database, ready.Organization, ready.Activation));
                Assert.Equal(pair.First.Target, new MemberTransferTarget(ready.Handle, ready.Receiver));
                var (started, _) = await ReadReceiverExitAsync(ready, snapshot, stage, resumed, token);
                Assert.Equal(sample.Reason, await snapshot.Set<MemberActivation>()
                    .Where(a => a.Id == ready.Activation).Select(a => a.RevocationReason).SingleAsync(token));
                var backend = await snapshot.Set<MemberBackendIntent>().AsNoTracking()
                    .SingleAsync(b => b.Handle == ready.Handle, token);
                Assert.Equal(session.Value, backend.SessionId);
                var receipt = await snapshot.Set<MemberSessionReceipt>().AsNoTracking()
                    .SingleAsync(s => s.SessionId == session.Value, token);
                Assert.True(receipt.Sealed);
                Assert.Equal(0, receipt.HttpExecutionCount);
                Assert.Equal(live, await ReadTransferTimesAsync(snapshot, pair, token));
                return started;
            }

            var (ready, started) = await CheckProcessExitAsync<ReceiverExitReady, DateTimeOffset>(
                ReceiverReadyFile(stage), ["receiver-exit", stage],
                (item, snapshot, _, token) => ReadAsync(item, snapshot, false, token), prepare: BeforeExitAsync);
            Assert.NotNull(pair);
            var transfers = new MemberTransferStore(old.Databases);
            Assert.False(await transfers.ClaimAsync(pair.First, ct));
            await peerReply(0x52);
            var fresh = await accounts.Reapprove();
            var freshOutput = new Broker.RecordingWriter();
            var freshReply = await OpenNeighborAsync(routes, fresh.Opening, freshOutput, ct);
            await freshReply(0x61);
            await CheckReceiverResumeAsync(ready, stage);
            Assert.False(await transfers.ClaimAsync(pair.First, ct));
            Assert.Null(await transfers.ReserveAsync(SpaceMcpConsumerIdentity.SyntheticConnectionId(ready.Handle),
                session.Value, ct));
            await peerReply(0x53);
            await freshReply(0x62);
            Assert.False(freshOutput.HasPendingMessages);
            await accounts.CheckReapproved();
            Assert.True(await fresh.Principal.CanDeliverAsync(ct));
            Assert.False(output.HasPendingMessages);
            Assert.True(await accounts.Peer.Principal.CanDeliverAsync(ct));
            Assert.False(await accounts.Member.Principal.CanDeliverAsync(ct));
            Assert.Equal(started, await ReadExitSnapshotAsync(ready,
                (item, snapshot, _, token) => ReadAsync(item, snapshot, true, token)));
            Signal($"transfer-exit.{stage}", sample.Receipt);
        }, memberHttpCoverage: true);

    private sealed record TransferTimes(DateTimeOffset First, DateTimeOffset Claimed, DateTimeOffset Next);

    private static async Task<TransferTimes> ReadTransferTimesAsync(KoratDbContext db, TransferPair pair, CancellationToken ct)
    {
        var target = pair.First.Target;
        Assert.Equal(target, pair.Next.Target);
        Assert.Equal(pair.First.SessionId, pair.Next.SessionId);
        Assert.NotEqual(pair.First.AttemptId, pair.Next.AttemptId);
        var coverage = await db.Set<MemberTransferCoverage>().AsNoTracking()
            .SingleAsync(c => c.Handle == target.Handle, ct);
        Assert.Equal(target.ReceiverId, coverage.ReceiverId);
        Assert.Equal(2, coverage.AttemptCount);
        var rows = await db.Set<MemberTransferAttempt>().AsNoTracking().ToDictionaryAsync(a => a.AttemptId, ct);
        Assert.Equal(2, rows.Count);
        Assert.All(rows.Values, row =>
        {
            Assert.Equal((target.Handle, target.ReceiverId, pair.First.SessionId),
                (row.Handle, row.ReceiverId, row.SessionId));
            Assert.Null(row.ActionId);
            Assert.Null(row.FinishedAt);
            Assert.False(row.Withheld);
        });
        var first = rows[pair.First.AttemptId];
        var next = rows[pair.Next.AttemptId];
        Assert.NotNull(first.ClaimedAt);
        Assert.Null(next.ClaimedAt);
        return new(first.ReservedAt, first.ClaimedAt.Value, next.ReservedAt);
    }
}
