using System.Data.Common;
using System.Text.Json;
using Korat.Cloud;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.GrainInterfaces;
using Korat.Mcp;
using Korat.Persistence;
using Korat.Relay.V1;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.Core;
using Broker = Korat.Auth.Tests.NatsRecipientIntegrationTests;
using History = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.TransferHistory;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private sealed record TransferExample(ApprovedOpening Opening, MemberReceiverReservation Reservation,
        RelaySession Session, SessionRoutingTable Sender, SessionRoutingTable Recipient, NatsRelayBackplane Network,
        Broker.RecordingWriter Output, GatewayToNodeMessage End, CancellationToken Token,
        SessionRoutingTable.AgentStreamRegistration Route) : IAsyncDisposable
    {
        internal ConnectionId Address => Session.AgentConnectionId;
        internal GatewayToNodeMessage Frame => TransferFrame(Session.Id, 0x2a);

        internal async Task<MemberTransferAttempt> OnlyAttemptAsync()
        {
            await using var db = await Opening.Databases.CreateDbContextAsync(Token);
            return await db.Set<MemberTransferAttempt>().AsNoTracking().SingleAsync(Token);
        }

        internal async Task EndQueueAsync(params GatewayToNodeMessage[] replies)
        {
            Assert.True(await Sender.SendToConnectionAsync(Address, End, Token));
            Assert.Equal(replies.Append(End), await Output.ReadThroughAsync(End, Token));
        }

        public async ValueTask DisposeAsync()
        {
            Route.Close();
            await Route.Cleanup.WaitAsync(Token);
            Assert.False(Output.HasPendingMessages);
        }
    }

    private static Task WithTransferExampleAsync(Func<TransferExample, Task> run, IInterceptor? interceptor = null) =>
        Broker.WithBrokerAsync(url => WithApprovedOpeningAsync(
            opening => WithTransferExampleAsync(url, opening, run), interceptor));

    private static async Task WithTransferExampleAsync(string url, ApprovedOpening opening,
        Func<TransferExample, Task> run, Task? hold = null, Action<ConnectionId, SessionId>? dispatched = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var opts = NatsUrl.ToOpts(url, "transfer-source") with { RetryOnInitialConnect = false, MaxReconnectRetry = 0 };
        await using var publish = new NatsConnection(opts);
        await using var receive = new NatsConnection(opts with { Name = "transfer-subscriber" });
        var network = new NatsRelayBackplane(publish, NullLogger<NatsRelayBackplane>.Instance);
        var inspector = new McpToolCallInspector(new NotificationsNoopSink(), NullLogger<McpToolCallInspector>.Instance);
        var proxy = InvalidationFake<IHttpMcpProxyGrain>((method, args) =>
        {
            if (method.Name != nameof(IHttpMcpProxyGrain.DispatchFrameAsync))
                throw new NotSupportedException(method.Name);
            dispatched?.Invoke((ConnectionId)args![1]!, (SessionId)args[2]!);
            throw new IOException("Synthetic application dispatch failure");
        });
        await using var sender = new SessionRoutingTable(network, null!, inspector,
            _ => throw new NotSupportedException(), _ => proxy, NullLogger<SessionRoutingTable>.Instance,
            new MemberTransferStore(opening.ReceiverDatabases));
        await using var recipient = Broker.NewTable(receive, new MemberTransferStore(opening.ReceiverDatabases));
        await using var original = await RegisterTransferAsync(opening, sender, recipient, network, ct, hold);
        await run(original);
    }

    private static async Task<TransferExample> RegisterTransferAsync(ApprovedOpening opening,
        SessionRoutingTable sender, SessionRoutingTable recipient, NatsRelayBackplane network,
        CancellationToken ct, Task? hold = null)
    {
        var handle = MintIntentHandle();
        var address = SpaceMcpConsumerIdentity.SyntheticConnectionId(handle);
        var id = SessionId.New();
        var reservation = await ReserveReceiverAsync(opening, handle, ct);
        Assert.True(await reservation.StartAsync(ct));
        var output = new Broker.RecordingWriter();
        var route = recipient.BeginMemberStreamRegistration(address,
            hold is null ? output : new PausedFrameWriter(output, hold, ct), ct, reservation);
        try
        {
            await route.Registered.WaitAsync(ct);
            Assert.True(await opening.BackendAsync(handle, id, ct));
            var session = await ReceiveAsync(Receiver(opening, id), ReceiverRequest(opening, handle, id));
            Assert.True(route.TryBindBackend(id.Value));
            var end = new GatewayToNodeMessage
            {
                CloseSession = new CloseSession { SessionId = id.Value, Reason = "observed-end" }
            };
            return new(opening, reservation, session, sender, recipient, network, output, end, ct, route);
        }
        catch
        {
            route.Close();
            await route.Cleanup.WaitAsync(ct);
            throw;
        }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TransferDeliveryRefusalBeforePublishNeverClaimsToBeAReceiver(bool cancel) =>
        WithTransferExampleAsync(async e =>
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(e.Token);
            MemberTransferAttempt? observed = null;
            async Task<bool> Decline(CancellationToken token)
            {
                observed = await e.OnlyAttemptAsync();
                if (cancel) stop.Cancel();
                return false;
            }
            var send = e.Sender.PushHttpCloudResponseAsync(e.Session.Id, e.Address,
                e.Frame.Frame.Ciphertext.ToByteArray(), stop.Token, Decline);
            if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
            else Assert.False(await send);

            Assert.NotNull(observed);
            Assert.Null(observed.ClaimedAt);
            Assert.Null(observed.FinishedAt);
            var withheld = await e.OnlyAttemptAsync();
            Assert.Equal(observed.AttemptId, withheld.AttemptId);
            Assert.Null(withheld.ClaimedAt);
            Assert.NotNull(withheld.FinishedAt);
            Assert.True(withheld.Withheld);
            var store = new MemberTransferStore(e.Opening.Databases);
            var target = Assert.IsType<MemberTransferTarget>(e.Reservation.TransferTarget);
            var attempt = new MemberTransfer(withheld.AttemptId, target, e.Session.Id.Value);
            Assert.True(await store.FinishAsync(attempt, MemberTransferOutcome.NotPublished, e.Token));
            Assert.False(await store.FinishAsync(attempt, MemberTransferOutcome.Withheld, e.Token));
            Assert.False(await store.FinishAsync(attempt, MemberTransferOutcome.Returned, e.Token));
            Assert.True(await e.Network.PublishTransferAsync(e.Address, e.Frame, withheld.AttemptId, e.Token));
            await e.EndQueueAsync();
            await e.Opening.Withdraw();
            var page = await SealOpeningEvidenceAsync(e.Opening, ct: e.Token);
            Assert.Equal(History.AllSettled, Assert.Single(page.Items).Transfers);
        });

    private static async Task DispatchToFailedWorkerAsync(TransferExample e)
    {
        var s = e.Session;
        e.Sender.OpenSession(s.Id, s.ClientNodeId, s.PublisherNodeId, s.McpServerId, s.SpaceId, e.Address,
            isHttpCloud: true);
        var request = e.Frame.Frame;
        request.Direction = "client_to_server";
        // The catalog uses ordinary dispatch. A tool call with its own permission stamp
        // has a separate failure path that does not generate this error.
        request.Ciphertext = Google.Protobuf.ByteString.CopyFromUtf8(JsonRpcMessage.Request(41, "tools/list") + "\n");
        await e.Sender.ForwardFrameWithOutcomeAsync(s.ClientNodeId, request, e.Token, memberAuthorized: true);
    }

    private static async Task ReceiveWorkerErrorAsync(TransferExample e) =>
        AssertWorkerError(e, await e.Output.ReadAsync(e.Token));

    private static void AssertWorkerError(TransferExample e, GatewayToNodeMessage error)
    {
        Assert.Equal(e.Session.Id.Value, error.Frame.SessionId);
        Assert.Equal("server_to_client", error.Frame.Direction);
        var line = error.Frame.Ciphertext.ToStringUtf8();
        Assert.EndsWith("\n", line);
        using var body = JsonDocument.Parse(line);
        Assert.Equal("2.0", body.RootElement.GetProperty("jsonrpc").GetString());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("id").ValueKind);
        var detail = body.RootElement.GetProperty("error");
        Assert.Equal(-32000, detail.GetProperty("code").GetInt32());
        Assert.Equal("Internal relay error.", detail.GetProperty("message").GetString());
    }

    [SkippableFact]
    public Task TransferDeliveryTracksAnErrorWhenTheHttpWorkerCannotAcceptARequest() =>
        WithTransferExampleAsync(async e =>
        {
            await DispatchToFailedWorkerAsync(e);
            await ReceiveWorkerErrorAsync(e);
            await e.EndQueueAsync();
            var row = await e.OnlyAttemptAsync();
            Assert.NotNull(row.ClaimedAt);
            Assert.NotNull(row.FinishedAt);
            Assert.False(row.Withheld);
        });

    [SkippableFact]
    public Task TransferDeliveryUsesNoRemoteAttemptForDirectWritesAndRequiresOriginalIdentityAcrossNodes() =>
        WithTransferExampleAsync(async e =>
        {
            Assert.True(await SendTransferAsync(e.Recipient, e.Address, e.Reservation, e.Frame, e.Token));
            Assert.Equal(e.Frame, await e.Output.ReadAsync(e.Token));
            await using var db = await e.Opening.Databases.CreateDbContextAsync(e.Token);
            Assert.Equal(0, await db.Set<MemberTransferCoverage>().Select(x => x.AttemptCount).SingleAsync(e.Token));
            var store = new MemberTransferStore(e.Opening.Databases);
            var other = SpaceMcpConsumerIdentity.SyntheticConnectionId(MintIntentHandle());
            Assert.Null(await store.ReserveAsync(other, e.Session.Id.Value, e.Token));
            Assert.Null(await store.ReserveAsync(e.Address, SessionId.New().Value, e.Token));
            var transfer = Assert.IsType<MemberTransfer>(await store.ReserveAsync(e.Address, e.Session.Id.Value, e.Token));
            Assert.False(await store.ClaimAsync(transfer with { Target = transfer.Target with { ReceiverId = Guid.NewGuid() } }, e.Token));
            Assert.False(await store.ClaimAsync(transfer with { SessionId = SessionId.New().Value }, e.Token));
            // A legacy publication on the very same session is ineligible.
            Assert.True(await e.Sender.SendToConnectionAsync(e.Address, TransferFrame(e.Session.Id, 0x13), e.Token));
            for (var i = 0; i < 2; i++)
                Assert.True(await e.Network.PublishTransferAsync(e.Address, e.Frame, transfer.AttemptId, e.Token));
            await e.EndQueueAsync(e.Frame);
            var row = await e.OnlyAttemptAsync();
            Assert.Equal(transfer.AttemptId, row.AttemptId);
            Assert.NotNull(row.FinishedAt);
            Assert.False(row.Withheld);
            Assert.False(await store.FinishAsync(transfer, MemberTransferOutcome.Withheld, e.Token));
            Assert.False(await store.FinishAsync(transfer, MemberTransferOutcome.NotPublished, e.Token));
            await e.Reservation.CloseIndexAsync(e.Token);
            Assert.Null(await store.ReserveAsync(e.Address, e.Session.Id.Value, e.Token));
        });

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task TransferDeliveryLosingTheReservationOrClaimReplyLeavesUnknownWork(bool reservation)
    {
        var fault = new ResponseFault();
        return WithTransferExampleAsync(async e =>
        {
            fault.Armed = true;
            var submitted = await SendTransferAsync(e.Sender, e.Address, e.Reservation, e.Frame, e.Token);
            Assert.Equal(!reservation, submitted);
            await e.EndQueueAsync();
            Assert.Equal(1, fault.Observed);
            fault.Armed = false;
            var row = await e.OnlyAttemptAsync();
            Assert.Equal(reservation, row.ClaimedAt is null);
            Assert.Null(row.FinishedAt);
            if (!reservation)
            {
                // The receipt of a message with the same ID cannot decide
                // whether a previous caller already started the writer.
                Assert.True(await e.Network.PublishTransferAsync(e.Address, e.Frame, row.AttemptId, e.Token));
                await e.EndQueueAsync();
            }
            await e.Opening.Withdraw();
            var items = (await SealOpeningEvidenceAsync(e.Opening, ct: e.Token)).Items;
            Assert.Equal(History.Pending, Assert.Single(items).Transfers);
        }, reservation ? new TransferCommitFault(fault) : new TransferClaimFault(fault));
    }

    private sealed class TransferCommitFault(ResponseFault fault) : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            fault.Interrupt();
            return Task.CompletedTask;
        }
    }

    private sealed class TransferClaimFault(ResponseFault fault) : DbCommandInterceptor
    {
        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (result == 1 && command.CommandText.StartsWith("UPDATE \"MemberTransferAttempts\" SET \"ClaimedAt\"", StringComparison.Ordinal))
                fault.Interrupt();
            return ValueTask.FromResult(result);
        }
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task TransferDeliveryLosingConfirmationNeverReplaysTheCallback(bool before)
    {
        var fault = new ResponseFault();
        return WithTransferExampleAsync(async e =>
        {
            fault.Armed = true;
            Assert.True(await SendTransferAsync(e.Sender, e.Address, e.Reservation, e.Frame, e.Token));
            var id = (await e.OnlyAttemptAsync()).AttemptId;
            Assert.True(await e.Network.PublishTransferAsync(e.Address, e.Frame, id, e.Token));
            await e.EndQueueAsync(e.Frame);
            fault.Armed = false;
            Assert.Equal(before ? 2 : 1, fault.Observed);
            var row = await e.OnlyAttemptAsync();
            Assert.Equal(id, row.AttemptId);
            Assert.NotNull(row.ClaimedAt);
            Assert.Equal(before, row.FinishedAt is null);
            Assert.False(row.Withheld);
            await e.Opening.Withdraw();
            for (var pass = 0; pass < 2; pass++)
            {
                var page = await SealOpeningEvidenceAsync(e.Opening, ct: e.Token);
                Assert.Equal(before ? History.Pending : History.AllSettled, Assert.Single(page.Items).Transfers);
            }
            await AssertRestartStillPendingAsync(e.Opening);
        }, new TransferConfirmationFault(fault, before));
    }

    private sealed class TransferConfirmationFault(ResponseFault fault, bool before) : DbCommandInterceptor
    {
        private static bool IsFinish(DbCommand command) =>
            command.CommandText.StartsWith("UPDATE \"MemberTransferAttempts\" SET \"FinishedAt\"", StringComparison.Ordinal);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (before && IsFinish(command)) fault.Interrupt();
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (!before && result == 1 && IsFinish(command)) fault.Interrupt();
            return ValueTask.FromResult(result);
        }
    }
}
