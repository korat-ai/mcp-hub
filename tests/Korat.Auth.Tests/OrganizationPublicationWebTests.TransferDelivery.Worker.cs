using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Korat.Cloud;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Korat.Relay.V1;
using NATS.Client.Core;
using Broker = Korat.Auth.Tests.NatsRecipientIntegrationTests;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [SkippableFact]
    public Task TransferDeliveryWorkerKeepsTheOriginalRunbookWithItsReceiver() =>
        Broker.WithBrokerAsync(url => WithApprovedOpeningAsync(async opening =>
        {
            var opts = NatsUrl.ToOpts(url, "worker-transfer-source") with
            {
                RetryOnInitialConnect = false,
                MaxReconnectRetry = 0
            };
            await using var publisher = new NatsConnection(opts);
            await using var receiver = new NatsConnection(opts with { Name = "worker-transfer-recipient" });
            await using var tap = new NatsConnection(opts with { Name = "worker-transfer-observer" });
            await using var recipient = Broker.NewTable(receiver, new MemberTransferStore(opening.ReceiverDatabases));
            await using var network = new ActionTransferNetwork(publisher, receiver, tap, recipient, opening.Databases);
            var receipts = new ConcurrentQueue<string>();
            var requests = new ConcurrentQueue<(string Method, int? Id)>();

            // Only one read is in flight at the source. Observe the published reply
            // before the next request can replace the transport's test result.
            NotificationsHttpTransport? source = null;
            using var transport = source = new NotificationsHttpTransport(inspect: (_, body) =>
            {
                Assert.NotNull(body);
                var method = body["method"]!.GetValue<string>();
                requests.Enqueue((method, body["id"]?.GetValue<int>()));
                if (method != "tools/call") return;
                Assert.True(SyntheticRunbooks.Matches(body["params"]));
                var receipt = Guid.NewGuid().ToString("N");
                var result = JsonNode.Parse(RunbookResult)!;
                result["_meta"] = new JsonObject { ["sourceReceipt"] = receipt };
                source!.OverrideCallResult = result.ToJsonString();
                receipts.Enqueue(receipt);
            });

            await WithNotificationProxyAsync(opening, opening.Authority, transport, TimeProvider.System, async probe =>
            {
                await CheckWorkerTransferAsync(opening, probe, network, receipts);
                (string Method, int? Id)[] reads =
                    [("initialize", 1), ("notifications/initialized", null), ("tools/list", 43), ("tools/call", 44)];
                Assert.Equal([.. reads, .. reads, ("tools/call", 45)], requests.ToArray());
                probe.AssertEmpty();
            }, scenarioTimeout: TimeSpan.FromSeconds(45), network: network);
        }));

    private static async Task CheckWorkerTransferAsync(ApprovedOpening opening, NotificationProbe probe,
        ActionTransferNetwork network, ConcurrentQueue<string> receipts)
    {
        var ct = probe.Token;
        var release = NewStopSignal();
        var seen = new HashSet<string>();
        var wire = Channel.CreateUnbounded<(ConnectionId Address, GatewayToNodeMessage Message, Guid? Attempt)>();
        Task<IAsyncDisposable> Observe(TransferExample target) =>
            network.Observer.SubscribeTransferAsync(target.Address,
                (message, attempt, token) => wire.Writer.WriteAsync((target.Address, message, attempt), token).AsTask(), ct);

        // Supply only the inbound request. The worker must choose the output connection.
        async Task<Guid> RequestAsync(TransferExample target, int id, bool delivered = true)
        {
            if (id == 43) probe.ListTools(target.Session, id);
            else probe.ReadRunbook(target.Session, id);
            var (address, message, attempt) = await wire.Reader.ReadAsync(ct);
            Assert.Equal(target.Address, address);
            Assert.NotNull(attempt);
            if (delivered) Assert.Equal(message, await target.Output.ReadAsync(ct));
            var frame = Assert.IsType<RelayFrame>(message.Frame);
            Assert.Equal(target.Session.Id.Value, frame.SessionId);
            Assert.Equal("server_to_client", frame.Direction);
            var json = JsonNode.Parse(frame.Ciphertext.ToByteArray())!;
            Assert.Equal("2.0", json["jsonrpc"]!.GetValue<string>());
            Assert.Equal(id, json["id"]!.GetValue<int>());
            Assert.Null(json["error"]);
            var result = json["result"];
            if (id == 43) AssertRunbookToolList(result, qualified: false);
            else
            {
                AssertRunbookResult(result);
                Assert.True(receipts.TryDequeue(out var receipt));
                Assert.True(seen.Add(receipt));
                Assert.Equal(receipt, result!["_meta"]!["sourceReceipt"]!.GetValue<string>());
            }
            return attempt.Value;
        }

        async Task CloseMarkerAsync(TransferExample target)
        {
            Assert.True(await target.Sender.SendToConnectionAsync(target.Address, target.End, ct));
            var (address, message, attempt) = await wire.Reader.ReadAsync(ct);
            Assert.Equal(target.Address, address);
            Assert.Equal(target.End, message);
            Assert.Null(attempt);
        }

        await using var old = await RegisterTransferAsync(opening, probe.WorkerRoutes, network.Recipient,
            network.Publisher, ct, release.Task);
        try
        {
            await using var originalInbox = await Observe(old);
            // The admitted list callback holds up the reader. The successful reply has
            // already reached the broker when access changes, but has no receiver claim.
            var list = await RequestAsync(old, 43);
            var first = Assert.Single(await TransferAttemptsAsync(old));
            Assert.Equal(list, first.AttemptId);
            Assert.NotNull(first.ClaimedAt);
            Assert.Null(first.FinishedAt);
            var pending = await RequestAsync(old, 44, delivered: false);
            Assert.NotEqual(list, pending);
            await CloseMarkerAsync(old);

            async Task AssertHeldAsync()
            {
                Assert.False(release.Task.IsCompleted);
                Assert.True(old.Route.IsActive);
                Assert.False(old.Output.HasPendingMessages);
                var attempts = await TransferAttemptsAsync(old);
                Assert.Equal(2, attempts.Length);
                Assert.All(attempts, row => Assert.Null(row.FinishedAt));
                Assert.Equal(first.ClaimedAt, Assert.Single(attempts, row => row.AttemptId == list).ClaimedAt);
                Assert.Null(Assert.Single(attempts, row => row.AttemptId == pending).ClaimedAt);
            }

            await AssertHeldAsync();
            await opening.Withdraw().WaitAsync(ct);
            await AssertHeldAsync();
            Assert.True(await old.Reservation.IsIndexedAsync(ct));
            var replacement = await opening.Reapprove().WaitAsync(ct);
            Assert.Equal(opening.Consumer, replacement.Consumer);
            Assert.NotEqual(opening.Pin.ActivationId, replacement.Pin.ActivationId);
            await using var fresh = await RegisterTransferAsync(replacement, probe.WorkerRoutes, network.Recipient,
                network.Publisher, ct);
            await using var freshInbox = await Observe(fresh);
            Assert.NotEqual(old.Address, fresh.Address);
            Assert.NotEqual(old.Session.Id, fresh.Session.Id);
            Assert.NotEqual(old.Reservation.TransferTarget!.ReceiverId, fresh.Reservation.TransferTarget!.ReceiverId);

            // Reuse both RPC IDs on the new approval while the old reader is still busy.
            var newList = await RequestAsync(fresh, 43);
            var newGuide = await RequestAsync(fresh, 44);
            await AssertHeldAsync();
            release.SetResult();
            Assert.Equal(new[] { old.End }, await old.Output.ReadThroughAsync(old.End, ct));

            var later = await RequestAsync(fresh, 45);
            await CloseMarkerAsync(fresh);
            Assert.Equal(new[] { fresh.End }, await fresh.Output.ReadThroughAsync(fresh.End, ct));

            Assert.Empty(receipts);
            Assert.Equal(3, seen.Count);
            Assert.Distinct(new[] { list, pending, newList, newGuide, later });
            var completed = await TransferAttemptsAsync(old);
            Assert.Equal(2, completed.Length);
            AssertSettled(Assert.Single(completed, row => row.AttemptId == list), withheld: false);
            AssertSettled(Assert.Single(completed, row => row.AttemptId == pending), withheld: true);
            var renewed = await TransferAttemptsAsync(fresh);
            Assert.Equal(3, renewed.Length);
            foreach (var id in new[] { newList, newGuide, later })
                AssertSettled(Assert.Single(renewed, row => row.AttemptId == id), withheld: false);
        }
        finally { release.TrySetResult(); }

        static void AssertSettled(MemberTransferAttempt row, bool withheld)
        {
            Assert.NotNull(row.ClaimedAt);
            Assert.NotNull(row.FinishedAt);
            Assert.Equal(withheld, row.Withheld);
            Assert.Null(row.ActionId);
        }
    }
}
