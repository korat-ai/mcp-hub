using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Http;
using Korat.Cloud.Mcp.Space;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Serialization;
using Orleans.TestingHost;

namespace Korat.Auth.Tests;

public partial class SessionRoutingTableTests
{
    [Fact]
    public async Task ActionReceiptRpcUsesOneGrainIdentityAndPreservesCompleteReply()
    {
        var builder = new InProcessTestClusterBuilder(1);
        builder.Options.ConfigureFileLogging = false;
        builder.ConfigureHost(host => host.Services.AddSerializer(serializers =>
            serializers.AddJsonSerializer(isSupported: t => t.Namespace?.StartsWith("Korat") == true)));
        await using var cluster = builder.Build();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await cluster.DeployAsync().WaitAsync(budget.Token);

        // Resolve the real interfaces exactly as CallbackServerStreamWriter
        // does. Resolution is independent of activation; no product grain,
        // catalog, routing table, or external provider needs to be started.
        var handle = Guid.NewGuid().ToString("N");
        var realOrdinary = cluster.Client.GetGrain<ISpaceMcpAggregatorGrain>(handle);
        var realTyped = cluster.Client.GetGrain<IMemberActionReceiverGrain>(handle);
        Assert.Equal(realOrdinary.GetGrainId(), realTyped.GetGrainId());

        // The probes have their own Orleans interface ids, so the real type
        // resolver (including in other tests) has only one aggregator candidate.
        var ordinary = cluster.Client.GetGrain<IActionReceiptOrdinaryProbe>(handle);
        var typed = cluster.Client.GetGrain<IActionReceiptTypedProbe>(handle);
        Assert.Equal(ordinary.GetGrainId(), typed.GetGrainId());
        Assert.NotEqual(realOrdinary.GetGrainId(), ordinary.GetGrainId());

        var dispatch = ActionPacket().Reply.Dispatch;
        var reply = Assert.IsType<MemberActionReply>(MemberActionReply.Bind(dispatch, HttpMcpMessage.Parse(
            """{"jsonrpc":"2.0","id":17,"error":{"code":-32000,"message":"Synthetic failure.","data":{"details":[null,"данные"]}}}""")));
        var receipt = MemberActionReceipt.From(reply);
        await ordinary.OnDeliveryAsync(dispatch.Evidence.SessionId, reply.Bytes.ToByteArray(), 0, null).WaitAsync(budget.Token);
        Assert.True(await typed.ReceiveActionAsync(receipt).WaitAsync(budget.Token));
        await VerifyAcceptedAsync(receipt);
        Assert.False(await typed.ReceiveActionAsync(receipt with { ReplyDigest = new string('F', 64) }).WaitAsync(budget.Token));

        var refusal = MemberActionReply.Refused(dispatch);
        var refused = MemberActionReceipt.From(refusal);
        await ordinary.OnDeliveryAsync(dispatch.Evidence.SessionId, refusal.Bytes.ToByteArray(), 0, null).WaitAsync(budget.Token);
        Assert.True(await typed.ReceiveActionAsync(refused).WaitAsync(budget.Token));
        await VerifyAcceptedAsync(refused);
        Assert.False(await typed.ReceiveActionAsync(receipt).WaitAsync(budget.Token));
        Assert.False(cluster.TryGetGrainContext(realOrdinary.GetGrainId(), out _));

        async Task VerifyAcceptedAsync(MemberActionReceipt expected)
        {
            var accepted = Assert.IsType<MemberActionReceipt>(await typed.ReadAcceptedAsync().WaitAsync(budget.Token));
            Assert.Equal(expected.Dispatch, accepted.Dispatch);
            Assert.Equal(expected.Bytes, accepted.Bytes);
            Assert.Equal(expected.ReplyDigest, accepted.ReplyDigest);
            Assert.Equal(expected.IsRefusal, accepted.IsRefusal);
        }
    }
}

// Test-only transport probes. Never implement a production grain interface:
// doing so would change the default grain type mapping in every test silo.
public interface IActionReceiptOrdinaryProbe : IGrainWithStringKey
{
    Task OnDeliveryAsync(string sessionId, byte[] bytes, uint enc, string? closeReason);
}

public interface IActionReceiptTypedProbe : IGrainWithStringKey
{
    Task<bool> ReceiveActionAsync(MemberActionReceipt receipt);
    Task<MemberActionReceipt?> ReadAcceptedAsync();
}

public sealed class ActionReceiptRpcProbeGrain : Grain, IActionReceiptOrdinaryProbe, IActionReceiptTypedProbe
{
    private string? _sessionId;
    private byte[]? _bytes;
    private MemberActionReceipt? _accepted;

    public Task OnDeliveryAsync(string sessionId, byte[] bytes, uint enc, string? closeReason)
    {
        if (enc != 0 || closeReason is not null) throw new InvalidOperationException();
        _sessionId = sessionId;
        _bytes = bytes;
        return Task.CompletedTask;
    }

    public Task<bool> ReceiveActionAsync(MemberActionReceipt receipt)
    {
        if (receipt.TryRead() is not { } reply || reply.Dispatch.Evidence.SessionId != _sessionId ||
            _bytes is null || !reply.Bytes.Span.SequenceEqual(_bytes)) return Task.FromResult(false);
        _accepted = receipt;
        return Task.FromResult(true);
    }

    public Task<MemberActionReceipt?> ReadAcceptedAsync() => Task.FromResult(_accepted);
}
