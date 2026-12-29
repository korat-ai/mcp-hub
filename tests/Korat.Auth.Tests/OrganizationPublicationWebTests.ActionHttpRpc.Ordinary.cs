using Korat.Cloud.Mcp.Space;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed partial class MemberCatalogTests
{
    [Fact]
    public async Task ActionHttpRpcOrdinaryCallSelectsOnceAndRechecksTheOriginalTicket()
    {
        var source = await ContinuitySource.CreateAsync(http: true);
        var request = Request("tools/call", "runbooks__get_runbook");
        var outcome = await source.Grain.DispatchMemberToolCallAsync(request, CancellationToken.None).WaitAsync(TestTimeout);
        Assert.Null(outcome.ReadSelected(request));
        AssertContinuitySuccess(Assert.IsType<SpaceMcpToolCallResult>(outcome.Ordinary), observed: true);
        var selected = Assert.Single(source.ActionPolicy.ActionSelections);
        Assert.Contains(selected, source.ActionPolicy.ActionRechecks);
        Assert.Equal(["get_runbook"], source.Calls.ToArray());
    }

    [Fact]
    public async Task ActionHttpRpcCancelledAuthorityReadDoesNotWaitForProviderOrStartTheTool()
    {
        var source = await ContinuitySource.CreateAsync(http: true);
        using var caller = new CancellationTokenSource();
        var paused = source.HoldNextPolicyRead();
        var request = Request("tools/call", "runbooks__get_runbook");
        var pending = source.Grain.DispatchMemberToolCallAsync(request, caller.Token);
        try
        {
            await paused.Entered.WaitAsync(TestTimeout);
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TestTimeout));
            Assert.Empty(source.ActionPolicy.ActionSelections);
            Assert.Empty(source.Calls);
        }
        finally { paused.Release(); }

        var fresh = await source.Grain.DispatchMemberToolCallAsync(request, CancellationToken.None).WaitAsync(TestTimeout);
        AssertContinuitySuccess(Assert.IsType<SpaceMcpToolCallResult>(fresh.Ordinary), observed: true);
        Assert.Single(source.ActionPolicy.ActionSelections);
        Assert.Equal(["get_runbook"], source.Calls.ToArray());
    }
}
