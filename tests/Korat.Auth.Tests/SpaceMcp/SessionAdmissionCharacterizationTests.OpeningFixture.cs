using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.GrainInterfaces;

namespace Korat.Auth.Tests.SpaceMcp;

public partial class SessionAdmissionCharacterizationTests
{
    internal static async Task InitializeApprovedServiceAsync(IMemberServicePolicy policy, MemberServicePin pin,
        ConsumerId consumer, McpServer server, string handle, Func<string, Task> onRegister,
        Func<RelaySession, Task> onOpen, CancellationToken ct)
    {
        var host = new Harness(memberPolicy: policy);
        host.Repo.Server = server;
        host.GrainClient.AfterSessionOpenAsync = onOpen;
        await using var routing = host.RoutingTable;
        var aggregator = MemberCatalogTests.OpeningFixture(policy, handle, routing, onRegister, host.Admission);
        await aggregator.InitializeMemberAsync(new(consumer, server.SpaceId, new(pin.OwnerId)), pin, "{}", ct);
    }

    internal static async Task<AdmissionResult> AdmitApprovedServiceAsync(IMemberServicePolicy policy,
        MemberServicePin pin, ConsumerId consumer, McpServer server, string handle,
        Func<RelaySession, Task>? onOpen = null, CancellationToken ct = default, Func<Task>? onWake = null,
        Func<SessionId, ISessionGrain>? sessionFactory = null)
    {
        var host = new Harness(apnsConfigured: onWake is not null, memberPolicy: policy);
        if (onWake is not null)
        {
            var node = host.NodeDir.GetOrAdd(server.PublisherNodeId.Value);
            node.Status = NodeStatus.Offline;
            node.PushToken = server.PublisherNodeId.Value;
            host.NodeDir.BeforeWakeAsync = onWake;
        }
        host.Repo.Server = server;
        host.GrainClient.AfterSessionOpenAsync = onOpen;
        host.GrainClient.SessionFactory = sessionFactory;
        await using var routing = host.RoutingTable;
        var principal = new ConsumerPrincipal(consumer, server.SpaceId, SpaceMcpConsumerIdentity.SyntheticConnectionId(handle),
            SessionAdmission.AggregatorSentinelNodeId, null, ConsumerBindPolicy.ServerMinted)
        { Member = pin, MemberHandle = handle };
        return await host.Admission.AdmitAsync(server.Id, principal, ct);
    }
}
