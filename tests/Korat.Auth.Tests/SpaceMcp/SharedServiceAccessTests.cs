using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Entities;
using Korat.Domain.Organizations;
using static Korat.Cloud.Mcp.Space.ServiceVisibility;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed class SharedServiceAccessTests : TimeProvider, IOrganizationMembershipReader
{
    private DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1800000000);
    private readonly DirectorySource source = new(OrganizationId.New(), Guid.NewGuid());
    private readonly LinkedIdentity owner = new(UserId.New(), "trusted", "marina");
    private readonly LinkedIdentity colleague = new(UserId.New(), "trusted", "anna");
    private readonly Guid group = Guid.NewGuid(), dept = Guid.NewGuid();
    private readonly McpServer server = new() { Id = McpServerId.New(), SpaceId = SpaceId.New(), LaunchCommand = "fixture" };
    private readonly ReviewedPublication review;
    private readonly SharedServiceAccess policy;
    private OrganizationDirectory directory;
    private readonly MemberClient marina, anna;
    private readonly ServiceAssignment team, personal, department;

    public override DateTimeOffset GetUtcNow() => now;
    public Task<OrganizationMember?> ResolveAsync(OrganizationSession session, CancellationToken ct = default) =>
        Task.FromResult(directory.Resolve(session, now));

    public SharedServiceAccessTests()
    {
        directory = OrganizationDirectory.Create(new(source, "trusted", TimeSpan.FromMinutes(15)), owner);
        Sync(1, true);
        marina = Client(owner);
        anna = Client(colleague);
        review = new(new(source.Organization, server.SpaceId, server.Id), Guid.NewGuid(), McpServerDefinition.Digest(server));
        team = Assignment(new AssignedGroup(group));
        personal = Assignment(new AssignedAccount(colleague.User, anna.Session.Generation));
        department = Assignment(new AssignedDepartment(dept));
        policy = new(this, this);
    }

    private MemberClient Client(LinkedIdentity identity) => new(directory.SignIn(identity, now)!, server.SpaceId, "same-app");
    private ServiceAssignment Assignment(ServiceAudience audience) =>
        new(Guid.NewGuid(), review.Service, audience, now.AddMinutes(30));

    private void Sync(long revision, bool inGroup)
    {
        var person = new DirectoryPerson("employee", colleague, dept, inGroup ? [group] : [], true);
        var page = new DirectoryPage(source, revision, 1, 1, [person]);
        directory = directory.Apply(new ReconcileDirectory(source, revision, now,
            [new(source.Organization, dept, null)], [new(source.Organization, group, "on-call")], [page]), now);
    }

    private ServicePolicyView Pending(MemberClient client, params ServiceAssignment[] assignments) =>
        new(server, review, true, [..assignments], new(client, Guid.NewGuid(), now.AddMinutes(10)), new Grant
        {
            Id = GrantId.New(), SpaceId = client.Space, McpServerId = server.Id, ConsumerId = client.Consumer,
            ApprovedDefinitionDigest = review.ApprovedDigest, ApprovedAt = now, ApprovedByUserId = owner.User
        }, null);

    private async Task<ServicePolicyView> Approved(MemberClient client, params ServiceAssignment[] assignments)
    {
        var view = Pending(client, assignments);
        var binding = await policy.CaptureApprovalAsync(client, view);
        Assert.NotNull(binding);
        return view with { Binding = binding };
    }

    [Fact]
    public async Task SameClientTwoUsers_ConsentAndAdministratorStatusNeverConferAccess()
    {
        Assert.NotEqual(marina.Consumer, anna.Consumer);
        var pending = Pending(anna, team);
        Assert.Equal(Requestable, (await policy.EvaluateAsync(anna, pending)).Visibility);
        Assert.Null(await policy.CaptureApprovalAsync(anna, pending with { Consent = null }));
        var approved = await Approved(anna, team);
        Assert.True((await policy.EvaluateAsync(anna, approved)).MayDispatch);
        Assert.Equal(Hidden, (await policy.EvaluateAsync(marina, approved)).Visibility);
        Assert.Equal(Requestable, (await policy.EvaluateAsync(anna with { Application = "other" }, approved)).Visibility);
        Assert.Equal(Hidden, (await policy.EvaluateAsync(anna with { Space = SpaceId.New() }, approved)).Visibility);
        Assert.Equal(Hidden, (await policy.EvaluateAsync(anna with
        {
            Session = anna.Session with { Organization = OrganizationId.New() }
        }, approved)).Visibility);
        var ownerView = await Approved(marina, Assignment(new AssignedAccount(owner.User, marina.Session.Generation)));
        Assert.False((await policy.EvaluateAsync(anna, approved with { Grant = ownerView.Grant })).MayDispatch);
        Assert.False((await policy.EvaluateAsync(marina, ownerView with { Binding = approved.Binding })).MayDispatch);
    }

    [Fact]
    public async Task RevokedDuringWait_RejectPendingResultAndReconnect_KeepControlUserWorking()
    {
        var employeeAccess = await Approved(anna, team, personal);
        var ownerAccess = await Approved(marina, Assignment(new AssignedAccount(owner.User, marina.Session.Generation)));
        var start = await policy.EvaluateAsync(anna, employeeAccess);
        Assert.True(start.MayDispatch);
        var control = await policy.EvaluateAsync(marina, ownerAccess);
        var change = new SuspendDirectoryObject(source, 2, "employee");
        directory = directory.Apply(change, now).Apply(change, now);
        Assert.False((await policy.EvaluateAsync(anna, employeeAccess)).MayDeliver(start.Approval!));
        Assert.Null(directory.SignIn(colleague, now));
        Assert.True((await policy.EvaluateAsync(marina, ownerAccess)).MayDeliver(control.Approval!));
        Sync(3, true);
        var rejoined = Client(colleague);
        Assert.Equal(anna.Consumer, rejoined.Consumer);
        Assert.Equal(Hidden, (await policy.EvaluateAsync(anna, employeeAccess)).Visibility);
        Assert.Equal(Requestable, (await policy.EvaluateAsync(rejoined, employeeAccess)).Visibility);
        Assert.Equal(Hidden, (await policy.EvaluateAsync(rejoined, employeeAccess with { Assignments = [personal] })).Visibility);
    }

    [Fact]
    public async Task SurvivingPathMustHaveBeenEligibleAtApproval()
    {
        var both = await Approved(anna, team, department);
        var one = await Approved(anna, team);
        Sync(2, false);
        Assert.True((await policy.EvaluateAsync(anna, both)).MayDispatch);
        Assert.Equal(Hidden, (await policy.EvaluateAsync(anna, one)).Visibility);
        Assert.Equal(Requestable, (await policy.EvaluateAsync(anna, one with { Assignments = [department] })).Visibility);
        Sync(3, true);
        Assert.Equal(Requestable, (await policy.EvaluateAsync(anna, one)).Visibility);
        Assert.True((await policy.EvaluateAsync(anna, both)).MayDispatch);
        Assert.False((await policy.EvaluateAsync(anna, both with { Assignments = [team] })).MayDispatch);
    }

    [Fact]
    public async Task ActiveGrantIsScopedToConsentRevisionPublicationAndDefinition()
    {
        var view = await Approved(anna, team);
        var started = await policy.EvaluateAsync(anna, view);
        Assert.Null(await policy.CaptureApprovalAsync(anna, view));
        foreach (var invalid in new[]
        {
            view with { Consent = null }, view with { Consent = view.Consent! with { Revision = Guid.NewGuid() } },
            view with { Review = review with { Revision = Guid.NewGuid() } }, view with { Review = null },
            view with { Online = false }, view with { Assignments = [team, team] }, view with { Grant = null },
            view with { Assignments = [team with { Service = review.Service with { Server = McpServerId.New() } }] },
            view with { Assignments = [team with { ExpiresAt = now }] },
            view with { Assignments = [team with { Id = Guid.NewGuid() }] }
        })
        {
            var current = await policy.EvaluateAsync(anna, invalid);
            Assert.False(current.MayDispatch);
            Assert.False(current.MayDeliver(started.Approval!));
        }
        var replacement = await Approved(anna, team);
        Assert.False((await policy.EvaluateAsync(anna, replacement)).MayDeliver(started.Approval!));
        view.Grant!.Status = GrantStatus.Revoked;
        Assert.Equal(Requestable, (await policy.EvaluateAsync(anna, view)).Visibility);
        server.IsAsserted = false;
        Assert.Equal(Hidden, (await policy.EvaluateAsync(anna, replacement)).Visibility);
        server.IsAsserted = true;
        server.LaunchCommand = "changed-fixture";
        Assert.Equal(Hidden, (await policy.EvaluateAsync(anna, replacement)).Visibility);
    }

    [Fact]
    public async Task ConsentAndAssignmentUseOneTimeAfterMembershipResolution()
    {
        // A mixed-time decision could accept an assignment already expired at the
        // instant used to accept the consent, or expose a stale catalog entry.
        var until = now.AddMinutes(1);
        var pending = Pending(anna, team with { ExpiresAt = until });
        var advancing = new AdvancingClock(until.AddTicks(-1));
        var checks = new SharedServiceAccess(this, advancing);
        var binding = await checks.CaptureApprovalAsync(anna, pending);
        Assert.NotNull(binding);
        Assert.Equal(1, advancing.Reads);
        var decision = await checks.EvaluateAsync(anna, pending with { Binding = binding });
        Assert.Equal(Hidden, decision.Visibility);
        Assert.False(decision.MayDispatch);
        Assert.Equal(2, advancing.Reads);
    }

    private sealed class AdvancingClock(DateTimeOffset start) : TimeProvider
    {
        internal int Reads { get; private set; }
        public override DateTimeOffset GetUtcNow() => start.AddTicks(Reads++);
    }

    [Fact]
    public async Task RecheckExpiryAndDirectoryFreshnessWithoutAnyChangeNotifications()
    {
        var access = await Approved(anna, team);
        now = now.AddMinutes(10);
        Assert.Equal(Requestable, (await policy.EvaluateAsync(anna, access)).Visibility);
        now = now.AddMinutes(5);
        Assert.Equal(Hidden, (await policy.EvaluateAsync(anna, access)).Visibility);
    }
}
