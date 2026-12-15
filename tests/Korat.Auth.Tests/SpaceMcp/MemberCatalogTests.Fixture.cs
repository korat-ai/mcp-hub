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
    // Only the outer session is pre-bound. Parse the synthetic backend's
    // catalog through the same refresh as a live session. No network or silo.
    internal static async Task<SpaceMcpAggregatorGrain> RunbookFixtureAsync(
        SpaceMcpPrincipal member, IMemberServicePolicy policy, Func<JsonRpcMessage, Task<string>> reply)
    {
        var pin = Assert.IsType<MemberServicePin>(member.Member);
        var target = Assert.IsType<MemberServiceTarget>(await policy.ResolveAsync(pin, member.ConsumerIdentity,
            member.SpaceId, new(pin.ServerId), default));
        return await RunbookFixtureAsync(member, target.Server, null, policy, reply);
    }

    internal static async Task<SpaceMcpAggregatorGrain> RunbookFixtureAsync(SpaceMcpPrincipal caller, McpServer server,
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
        Slugs(grain)[serverId] = slug;
        var backend = new SpaceBackendSession(null!, SessionAdmission.AggregatorSentinelNodeId,
            serverId, slug, "synthetic-backend", caller.Member is null ? null :
            (method, args, ct) => AuthorizeSend(grain, serverId, method, args, ct));
        Backends(grain)[backend.SessionId] = backend;
        BySlug(grain)[slug] = backend;
        var startup = new List<string?>();
        Forward(backend) = async (_, frame, ct) =>
        {
            var request = JsonRpcMessage.Parse(frame.Ciphertext.ToStringUtf8().Trim());
            if (request.Method != "tools/call") startup.Add(request.Method);
            if (request.Method == "notifications/initialized")
            {
                Assert.True(request.IsNotification);
                return FrameForwardOutcome.Delivered;
            }
            var result = request.Method switch
            {
                "initialize" => """{"capabilities":{"tools":{}}}""",
                "tools/list" => SyntheticRunbooks.ToolList,
                "tools/call" when SyntheticRunbooks.Matches(request.Params) => await reply(request),
                _ => throw new InvalidOperationException("Unexpected synthetic runbook operation.")
            };
            var bytes = Encoding.UTF8.GetBytes(JsonRpcMessage.Result(request.Id, result) + "\n");
            await backend.OnInboundBytesAsync(bytes, 0, ct);
            return FrameForwardOutcome.Delivered;
        };
        using var startupBudget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await backend.InitializeAsync(startupBudget.Token);
        await Refresh(grain, backend, startupBudget.Token);
        Assert.Equal(["initialize", "notifications/initialized", "tools/list"], startup);
        Assert.True(Catalog(grain).TryResolve("runbooks__get_runbook", out _));
        return grain;
    }
}
