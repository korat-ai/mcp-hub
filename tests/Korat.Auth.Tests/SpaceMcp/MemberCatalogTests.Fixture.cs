using System.Text;
using Korat.Cloud.Gateways;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Mcp.Space;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Mcp;
using Microsoft.Extensions.Logging.Abstractions;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed partial class MemberCatalogTests
{
    // Seed only the post-initialization state. No silo, transport, remote server or session store.
    // The dispatcher and grain still perform their own live reads on both sides of this delay.
    internal static async Task<SpaceMcpAggregatorGrain> RunbookFixtureAsync(
        SpaceMcpPrincipal member, IMemberServicePolicy policy, Func<JsonRpcMessage, Task<string>> reply)
    {
        var pin = Assert.IsType<MemberServicePin>(member.Member);
        var target = Assert.IsType<MemberServiceTarget>(await policy.ResolveAsync(pin, member.ConsumerIdentity,
            member.SpaceId, new(pin.ServerId), default));
        return RunbookFixture(member, target.Server, null, policy, reply);
    }

    internal static SpaceMcpAggregatorGrain RunbookFixture(SpaceMcpPrincipal caller, McpServer server,
        IMetadataRepository? repository, IMemberServicePolicy? policy, Func<JsonRpcMessage, Task<string>> reply)
    {
        var grain = new SpaceMcpAggregatorGrain(null!, null!, null!, repository!, null!, null!,
            NullLogger<SpaceMcpAggregatorGrain>.Instance, policy);
        Initialized(grain) = true;
        Space(grain) = caller.SpaceId;
        Consumer(grain) = caller.ConsumerIdentity;
        Owner(grain) = caller.Owner;
        Binding(grain) = new(caller.ConsumerIdentity.Value, caller.SpaceId.Value) { Member = caller.Member };

        const string slug = "runbooks";
        var serverId = server.Id.Value;
        Catalog(grain).SetGranted(serverId, slug, server.DisplayName,
            [new("runbooks__get_runbook", "get_runbook", slug, null, "Synthetic")]);
        Slugs(grain)[serverId] = slug;
        var backend = new SpaceBackendSession(null!, SessionAdmission.AggregatorSentinelNodeId,
            serverId, slug, "synthetic-backend", caller.Member is null ? null :
            (method, args, ct) => AuthorizeSend(grain, serverId, method, args, ct));
        Backends(grain)[backend.SessionId] = backend;
        BySlug(grain)[slug] = backend;
        Forward(backend) = async (_, frame, ct) =>
        {
            var request = JsonRpcMessage.Parse(frame.Ciphertext.ToStringUtf8().Trim());
            var result = await reply(request);
            var bytes = Encoding.UTF8.GetBytes(JsonRpcMessage.Result(request.Id, result) + "\n");
            await backend.OnInboundBytesAsync(bytes, 0, ct);
            return FrameForwardOutcome.Delivered;
        };
        return grain;
    }
}
