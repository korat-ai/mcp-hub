using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Organizations;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed partial class MemberCatalogTests
{
    // Service authority and action authority are separate in these fixtures, just as
    // in the real dispatcher. Ordinary calls carry a revision and an exact name.
    private sealed partial class Policy
    {
        private readonly OrganizationId _organization = new(Guid.NewGuid());
        private readonly Guid _activationVersion = Guid.NewGuid();
        private readonly Guid _publicationId = Guid.NewGuid();
        private readonly Guid _sourceRevision = Guid.NewGuid();
        private readonly Guid _executionBinding = Guid.NewGuid();
        public Guid ActionRevision { get; set; } = Guid.NewGuid();
        public bool ActionsAvailable { get; set; } = true;
        public ConcurrentQueue<MemberActionTicket> ActionSelections { get; } = new();
        public ConcurrentQueue<MemberActionTicket> ActionRechecks { get; } = new();
        public ConcurrentQueue<MemberActionContext> ActionLists { get; } = new();
        public ConcurrentQueue<MemberActionContext> ActionReopens { get; } = new();

        private MemberActionScope? ActionScope(MemberActionContext context) =>
            ActionsAvailable && context.Pin == Current
                ? new(context.Pin, context.Consumer, _organization, _activationVersion, _publicationId, _sourceRevision, _executionBinding)
                : null;

        private MemberActionTicket? ActionTicket(MemberActionContext context, string name)
        {
            if (ActionScope(context) is not { } scope || context.SessionId is not { } session || string.IsNullOrEmpty(name))
                return null;
            var admission = new MemberActionAdmission(context.Pin, context.Consumer, context.Receiver?.Handle ?? "",
                context.Receiver?.ReceiverId ?? Guid.Empty, session, context.ConnectionId, MemberActionEnrollment.Compatible);
            return new(admission, scope, name, ActionRevision, null, null, null);
        }

        public Task<MemberActionCatalog> ListAsync(MemberActionContext context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            ActionLists.Enqueue(context);
            return Task.FromResult(ActionScope(context) is null ? MemberActionCatalog.Unavailable : MemberActionCatalog.UseServiceRoute);
        }

        public Task<MemberActionCall> SelectAsync(MemberActionContext context, string name, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (ActionTicket(context, name) is not { } ticket) return Task.FromResult(MemberActionCall.Unavailable);
            ActionSelections.Enqueue(ticket);
            return Task.FromResult(new MemberActionCall(MemberActionClient.UseServiceRoute, ticket));
        }

        public Task<MemberActionCall> RecheckAsync(MemberActionContext context, string name, MemberActionTicket ticket, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            ActionRechecks.Enqueue(ticket);
            return Task.FromResult(ticket == ActionTicket(context, name)
                ? new MemberActionCall(MemberActionClient.UseServiceRoute, ticket) : MemberActionCall.Unavailable);
        }

        public Task<MemberActionReopen?> AllowReopenAsync(MemberActionContext context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            ActionReopens.Enqueue(context);
            return Task.FromResult(context.SessionId is null && ActionScope(context) is { } scope
                ? new MemberActionReopen(scope, ActionRevision) : null);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MemberCatalogActionOrdinaryCallRequiresExactTicketAndFinalRecheck(bool observed)
    {
        var source = await ContinuitySource.CreateAsync(http: true);
        Assert.Equal(["runbooks__get_runbook", "runbooks__list_runbooks"], ContinuityNames(await source.ListAsync()));
        AssertContinuitySuccess(await source.CallAsync(observed, "get_runbook"), observed);
        var selected = Assert.Single(source.ActionPolicy.ActionSelections);
        Assert.Equal("get_runbook", selected.Name);
        Assert.Equal(source.ActionPolicy.ActionRevision, selected.Revision);
        Assert.Equal(Assert.Single(Backends(source.Grain)).Key, selected.Admission.SessionId);
        Assert.Equal(MemberActionEnrollment.Compatible, selected.Admission.Enrollment);
        Assert.Null(selected.Selection);
        Assert.Contains(selected, source.ActionPolicy.ActionRechecks);
        Assert.Equal(["get_runbook"], source.Calls.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MemberCatalogActionOrdinaryRevisionChangeWhileWaitingForHandoffDeniesQueuedCall(bool observed)
    {
        var source = await ContinuitySource.CreateAsync(http: true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.ToolReplyAsync = async request =>
        {
            if (request.Params!["name"]!.GetValue<string>() == "list_runbooks")
            {
                entered.SetResult();
                await release.Task.WaitAsync(TestTimeout);
            }
            return ContinuityAnswer;
        };
        var sibling = source.CallAsync(observed, "list_runbooks");
        try
        {
            await entered.Task.WaitAsync(TestTimeout);
            var queued = source.CallAsync(observed, "get_runbook");
            Assert.False(queued.IsCompleted);
            var selected = Assert.Single(source.ActionPolicy.ActionSelections, t => t.Name == "get_runbook");
            Assert.Equal(source.ActionPolicy.ActionRevision, selected.Revision);
            Assert.DoesNotContain(selected, source.ActionPolicy.ActionRechecks);
            Assert.Equal(["list_runbooks"], source.Calls.ToArray());
            source.ActionPolicy.ActionRevision = Guid.NewGuid();
            release.SetResult();
            AssertContinuityRejected(await sibling.WaitAsync(TestTimeout), observed);
            AssertContinuityRejected(await queued.WaitAsync(TestTimeout), observed);
            Assert.Contains(selected, source.ActionPolicy.ActionRechecks);
            Assert.Equal(["list_runbooks"], source.Calls.ToArray());

            AssertContinuitySuccess(await source.CallAsync(observed, "get_runbook"), observed);
            Assert.Equal(["list_runbooks", "get_runbook"], source.Calls.ToArray());
        }
        finally { release.TrySetResult(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MemberCatalogActionWithoutActionPolicyCannotListOrCallEmployeeHttpSource(bool observed)
    {
        var target = ActionHttpTarget("service");
        var pin = Pin(target);
        var policy = OpeningStub<IMemberServicePolicy>((method, _) => method.Name == nameof(IMemberServicePolicy.ResolveAsync)
            ? Task.FromResult<MemberServiceTarget?>(target) : throw new NotSupportedException(method.Name));
        var grain = Grain(pin, policy);
        var backend = await OpenReadBackendAsync(grain, target);
        var sends = 0;
        Forward(backend) = (_, _, _) =>
        {
            sends++;
            return Task.FromResult(FrameForwardOutcome.Rejected);
        };

        var request = Request("tools/call", "runbooks__read");
        var result = observed ? await grain.DispatchToolCallAsync(request).WaitAsync(TestTimeout)
            : new(await grain.DispatchAsync(request).WaitAsync(TestTimeout), default);
        AssertContinuityRejected(result, observed);
        var list = JsonNode.Parse((await grain.DispatchAsync(Request("tools/list")))!)!;
        Assert.Null(list["result"]);
        Assert.NotNull(list["error"]);
        Assert.Equal(0, sends);
    }

    private static MemberServiceTarget ActionHttpTarget(string serverId)
    {
        var target = Target(serverId, "Runbooks");
        target.Server.Transport = McpServerTransports.HttpCloud;
        target.Server.RemoteUrl = "https://runbooks.invalid/mcp";
        target.Server.AuthMode = McpServerAuthModes.None;
        target.Grant.ApprovedDefinitionDigest = McpServerDefinition.Digest(target.Server);
        return target;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MemberCatalogActionPersonalCatalogAndIdleReopenNeedNoEmployeePolicy(bool observed)
    {
        await using var source = new PersonalOwnerSource();
        await source.InitializeAsync();
        Assert.Contains(PersonalRead, await source.ListAsync());
        Assert.Contains(OtherPersonalRead, await source.ListAsync());
        AssertPersonalSuccess(await source.CallAsync(observed), observed);
        var original = source.RunbookSession;
        await source.IdleCloseAsync();
        AssertPersonalSuccess(await source.CallAsync(observed), observed);
        Assert.NotEqual(original, source.RunbookSession);
        AssertPersonalSuccess(await source.CallAsync(observed, OtherPersonalRead), observed);
        Assert.Equal(2, source.RunbookCalls);
        Assert.Equal(1, source.GuideCalls);
    }
}
