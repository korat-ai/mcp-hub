using System.Collections.Immutable;
using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Entities;
using Korat.Domain.Organizations;
using static Korat.Cloud.Mcp.Space.PublicationPermission;
using static Korat.Cloud.Mcp.Space.PublicationVerdict;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed class PublicationReviewTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewedServiceNeedsSeparateGrantAndConsent(bool http)
    {
        var fixture = new Fixture(http);
        Assert.Equal(ServiceVisibility.Hidden, (await fixture.EvaluateAsync(null)).Visibility);
        var pending = await fixture.SubmitAsync();
        Assert.Equal(ServiceVisibility.Hidden, (await fixture.EvaluateAsync(pending)).Visibility);

        var rejected = await fixture.DecideAsync(pending, Reject);
        Assert.Equal(ServiceVisibility.Hidden, (await fixture.EvaluateAsync(rejected)).Visibility);
        Assert.Null(await fixture.TryDecideAsync(rejected, Approve));

        var candidate = await fixture.SubmitAsync();
        var approved = await fixture.DecideAsync(candidate, Approve);
        Assert.Same(approved, await fixture.DecideAsync(approved, Approve));
        Assert.Null(await fixture.TryDecideAsync(approved, Reject));
        Assert.Null(await fixture.Policy.DecideAsync(fixture.Reviewer, pending.Candidate.Revision,
            Approve, candidate, fixture.Source, fixture.Server, fixture.Assignments));

        var requestable = await fixture.ReconcileAsync(approved);
        var noGrant = await fixture.Access.EvaluateAsync(fixture.Consumer, requestable);
        Assert.Equal(ServiceVisibility.Requestable, noGrant.Visibility);
        Assert.False(noGrant.MayDispatch);
        Assert.Null(requestable.Grant);
        Assert.Null(requestable.Consent);
        Assert.Null(requestable.Binding);
        Assert.Equal(approved.Candidate.Revision, requestable.Review!.Revision);

        var grant = await fixture.GrantAccessAsync(requestable);
        Assert.True((await fixture.Access.EvaluateAsync(fixture.Consumer, grant)).MayDispatch);
        Assert.Equal(ServiceVisibility.Hidden, (await fixture.Access.EvaluateAsync(
            fixture.Consumer with { Space = SpaceId.New() }, grant)).Visibility);
        var next = await fixture.DecideAsync(await fixture.SubmitAsync(), Approve);
        var oldGrant = await fixture.ReconcileAsync(next, grant);
        Assert.Equal(ServiceVisibility.Requestable, (await fixture.Access.EvaluateAsync(fixture.Consumer, oldGrant)).Visibility);
    }

    [Fact]
    public async Task AdministrationSelfReviewAndOtherScopesConferNoReviewAuthority()
    {
        var fixture = new Fixture(false);
        var pending = await fixture.SubmitAsync();
        fixture.Drop(fixture.Reviewer, Review);
        fixture.Permit(fixture.Reviewer, Publish);
        fixture.Permit(fixture.Reviewer, Review, fixture.Source.Service with { Space = SpaceId.New() });
        fixture.Permit(fixture.Reviewer, Review, fixture.Source.Service with { Server = McpServerId.New() });
        var foreignReviewer = fixture.Reviewer with { Organization = OrganizationId.New() };
        fixture.Permit(foreignReviewer, Review);
        var staleReviewer = fixture.Reviewer with { Generation = fixture.Reviewer.Generation + 1 };
        fixture.Permit(staleReviewer, Review);
        fixture.Permit(fixture.Publisher, Review);
        fixture.Permit(fixture.Consumer.Session, Publish);
        Assert.True((await fixture.ResolveAsync(fixture.Reviewer))!.Administrator);

        foreach (var reviewer in new[] { fixture.Reviewer, fixture.Publisher, staleReviewer, foreignReviewer })
        {
            Assert.Null(await fixture.Policy.DecideAsync(reviewer, pending.Candidate.Revision, Approve,
                pending, fixture.Source, fixture.Server, fixture.Assignments));
        }
        Assert.Null(await fixture.Policy.SubmitAsync(fixture.Consumer.Session, fixture.Source,
            fixture.Server, fixture.Assignments));
        fixture.Drop(fixture.Publisher, Publish);
        Assert.Null(await fixture.Policy.SubmitAsync(fixture.Publisher, fixture.Source, fixture.Server, fixture.Assignments));
        fixture.Permit(fixture.Reviewer, Review);
        fixture.Permit(fixture.Publisher, Publish);
        Assert.Null(await fixture.Policy.DecideAsync(fixture.Reviewer, pending.Candidate.Revision, Approve,
            pending, fixture.Source, fixture.Server, fixture.Assignments));
        Assert.NotNull((await fixture.DecideAsync(await fixture.SubmitAsync(), Approve)).Decision);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefinitionRuntimeIdentityAudienceAndPolicyChangesNeedNewApproval(bool http)
    {
        var fixture = new Fixture(http);
        var pending = await fixture.SubmitAsync();
        var approved = await fixture.DecideAsync(pending, Approve);
        var original = await fixture.GrantAccessAsync(await fixture.ReconcileAsync(approved));
        var started = await fixture.Access.EvaluateAsync(fixture.Consumer, original);
        Assert.True(started.MayDispatch);

        var audience = fixture.Assignments.Single();
        foreach (var assignments in new ImmutableArray<ServiceAssignment>[]
        {
            [], [audience, audience], [audience with { Id = Guid.NewGuid() }],
            [audience with { ExpiresAt = audience.ExpiresAt.AddMinutes(1) }],
            [audience with { Audience = new AssignedGroup(Guid.NewGuid()) }],
            [audience with { Service = audience.Service with { Space = SpaceId.New() } }],
            [audience, audience with { Id = Guid.NewGuid(), Audience = new AssignedGroup(Guid.NewGuid()) }]
        })
        {
            var view = original with { Assignments = assignments };
            Assert.Equal(ServiceVisibility.Hidden, (await fixture.EvaluateAsync(approved, view)).Visibility);
            Assert.Null(await fixture.Policy.DecideAsync(fixture.Reviewer, pending.Candidate.Revision, Approve,
                pending, fixture.Source, fixture.Server, assignments));
        }

        var publisher = fixture.Source.Publisher;
        var source = fixture.Source;
        foreach (var change in new[]
        {
            source with { Identity = source.Identity with { Binding = Guid.NewGuid() } },
            source with { Identity = source.Identity with { Binding = Guid.Empty } },
            source with { PolicyRevision = Guid.NewGuid() },
            source with { DefinitionRevision = Guid.NewGuid() },
            source with { Publisher = fixture.Reviewer },
            source with { Publisher = publisher with { Generation = publisher.Generation + 1 } },
            source with { Service = source.Service with { Organization = OrganizationId.New() } },
            source with { Service = source.Service with { Space = SpaceId.New() } }
        })
        {
            Assert.Null((await fixture.Policy.ReconcileAsync(approved, change, original)).Review);
            Assert.Null(await fixture.Policy.DecideAsync(fixture.Reviewer, pending.Candidate.Revision, Approve,
                pending, change, fixture.Server, fixture.Assignments));
        }

        fixture.BeforePermissionRead = () =>
        {
            if (http) fixture.Server.RemoteUrl = "https://synthetic.invalid/changed";
            else fixture.Server.LaunchArguments = "changed";
        };
        Assert.Null(await fixture.Policy.DecideAsync(fixture.Reviewer, pending.Candidate.Revision, Approve,
            pending, fixture.Source, fixture.Server, fixture.Assignments));
        fixture.BeforePermissionRead = null;
        var stopped = await fixture.EvaluateAsync(approved, original);
        Assert.Equal(ServiceVisibility.Hidden, stopped.Visibility);
        Assert.False(stopped.MayDeliver(started.Approval!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewSurvivesOfflineButCannotBypassDisableRetirementOrDeletion(bool http)
    {
        var fixture = new Fixture(http);
        var approved = await fixture.DecideAsync(await fixture.SubmitAsync(), Approve);
        var granted = await fixture.GrantAccessAsync(await fixture.ReconcileAsync(approved));
        var offline = await fixture.EvaluateAsync(approved, granted with { Online = false });
        Assert.Equal(ServiceVisibility.Granted, offline.Visibility);
        Assert.False(offline.MayDispatch);

        fixture.Server.Status = McpServerStatus.Disabled;
        Assert.Equal(ServiceVisibility.Hidden, (await fixture.EvaluateAsync(approved, granted)).Visibility);
        fixture.Server.Status = McpServerStatus.Published;
        fixture.Server.IsAsserted = false;
        Assert.Equal(ServiceVisibility.Hidden, (await fixture.EvaluateAsync(approved, granted)).Visibility);
        fixture.Server.IsAsserted = true;
        Assert.Null((await fixture.Policy.ReconcileAsync(approved, null, granted)).Review);
        // A new registration can present the same bytes after deletion. Its new
        // source revision is still distinct from the one the reviewer saw.
        var recreated = fixture.Source with { DefinitionRevision = Guid.NewGuid() };
        Assert.Null((await fixture.Policy.ReconcileAsync(approved, recreated, granted)).Review);
    }

    [Fact]
    public async Task DepartureAndReviewPermissionRevocationLeaveUnrelatedServiceWorking()
    {
        var fixture = new Fixture(false);
        var control = fixture.AddService(true, fixture.Consumer.Session);
        var pending = await fixture.SubmitAsync();
        var approved = await fixture.DecideAsync(pending, Approve);
        var approvedControl = await control.DecideAsync(await control.SubmitAsync(), Approve);
        var original = await fixture.GrantAccessAsync(await fixture.ReconcileAsync(approved));
        var controlGrant = await control.GrantAccessAsync(await control.ReconcileAsync(approvedControl));

        fixture.Drop(fixture.Reviewer, Review);
        Assert.Equal(ServiceVisibility.Hidden, (await fixture.EvaluateAsync(approved, original)).Visibility);
        Assert.Null(await fixture.Policy.DecideAsync(fixture.Reviewer, pending.Candidate.Revision, Approve,
            pending, fixture.Source, fixture.Server, fixture.Assignments));
        fixture.Permit(fixture.Reviewer, Review);
        Assert.Equal(ServiceVisibility.Hidden, (await fixture.EvaluateAsync(approved, original)).Visibility);
        var replacement = await fixture.DecideAsync(await fixture.SubmitAsync(), Approve);
        Assert.Equal(ServiceVisibility.Requestable, (await fixture.EvaluateAsync(replacement, original)).Visibility);

        fixture.SuspendPublisher();
        Assert.Equal(ServiceVisibility.Hidden, (await fixture.EvaluateAsync(replacement, original)).Visibility);
        Assert.Null(await fixture.Policy.SubmitAsync(fixture.Publisher, fixture.Source, fixture.Server, fixture.Assignments));
        fixture.RejoinMembers();
        Assert.Equal(ServiceVisibility.Hidden, (await fixture.EvaluateAsync(replacement, original)).Visibility);
        Assert.True((await control.EvaluateAsync(approvedControl, controlGrant)).MayDispatch);
    }

    [Fact]
    public async Task RejoinedReviewerCannotReactivateAnEarlierDecision()
    {
        var fixture = new Fixture(false);
        var reviewer = fixture.Consumer.Session;
        fixture.Permit(reviewer, Review);
        var pending = await fixture.SubmitAsync();
        var approval = await fixture.Policy.DecideAsync(reviewer, pending.Candidate.Revision, Approve,
            pending, fixture.Source, fixture.Server, fixture.Assignments);
        Assert.NotNull((await fixture.ReconcileAsync(approval)).Review);
        fixture.Suspend("consumer");
        Assert.Null((await fixture.ReconcileAsync(approval)).Review);
        fixture.RejoinMembers();
        Assert.Null((await fixture.ReconcileAsync(approval)).Review);
        Assert.Null(await fixture.Policy.DecideAsync(reviewer, pending.Candidate.Revision, Approve,
            pending, fixture.Source, fixture.Server, fixture.Assignments));
    }

    [Fact]
    public async Task ApprovalMatchesTheAssignmentSetRegardlessOfReadOrder()
    {
        var fixture = new Fixture(false);
        var second = fixture.Assignments[0] with { Id = Guid.NewGuid(), Audience = new AssignedGroup(Guid.NewGuid()) };
        var assignments = fixture.Assignments.Add(second);
        var candidate = await fixture.Policy.SubmitAsync(fixture.Publisher, fixture.Source, fixture.Server, assignments);
        Assert.NotNull(candidate);
        var approval = await fixture.Policy.DecideAsync(fixture.Reviewer, candidate.Candidate.Revision, Approve,
            candidate, fixture.Source, fixture.Server, [second, fixture.Assignments[0]]);
        var view = (await fixture.ReconcileAsync(null)) with { Assignments = assignments };
        Assert.Equal(ServiceVisibility.Requestable, (await fixture.EvaluateAsync(approval, view)).Visibility);
    }

    [Fact]
    public async Task ReviewStoresOnlyOpaqueBindingsAndRejectsAmbiguousDefinitions()
    {
        var fixture = new Fixture(false);
        fixture.Server.LaunchCommand = "fixture";
        fixture.Server.LaunchArguments = "synthetic-secret-argument";
        fixture.Server.SecretHint = "synthetic-secret-hint";
        var review = await fixture.DecideAsync(await fixture.SubmitAsync(), Approve);
        var stored = JsonSerializer.Serialize(review);
        Assert.DoesNotContain("synthetic-secret-argument", stored);
        Assert.DoesNotContain("synthetic-secret-hint", stored);

        fixture.Server.LaunchArguments = "fixture\u001fargument";
        Assert.Null(await fixture.Policy.SubmitAsync(fixture.Publisher, fixture.Source, fixture.Server, fixture.Assignments));
        var http = new Fixture(true);
        var httpReview = await http.DecideAsync(await http.SubmitAsync(), Approve);
        Assert.DoesNotContain(http.Server.RemoteUrl!, JsonSerializer.Serialize(httpReview));
        http.Server.SecretHint = "same-principal-rotation";
        Assert.Equal(ServiceVisibility.Requestable, (await http.EvaluateAsync(httpReview)).Visibility);
        var wrongMode = http.Source with { Identity = new(PublicationIdentityMode.LocalProfile, Guid.NewGuid()) };
        Assert.Null(await http.Policy.SubmitAsync(http.Publisher, wrongMode, http.Server, http.Assignments));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangedAuthorityDuringReviewCannotReturnAnApprovedRoute(bool suspend)
    {
        var fixture = new Fixture(false);
        var approved = await fixture.DecideAsync(await fixture.SubmitAsync(), Approve);
        var granted = await fixture.GrantAccessAsync(await fixture.ReconcileAsync(approved));
        var reads = 0;
        fixture.BeforePermissionRead = () =>
        {
            if (++reads != 2) return;
            if (suspend) fixture.SuspendPublisher();
            else fixture.Drop(fixture.Publisher, Publish);
        };

        Assert.Equal(ServiceVisibility.Hidden, (await fixture.EvaluateAsync(approved, granted)).Visibility);
        Assert.False((await fixture.EvaluateAsync(approved, granted)).MayDispatch);
    }

    private sealed class Fixture : TimeProvider, IOrganizationMembershipReader, IPublicationPermissions
    {
        private readonly DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1800000000);
        private readonly DirectorySource connector;
        private readonly LinkedIdentity publisher = new(UserId.New(), "synthetic-issuer", "publisher");
        private readonly LinkedIdentity colleague = new(UserId.New(), "synthetic-issuer", "consumer");
        private readonly Fixture directoryOwner;
        private readonly Dictionary<(OrganizationSession, SharedService, PublicationPermission), Guid> permissions = [];
        private OrganizationDirectory directory;

        public readonly McpServer Server;
        public readonly PublicationSource Source;
        public readonly PublicationReviewPolicy Policy;
        public readonly SharedServiceAccess Access;
        public readonly OrganizationSession Reviewer;
        public readonly MemberClient Consumer;
        public readonly ImmutableArray<ServiceAssignment> Assignments;
        public OrganizationSession Publisher => Source.Publisher;
        public Action? BeforePermissionRead { get; set; }

        public Fixture(bool http)
        {
            connector = new(OrganizationId.New(), Guid.NewGuid());
            var reviewer = new LinkedIdentity(UserId.New(), "synthetic-issuer", "reviewer");
            directory = OrganizationDirectory.Create(new(connector, reviewer.Issuer, TimeSpan.FromMinutes(15)), reviewer);
            directoryOwner = this;
            Sync(1);
            Reviewer = directory.SignIn(reviewer, now)!;
            Server = NewServer(http);
            Source = NewSource(Server, directory.SignIn(publisher, now)!);
            Consumer = new(directory.SignIn(colleague, now)!, Server.SpaceId, "synthetic-client");
            Assignments = [NewAssignment()];
            Policy = new(this, this);
            Access = new(this, this);
            Permit(Publisher, Publish);
            Permit(Reviewer, Review);
        }

        private Fixture(bool http, Fixture parent, OrganizationSession publisherSession)
        {
            connector = parent.connector;
            directory = parent.directory;
            directoryOwner = parent;
            Reviewer = parent.Reviewer;
            Server = NewServer(http);
            Source = NewSource(Server, publisherSession);
            Consumer = parent.Consumer with { Space = Server.SpaceId };
            Assignments = [NewAssignment()];
            Policy = new(this, this);
            Access = new(this, this);
            Permit(Publisher, Publish);
            Permit(Reviewer, Review);
        }

        public override DateTimeOffset GetUtcNow() => now;
        public Task<OrganizationMember?> ResolveAsync(OrganizationSession actor, CancellationToken ct = default) =>
            Task.FromResult(directoryOwner.directory.Resolve(actor, now));

        public Task<Guid?> ResolveAsync(OrganizationSession actor, SharedService service,
            PublicationPermission permission, CancellationToken ct)
        {
            BeforePermissionRead?.Invoke();
            return Task.FromResult(permissions.TryGetValue((actor, service, permission), out var id) ? (Guid?)id : null);
        }

        private long permissionsRevision = 1;
        public Task<AuthorityRevision> RevisionAsync(SharedService service, CancellationToken ct) =>
            Task.FromResult(service == Source.Service
                ? new AuthorityRevision(directoryOwner.directory.PolicyRevision, permissionsRevision) : default);

        public void Permit(OrganizationSession actor, PublicationPermission permission, SharedService? service = null)
        {
            permissions[(actor, service ?? Source.Service, permission)] = Guid.NewGuid();
            permissionsRevision++;
        }

        public void Drop(OrganizationSession actor, PublicationPermission permission)
        {
            if (permissions.Remove((actor, Source.Service, permission))) permissionsRevision++;
        }

        public Fixture AddService(bool http, OrganizationSession publisherSession) => new(http, this, publisherSession);

        public void SuspendPublisher() => Suspend("publisher");

        public void Suspend(string objectId) =>
            directory = directory.Apply(new SuspendDirectoryObject(connector, 2, objectId), now);

        public void RejoinMembers() => Sync(3);

        public async Task<PublicationReview> SubmitAsync()
        {
            var pending = await Policy.SubmitAsync(Publisher, Source, Server, Assignments);
            return Assert.IsType<PublicationReview>(pending);
        }

        public Task<PublicationReview?> TryDecideAsync(PublicationReview review, PublicationVerdict verdict) =>
            Policy.DecideAsync(Reviewer, review.Candidate.Revision, verdict, review, Source, Server, Assignments);

        public async Task<PublicationReview> DecideAsync(PublicationReview review, PublicationVerdict verdict) =>
            Assert.IsType<PublicationReview>(await TryDecideAsync(review, verdict));

        public Task<ServicePolicyView> ReconcileAsync(PublicationReview? review, ServicePolicyView? view = null) =>
            Policy.ReconcileAsync(review, Source, view ?? new(Server, null, true, Assignments, null, null, null));

        public async Task<ServiceDecision> EvaluateAsync(PublicationReview? review, ServicePolicyView? view = null) =>
            await Access.EvaluateAsync(Consumer, await ReconcileAsync(review, view));

        public async Task<ServicePolicyView> GrantAccessAsync(ServicePolicyView reviewed)
        {
            var grant = new Grant
            {
                Id = GrantId.New(),
                ConsumerId = Consumer.Consumer,
                McpServerId = Server.Id,
                SpaceId = Server.SpaceId,
                ApprovedDefinitionDigest = reviewed.Review!.ApprovedDigest,
                ApprovedAt = now,
                ApprovedByUserId = Publisher.User
            };
            var installed = reviewed with { Consent = new(Consumer, Guid.NewGuid(), now.AddMinutes(5)), Grant = grant };
            var binding = await Access.CaptureApprovalAsync(Consumer, installed);
            Assert.NotNull(binding);
            return installed with { Binding = binding };
        }

        private void Sync(long revision)
        {
            var page = new DirectoryPage(connector, revision, 1, 1,
                [new("publisher", publisher, null, [], true), new("consumer", colleague, null, [], true)]);
            directory = directory.Apply(new ReconcileDirectory(connector, revision, now, [], [], [page]), now);
        }

        private ServiceAssignment NewAssignment() =>
            new(Guid.NewGuid(), Source.Service, new AssignedAccount(Consumer.Session.User, Consumer.Session.Generation),
                now.AddMinutes(10));

        private PublicationSource NewSource(McpServer server, OrganizationSession publisherSession) =>
            new(new(connector.Organization, server.SpaceId, server.Id), publisherSession, Guid.NewGuid(), Guid.NewGuid(),
                new(McpServerTransports.IsHttpCloud(server.Transport)
                    ? PublicationIdentityMode.HttpPrincipal
                    : PublicationIdentityMode.LocalProfile, Guid.NewGuid()));

        private static McpServer NewServer(bool http) => http
            ? new()
            {
                Id = McpServerId.New(), SpaceId = SpaceId.New(), Transport = McpServerTransports.HttpCloud,
                RemoteUrl = "https://synthetic.invalid/runbooks", AuthMode = McpServerAuthModes.Bearer
            }
            : new()
            {
                Id = McpServerId.New(), SpaceId = SpaceId.New(), PublisherNodeId = NodeId.New(), LaunchCommand = "fixture"
            };
    }
}
