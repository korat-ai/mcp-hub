using System.Text.Json.Nodes;
using System.Threading.Channels;
using Google.Protobuf;
using Korat.Cloud.Mcp.Http;
using Korat.Relay.V1;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    // Read directly from the in-memory HTTP handler. The fixture supplies the
    // source receipt and chooses the destination after the read. Both calls
    // use the same JSON-RPC id and portable document.
    private static async Task<GatewayToNodeMessage> ReadSourceGuideAsync(TransferExample target, string receipt)
    {
        var ct = target.Token;
        var result = JsonNode.Parse(RunbookResult)!;
        result["_meta"] = new JsonObject { ["sourceReceipt"] = receipt };
        using var source = new NotificationsHttpTransport { OverrideCallResult = result.ToJsonString() };
        using var client = new HttpMcpClient(source.CreateClient("runbooks"), "https://runbooks.invalid/mcp");
        var initialized = await client.InitializeWithOwnRequestAsync(null, 16384, ct);
        Assert.False(initialized.HasError);
        await client.SendNotificationAsync(HttpMcpMessage.Parse(
            """{"jsonrpc":"2.0","method":"notifications/initialized"}"""), null, ct);
        var list = await client.SendAsync(HttpMcpMessage.Request(2, "tools/list"), null, 16384, ct);
        AssertRunbookToolList(list.Root["result"], qualified: false);
        var request = HttpMcpMessage.Parse(RunbookCall(44, qualified: false));
        var response = await client.SendAsync(request, null, 16384, ct);
        Assert.True(response.Answers(request));
        Assert.Equal(44, response.Id!.GetValue<int>());
        AssertRunbookResult(response.Root["result"]);
        Assert.Equal(receipt, response.Root["result"]!["_meta"]!["sourceReceipt"]!.GetValue<string>());
        Assert.Equal(new[] { "initialize:1", "notifications/initialized", "tools/list", "tools/call" },
            source.Sent.ToArray());

        var reply = target.Frame;
        reply.Frame.Ciphertext = ByteString.CopyFromUtf8(response.ToString() + "\n");
        return reply;
    }

    private static async Task<(Guid Error, Guid Guide)> QueueErrorAndGuideAsync(
        TransferExample old, GatewayToNodeMessage delayed)
    {
        var ct = old.Token;
        // Observe the envelope on the original subject. The database stores no
        // payload, so row order and timestamps alone cannot identify this read.
        var wire = Channel.CreateUnbounded<(GatewayToNodeMessage Message, Guid? Attempt)>();
        await using var tap = await old.Network.SubscribeTransferAsync(old.Address,
            (message, id, token) => wire.Writer.WriteAsync((message, id), token).AsTask(), ct);
        await DispatchToFailedWorkerAsync(old);
        Assert.True(await SendTransferAsync(old.Sender, old.Address, old.Reservation, delayed, ct));
        Assert.True(await old.Sender.SendToConnectionAsync(old.Address, old.End, ct));

        var error = await wire.Reader.ReadAsync(ct);
        AssertWorkerError(old, error.Message);
        var guide = await wire.Reader.ReadAsync(ct);
        Assert.Equal(delayed, guide.Message);
        var end = await wire.Reader.ReadAsync(ct);
        Assert.Equal(old.End, end.Message);
        Assert.Null(end.Attempt);
        Assert.NotNull(error.Attempt);
        Assert.NotNull(guide.Attempt);
        return (error.Attempt.Value, guide.Attempt.Value);
    }
}
