using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static async Task<int> RunCapacityExitChildAsync()
    {
        var exit = JsonSerializer.Deserialize<CapacityExitPlan>(await AwaitSignalAsync("capacity.exit-plan"))!;
        var plan = exit.Host;
        // The child exits with an outstanding claim. Only the parent can confirm the exit.
        var host = ConnectObservationHost(plan, CapacityExitReviewSeconds, "employee-capacity-child", exit.Worker);
        var scope = new MemberToolScope(plan.Pin, plan.Consumer, plan.Session, Guid.NewGuid());
        var pending = await host.GetRequiredService<MemberToolObserver>().BeginAsync(scope, default);
        Assert.Equal(MemberToolStatus.Pending, pending.Status);
        Signal("capacity.exit-ready", JsonSerializer.Serialize(new CapacityExitReady(Environment.ProcessId, pending.Revision)));
        Assert.Equal("stop", await AwaitSignalAsync("capacity.exit-request"));
        // Return from this private executable while the observation has no finish acknowledgement.
        // The parent verifies the OS exit before fencing this specific worker.
        Signal("capacity.exit-child", "stopped");
        return 0;
    }
}
