using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Http;
using Korat.Cloud.Mcp.Space;
using Korat.GrainInterfaces;
using Korat.Relay.V1;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;
using Orleans.Serialization;

namespace Korat.Auth.Tests;

public partial class SessionRoutingTableTests
{
    [Theory]
    [InlineData("ok")]
    [InlineData("null-result")]
    [InlineData("error-absent")]
    [InlineData("error-null")]
    [InlineData("error-nested")]
    [InlineData("refusal")]
    public void ActionReceiptPreservesDispatchBytesDigestAndRefusalAcrossOrleansSerialization(string scenario)
    {
        var json = scenario switch
        {
            "ok" => """{"jsonrpc":"2.0","id":17,"result":{"title":"release-guide"}}""",
            "null-result" => """{"jsonrpc":"2.0","id":17,"result":null}""",
            "error-absent" => """{"jsonrpc":"2.0","id":17,"error":{"code":-32000,"message":"Failed."}}""",
            "error-null" => """{"jsonrpc":"2.0","id":17,"error":{"code":-32000,"message":"Failed.","data":null}}""",
            "error-nested" => """{"jsonrpc":"2.0","id":17,"error":{"code":-32000,"message":"Failed.","data":{"details":[null,"данные",{"available":false}]}}}""",
            "refusal" => null,
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        var dispatch = ActionPacket().Reply.Dispatch with
        {
            ExpiresAt = new DateTimeOffset(2026, 12, 26, 12, 30, 0, TimeSpan.FromHours(3))
        };
        var original = json is null ? MemberActionReply.Refused(dispatch) :
            Assert.IsType<MemberActionReply>(MemberActionReply.Bind(dispatch, HttpMcpMessage.Parse(json)));
        var receipt = MemberActionReceipt.From(original);

        using var sender = ReceiptSerializer();
        using var receiver = ReceiptSerializer();
        var wire = sender.GetRequiredService<Serializer<MemberActionReceipt>>().SerializeToArray(receipt);
        var copy = receiver.GetRequiredService<Serializer<MemberActionReceipt>>().Deserialize(wire);
        var read = Assert.IsType<MemberActionReply>(copy.TryRead());

        Assert.Equal(dispatch, copy.Dispatch);
        Assert.Equal(original.IsRefusal, copy.IsRefusal);
        Assert.Equal(original.Bytes.ToByteArray(), copy.Bytes);
        Assert.Equal(original.Digest(), copy.ReplyDigest);
        Assert.Equal(original.Dispatch, read.Dispatch);
        Assert.Equal(original.IsRefusal, read.IsRefusal);
        Assert.Equal(original.Bytes, read.Bytes);
        Assert.Equal(original.Digest(), read.Digest());
        Assert.Equal("{}", JsonSerializer.Serialize(copy));
        Assert.Equal(nameof(MemberActionReceipt), copy.ToString());
    }

    [Theory]
    [InlineData("version")]
    [InlineData("duplicate-id")]
    [InlineData("batch")]
    [InlineData("text-id")]
    [InlineData("other-id")]
    [InlineData("method")]
    [InlineData("both")]
    [InlineData("text-code")]
    [InlineData("null-message")]
    [InlineData("duplicate-data")]
    [InlineData("duplicate-result")]
    [InlineData("whitespace")]
    [InlineData("trailing")]
    public void ActionReceiptRejectsMalformedOrNoncanonicalResponseEvenWithMatchingDigest(string scenario)
    {
        var text = scenario switch
        {
            "version" => """{"jsonrpc":"1.0","id":17,"result":{}}""",
            "duplicate-id" => """{"jsonrpc":"2.0","id":17,"id":17,"result":{}}""",
            "batch" => """[{"jsonrpc":"2.0","id":17,"result":{}}]""",
            "text-id" => """{"jsonrpc":"2.0","id":"17","result":{}}""",
            "other-id" => """{"jsonrpc":"2.0","id":18,"result":{}}""",
            "method" => """{"jsonrpc":"2.0","id":17,"method":"tools/call","result":{}}""",
            "both" => """{"jsonrpc":"2.0","id":17,"result":{},"error":{"code":-32000,"message":"Failed."}}""",
            "text-code" => """{"jsonrpc":"2.0","id":17,"error":{"code":"-32000","message":"Failed."}}""",
            "null-message" => """{"jsonrpc":"2.0","id":17,"error":{"code":-32000,"message":null}}""",
            "duplicate-data" => """{"jsonrpc":"2.0","id":17,"error":{"code":-32000,"message":"Failed.","data":{"a":1,"a":2}}}""",
            "duplicate-result" => """{"jsonrpc":"2.0","id":17,"result":{"a":1,"a":2}}""",
            "whitespace" => """{"jsonrpc":"2.0","id":17, "result":{}}""",
            "trailing" => """{"jsonrpc":"2.0","id":17,"result":{}} {}""",
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        var receipt = MemberActionReceipt.From(ActionPacket().Reply);
        Assert.Equal(receipt.ReplyDigest, DigestForReceiptTest(receipt.Dispatch, receipt.Bytes));
        var bytes = Encoding.UTF8.GetBytes(text + "\n");
        var altered = receipt with { Bytes = bytes, ReplyDigest = DigestForReceiptTest(receipt.Dispatch, bytes) };

        Assert.Null(altered.TryRead());
    }

    [Fact]
    public void ActionReceiptRejectsWrongDigestIncompleteIdentityOversizeAndFalseRefusal()
    {
        var receipt = MemberActionReceipt.From(ActionPacket().Reply);
        var dispatch = receipt.Dispatch;
        Assert.Null((receipt with { Dispatch = null! }).TryRead());
        Assert.Null((receipt with { Bytes = null! }).TryRead());
        Assert.Null((receipt with { ReplyDigest = null! }).TryRead());
        Assert.Null((receipt with { ReplyDigest = new string('F', 64) }).TryRead());
        Assert.Null((receipt with { IsRefusal = true }).TryRead());
        Assert.Null((receipt with { Dispatch = dispatch with { AttemptId = Guid.NewGuid() } }).TryRead());
        foreach (var invalid in new[]
        {
            dispatch with { ReceiverId = Guid.Empty },
            dispatch with { Evidence = null! },
            dispatch with { Evidence = dispatch.Evidence with { Worker = null! } },
            dispatch with { Evidence = dispatch.Evidence with { SessionId = "synthetic" } },
            dispatch with { Evidence = dispatch.Evidence with { Worker = dispatch.Evidence.Worker with { ChangeVersion = Guid.Empty } } },
            dispatch with { SnapshotDigest = "wrong" }
        })
        {
            Assert.Null((receipt with { Dispatch = invalid, ReplyDigest = DigestForReceiptTest(invalid, receipt.Bytes) }).TryRead());
        }
        foreach (var bytes in new[] { receipt.Bytes[..^1], new byte[1024 * 1024 + 1] })
        {
            Assert.Null((receipt with { Bytes = bytes, ReplyDigest = DigestForReceiptTest(dispatch, bytes) }).TryRead());
        }
    }

    [Fact]
    public async Task ActionReceiptCallbackPreservesTrackedOrdinaryDeliveryAndTypedRpcOutcome()
    {
        const string handle = "typed-action-callback";
        var original = ActionPacket().Reply;
        var calls = 0;
        var typed = ActionStub<IMemberActionReceiverGrain>((method, args) =>
        {
            Assert.Equal(nameof(IMemberActionReceiverGrain.ReceiveActionAsync), method.Name);
            var received = Assert.IsType<MemberActionReceipt>(Assert.Single(args!));
            Assert.Equal(original.Digest(), received.ReplyDigest);
            Assert.Equal(original.Bytes, Assert.IsType<MemberActionReply>(received.TryRead()).Bytes);
            return ++calls switch
            {
                1 => Task.FromResult(true),
                2 => Task.FromResult(false),
                _ => Task.FromException<bool>(new TimeoutException())
            };
        });
        var ordinaryCalls = 0;
        var ordinary = ActionStub<ISpaceMcpAggregatorGrain>((method, args) =>
        {
            Assert.Equal(nameof(ISpaceMcpAggregatorGrain.OnDeliveryAsync), method.Name);
            Assert.Equal(original.Dispatch.Evidence.SessionId, args![0]);
            Assert.Equal(original.Bytes.ToByteArray(), Assert.IsType<byte[]>(args[1]));
            ordinaryCalls++;
            return Task.CompletedTask;
        });
        var factory = ActionStub<IGrainFactory>((method, args) =>
        {
            Assert.Equal(nameof(IGrainFactory.GetGrain), method.Name);
            Assert.Equal(handle, args![0]);
            var type = Assert.Single(method.GetGenericArguments());
            if (type == typeof(ISpaceMcpAggregatorGrain)) return ordinary;
            Assert.Equal(typeof(IMemberActionReceiverGrain), type);
            return typed;
        });
        var baseWriter = new CallbackServerStreamWriter(factory, handle, NullLogger.Instance);
        Assert.False(baseWriter is IMemberActionReplyWriter);
        CallbackServerStreamWriter callback = new MemberActionCallbackServerStreamWriter(factory, handle, NullLogger.Instance);
        var writer = Assert.IsAssignableFrom<IMemberActionReplyWriter>(callback);

        Assert.True(await callback.TryDeliverAsync(new GatewayToNodeMessage
        {
            Frame = new RelayFrame { SessionId = original.Dispatch.Evidence.SessionId, Ciphertext = original.Bytes }
        }));
        Assert.Equal(1, ordinaryCalls);
        Assert.True(await writer.WriteReplyAsync(original));
        Assert.False(await writer.WriteReplyAsync(original));
        await Assert.ThrowsAsync<TimeoutException>(() => writer.WriteReplyAsync(original));
        Assert.Equal(3, calls);
        Assert.Equal(1, ordinaryCalls);
    }

    private static ServiceProvider ReceiptSerializer()
    {
        var services = new ServiceCollection();
        services.AddSerializer(builder => builder.AddAssembly(typeof(MemberActionReceipt).Assembly)
            .AddAssembly(typeof(MemberActionDispatch).Assembly));
        return services.BuildServiceProvider();
    }

    // Recompute the existing dispatch/payload digest over deliberately invalid
    // bytes or incomplete dispatches so malformed receipts cannot pass because
    // the validation tests relied on an unrelated checksum mismatch.
    private static string DigestForReceiptTest(MemberActionDispatch d, byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            d.Evidence, d.AttemptId, d.RequestId, d.ExpiresAt, d.FrameDigest, d.AdmissionDigest,
            d.PolicyRevision, d.Generation, d.ReceiverId, d.ObserverId, d.ObservationRevision,
            d.SnapshotId, d.SnapshotDigest, Payload = Convert.ToHexString(SHA256.HashData(bytes))
        })));
}
