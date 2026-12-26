using System.Text;
using Korat.Cloud.Gateways;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Mcp;
using Microsoft.Extensions.Logging.Abstractions;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed partial class MemberCatalogTests
{
    internal static async Task<SpaceMcpAggregatorGrain> RunbookFixtureAsync(
        SpaceMcpPrincipal member, IMemberServicePolicy policy, MemberReceiverReservation registration,
        SessionId session, Func<JsonRpcMessage, Task<string>> reply)
    {
        var pin = Assert.IsType<MemberServicePin>(member.Member);
        var target = Assert.IsType<MemberServiceTarget>(await policy.ResolveAsync(pin, member.ConsumerIdentity,
            member.SpaceId, new(pin.ServerId), default));
        return await RunbookFixtureAsync(member, target.Server, null, policy, reply, registration, session.Value);
    }

    internal static async Task<SpaceMcpAggregatorGrain> RunbookFixtureAsync(SpaceMcpPrincipal caller, McpServer server,
        IMetadataRepository? repository, IMemberServicePolicy? policy, Func<JsonRpcMessage, Task<string>> reply,
        MemberReceiverReservation? registration = null, string? session = null)
    {
        var startup = new List<string?>();
        var grain = await RunbookFixtureAsync(caller, server, session ?? "synthetic-backend", repository, policy, ReplyAsync, registration);
        Assert.Equal(["initialize", "notifications/initialized", "tools/list"], startup);
        return grain;

        async Task<string?> ReplyAsync(string serverId, string session, string frame, CancellationToken ct)
        {
            var request = JsonRpcMessage.Parse(frame.Trim());
            if (request.Method != "tools/call") startup.Add(request.Method);
            if (request.Method == "notifications/initialized")
            {
                Assert.True(request.IsNotification);
                return null;
            }
            var result = request.Method switch
            {
                "initialize" => """{"capabilities":{"tools":{}}}""",
                "tools/list" => SyntheticRunbooks.ToolList,
                "tools/call" when SyntheticRunbooks.Matches(request.Params) => await reply(request),
                _ => throw new InvalidOperationException("Unexpected synthetic runbook operation.")
            };
            return JsonRpcMessage.Result(request.Id, result) + "\n";
        }
    }

    internal static SpaceMcpAggregatorGrain RunbookBinding(SpaceMcpPrincipal caller,
        IMetadataRepository? repository, IMemberServicePolicy? policy)
    {
        var grain = new SpaceMcpAggregatorGrain(null!, null!, null!, repository!, null!, null!,
            NullLogger<SpaceMcpAggregatorGrain>.Instance, policy);
        Initialized(grain) = true;
        Space(grain) = caller.SpaceId;
        Consumer(grain) = caller.ConsumerIdentity;
        Owner(grain) = caller.Owner;
        Binding(grain) = new(caller.ConsumerIdentity.Value, caller.SpaceId.Value) { Member = caller.Member };

        return grain;
    }

    // Only delivery and source frames are local doubles. Preserve the actual
    // member reservation and session through discovery and employee requests.
    internal static async Task<SpaceMcpAggregatorGrain> RunbookFixtureAsync(SpaceMcpPrincipal caller, McpServer server,
        string backendSessionId, IMetadataRepository? repository, IMemberServicePolicy? policy,
        Func<string, string, string, CancellationToken, Task<string?>> receive,
        MemberReceiverReservation? registration = null)
    {
        var grain = RunbookBinding(caller, repository, policy);
        if (caller.Member is not null)
        {
            Assert.IsAssignableFrom<IMemberActionAccess>(policy);
            var receiver = Assert.IsType<MemberTransferTarget>(registration?.TransferTarget);
            Assert.True(await registration!.IsIndexedAsync(default));
            DispatchRegistration(grain) = registration;
            DispatchConnection(grain) = SpaceMcpConsumerIdentity.SyntheticConnectionId(receiver.Handle);
            Delivery(grain) = new(() => Task.CompletedTask, () => true, Task.CompletedTask, Task.CompletedTask, _ => true, _ => { });
        }

        const string slug = "runbooks";
        var serverId = server.Id.Value;
        Slugs(grain)[serverId] = slug;
        var approval = caller.Member is null
            ? PersonalApproval.Resolve(server, caller.SpaceId, caller.ConsumerIdentity, server.Id,
                await repository!.GetActiveGrantAsync(caller.SpaceId, caller.ConsumerIdentity, server.Id))
            : null;
        if (caller.Member is null) Assert.NotNull(approval);
        var backend = new SpaceBackendSession(null!, SessionAdmission.AggregatorSentinelNodeId,
            serverId, slug, backendSessionId, caller.Member is null ? null :
            (method, args, ct) => AuthorizeSend(grain, serverId, method, args, ct)) { Approval = approval };
        Backends(grain)[backend.SessionId] = backend;
        BySlug(grain)[slug] = backend;
        Forward(backend) = async (_, frame, ct) =>
        {
            var response = await receive(backend.ServerId, frame.SessionId, frame.Ciphertext.ToStringUtf8(), ct);
            if (response is not null)
                await backend.OnInboundBytesAsync(Encoding.UTF8.GetBytes(response), 0, ct);
            return FrameForwardOutcome.Delivered;
        };
        using var startupBudget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await backend.InitializeAsync(startupBudget.Token);
        await Refresh(grain, backend, startupBudget.Token);
        Assert.True(Catalog(grain).TryResolve("runbooks__get_runbook", out _));
        return grain;
    }

    internal static void SeedUnrelatedRunbookCatalog(SpaceMcpAggregatorGrain grain, McpServer unrelated)
    {
        var catalog = Catalog(grain);
        catalog.SetGranted(unrelated.Id.Value, "unrelated", unrelated.DisplayName,
            [new("unrelated__get_runbook", "get_runbook", "unrelated", null, "An unrelated runbook")]);
        catalog.SetUngranted([new("never-granted", "Unreviewed runbooks")]);
        Assert.True(catalog.TryResolve("unrelated__get_runbook", out _));
        Assert.True(catalog.TryResolve("request-access__unreviewed_runbooks", out _));
    }
}
