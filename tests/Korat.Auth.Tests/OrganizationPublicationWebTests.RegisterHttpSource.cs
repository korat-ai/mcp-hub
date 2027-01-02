using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Oauth;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Core.Internal;
using Orleans.Runtime;
using Orleans.Serialization;
using Orleans.TestingHost;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task OwnerRegistersHttpsServiceAndSubmitsItForIndependentReviewOnRunningHub() =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            // Use the same PostgreSQL repository for the web app and its grains.
            // The first space call occurs only after the web host has started.
            IMetadataRepository? repository = null;
            IDbContextFactory<KoratDbContext>? database = null;
            var activations = new SourceActivationProbe();
            var builder = new InProcessTestClusterBuilder(1);
            builder.Options.ConfigureFileLogging = false;
            builder.ConfigureHost(host => host.Services.AddSerializer(serializers =>
                serializers.AddJsonSerializer(isSupported: t => t.Namespace?.StartsWith("Korat") == true)));
            builder.ConfigureSilo((_, silo) => silo.ConfigureServices(services => services
                .AddSingleton<IIncomingGrainCallFilter>(activations)
                .AddSingleton<TimeProvider>(clock)
                .AddSingleton(_ => database ?? throw new InvalidOperationException("The web database is not ready."))
                .AddScoped<EfOrganizationSharing>()
                .AddHttpContextAccessor()
                .AddSingleton<IAuditLog, AuditLogger>()
                .AddScoped<OrganizationPublications>()
                .AddSingleton<IMetadataRepository>(_ => repository ??
                    throw new InvalidOperationException("The web repository is not ready."))));
            await using var cluster = builder.Build();
            await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
            await using var app = await start(cluster: cluster.Client, beforeEntry: host =>
            {
                repository = host.Services.GetRequiredService<IMetadataRepository>();
                database = host.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>();
                host.MapMcpServerEndpoints();
            });
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var recipient = await SignInAsync(app, "employee");
            using var otherOwner = await SignInAsync(app, "other-owner");
            var team = await EnableAsync(owner, "North");
            var review = await InviteAsync(owner, team, reviewer);
            var member = await InviteAsync(owner, team, recipient);
            Assert.Empty(Assert.Single((await ReadServicesAsync(owner)).Managed).Sources);

            var otherTeam = await EnableAsync(otherOwner, "South");
            Assert.NotEqual(activations.Attachments[team.SpaceId], activations.Attachments[otherTeam.SpaceId]);
            var otherServer = await RegisterAsync(otherOwner, "south");
            var otherManaged = Assert.Single((await ReadServicesAsync(otherOwner)).Managed);
            Assert.Equal(otherTeam.BindingId, otherManaged.BindingId);
            var otherSource = Assert.Single(otherManaged.Sources);
            Assert.Equal((otherServer, SourceName, "anonymousHttp"),
                (otherSource.ServerId, otherSource.Name, otherSource.Mode));
            Assert.NotEqual(Guid.Empty, otherSource.SourceRevision);
            Assert.Empty(Assert.Single((await ReadServicesAsync(owner)).Managed).Sources);

            var server = await RegisterAsync(owner, "north");
            Assert.NotEqual(otherServer, server);
            var grain = cluster.Client.GetGrain<IMcpServerGrain>(server);
            var original = await grain.GetAsync();
            Assert.Equal((server, SourceName, $"{SourceUrl}/north"),
                (original.Id.Value, original.DisplayName, original.RemoteUrl));
            var initial = activations.Reads[server];
            await grain.AsReference<IGrainManagementExtension>().DeactivateOnIdle();
            var restored = await grain.GetAsync();
            Assert.NotEqual(initial, activations.Reads[server]);
            Assert.Equal((original.Id, original.SpaceId, original.DisplayName, original.RemoteUrl),
                (restored.Id, restored.SpaceId, restored.DisplayName, restored.RemoteUrl));
            var south = await cluster.Client.GetGrain<IMcpServerGrain>(otherServer).GetAsync();
            Assert.NotEqual(restored.SpaceId, south.SpaceId);
            Assert.Equal($"{SourceUrl}/south", south.RemoteUrl);
            var managed = Assert.Single((await ReadServicesAsync(owner)).Managed);
            Assert.Equal(team.BindingId, managed.BindingId);
            var source = Assert.Single(managed.Sources);
            Assert.Equal((server, SourceName, "anonymousHttp"), (source.ServerId, source.Name, source.Mode));
            Assert.NotEqual(Guid.Empty, source.SourceRevision);
            Assert.NotEqual(otherSource.SourceRevision, source.SourceRevision);
            var selection = new Assign(owner.Id, Guid.NewGuid(), managed.BindingId,
                source.ServerId, source.SourceRevision, null, review, member);
            Assert.Equal(NotFound, await PostAsync(owner.Client, Services + "/assign", selection with
            {
                OperationId = Guid.NewGuid(), ServerId = otherSource.ServerId, SourceRevision = otherSource.SourceRevision
            }));
            Assert.Empty((await ReadServicesAsync(reviewer)).Work);
            var id = await SubmitAsync(owner, owner, selection);
            var pending = Assert.Single((await ReadServicesAsync(reviewer)).Work);
            Assert.Equal((id, source.SourceRevision, "pending", true),
                (pending.Id, pending.SourceRevision, pending.Status, pending.CanDecide));
            Assert.Empty((await ReadServicesAsync(recipient)).Catalog);
            Assert.Equal(NoContent, await ActAsync(reviewer, id, "approve"));
            Assert.Equal(new CatalogEntry(id, team.Name, SourceName, "anonymousHttp"),
                Assert.Single((await ReadServicesAsync(recipient)).Catalog));
            var untouched = await ReadServicesAsync(otherOwner);
            Assert.Empty(untouched.Catalog);
            await AssertListingDeniedAsync(otherOwner.Client, id);
            Assert.Equal(otherSource, Assert.Single(Assert.Single(untouched.Managed).Sources));
            var southReview = await InviteAsync(otherOwner, otherTeam, reviewer);
            var southMember = await InviteAsync(otherOwner, otherTeam, recipient);
            var second = await SubmitAsync(otherOwner, otherOwner,
                await AssignmentAsync(otherOwner, southReview, southMember));
            Assert.NotEqual(id, second);
            Assert.Equal(NoContent, await ActAsync(reviewer, second, "approve"));
            Assert.NotEqual(activations.Assignments[managed.BindingId], activations.Assignments[otherManaged.BindingId]);
            Assert.NotEqual(activations.Approvals[id], activations.Approvals[second]);
            var both = (await ReadServicesAsync(recipient)).Catalog;
            Assert.Equal(2, both.Length);
            Assert.Contains(new CatalogEntry(id, team.Name, SourceName, "anonymousHttp"), both);
            var southEntry = new CatalogEntry(second, otherTeam.Name, SourceName, "anonymousHttp");
            Assert.Contains(southEntry, both);
            Assert.Equal(NoContent, await ActAsync(owner, id, "withdraw"));
            Assert.Equal(southEntry, Assert.Single((await ReadServicesAsync(recipient)).Catalog));
            await AssertListingDeniedAsync(recipient.Client, id);
            await using var db = Database(app);
            await NoCredentialsAsync(db);

            static async Task<string> RegisterAsync(Account account, string path)
            {
                using var response = await account.Client.PostAsJsonAsync("/api/mcp-servers",
                    new { displayName = SourceName, remoteUrl = $"{SourceUrl}/{path}", authMode = "none" });
                Assert.Equal(OK, response.StatusCode);
                var created = await response.Content.ReadFromJsonAsync<JsonElement>();
                var serverId = created.GetProperty("id").GetString();
                Assert.False(string.IsNullOrWhiteSpace(serverId));
                return serverId;
            }
        }, useSpaceSharingGrain: true, configureServices: services =>
        {
            // Anonymous registration must not fetch the URL or process credentials.
            services.AddSingleton(InvalidationFake<IOutboundHttpClientFactory>((m, _) =>
                throw new InvalidOperationException(m.Name)));
            services.AddSingleton(InvalidationFake<IEnvelopeCrypto>((m, _) =>
                throw new InvalidOperationException(m.Name)));
            services.AddSingleton<McpOAuthDiscoveryService>();
            services.AddSingleton<McpOAuthClientRegistrar>();
            services.AddSingleton<SessionTerminator>(_ => throw new InvalidOperationException("Unexpected session teardown."));
        });

    private sealed class SourceActivationProbe : IIncomingGrainCallFilter
    {
        public ConcurrentDictionary<string, ActivationId> Reads { get; } = new();
        public ConcurrentDictionary<string, ActivationId> Attachments { get; } = new();
        public ConcurrentDictionary<Guid, ActivationId> Assignments { get; } = new();
        public ConcurrentDictionary<Guid, ActivationId> Approvals { get; } = new();

        public Task Invoke(IIncomingGrainCallContext context)
        {
            if (context.Grain is IPublicationAssignmentGrain assignment &&
                context.InterfaceMethod?.Name == nameof(IPublicationAssignmentGrain.AssignAsync))
                Assignments[assignment.GetPrimaryKey()] = context.TargetContext.ActivationId;
            if (context.Grain is IPublicationGrain publication &&
                context.InterfaceMethod?.Name == nameof(IPublicationGrain.ApproveAsync))
                Approvals[publication.GetPrimaryKey()] = context.TargetContext.ActivationId;
            if (context.Grain is ISpaceSharingGrain space &&
                context.InterfaceMethod?.Name == nameof(ISpaceSharingGrain.EnableAsync))
                Attachments[space.GetPrimaryKeyString()] = context.TargetContext.ActivationId;
            if (context.Grain is IMcpServerGrain server &&
                context.InterfaceMethod?.Name == nameof(IMcpServerGrain.GetAsync))
                Reads[server.GetPrimaryKeyString()] = context.TargetContext.ActivationId;
            return context.Invoke();
        }
    }
}
