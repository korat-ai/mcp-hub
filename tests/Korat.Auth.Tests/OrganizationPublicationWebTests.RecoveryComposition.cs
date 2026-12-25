using Korat.Cloud.Gateways;
using Korat.Cloud.Maintenance;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Oauth;
using Korat.Cloud.Web.Spaces;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(null, false, false)]
    [InlineData(null, true, false)]
    [InlineData("false", true, false)]
    [InlineData("true", false, true)]
    [InlineData("true", true, true)]
    public async Task MemberRecoveryWorkerRegistrationIsIndependentOfOtherMemberFeatures(
        string? recovery, bool otherFeatures, bool expected)
    {
        var settings = new Dictionary<string, string?>();
        if (recovery is not null)
            settings["Organizations:MemberRecoveryEnabled"] = recovery;
        if (otherFeatures)
        {
            settings["Organizations:MemberExpiryEnabled"] = "true";
            settings[MemberConsentWorkflow.EnabledKey] = "true";
            settings[MemberConsentWorkflow.RequestsEnabledKey] = "true";
        }
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        if (otherFeatures)
            services.AddOpenIddict().AddServer(MemberAuthorizationIssuer.AddTo);
        MemberExpiryService.Register(services, configuration);
        MemberInvalidationService.Register(services, configuration);
        await using var provider = services.BuildServiceProvider(validateScopes: true);

        var hosted = provider.GetServices<IHostedService>().ToArray();
        Assert.Equal(expected ? 1 : 0, hosted.OfType<MemberInvalidationService>().Count());
        Assert.Equal(otherFeatures ? 1 : 0, hosted.OfType<MemberExpiryService>().Count());
        Assert.Equal(otherFeatures, services.Any(s => s.ServiceType == typeof(MemberAuthorizationIssuer)));
    }

    [Fact]
    public Task MemberRecoveryWorkerProductionServicesProcessAndCheckpointAPendingPage() =>
        WithWithdrawnServiceAsync(async (databases, pin, consumer, businessClock) =>
        {
            const string handle = "synthetic-recovery-handle";
            var registry = RecoveryRegistry();
            await registry.RegisterAsync(handle);
            var terminated = new List<MemberServicePin>();
            var aggregator = InvalidationFake<ISpaceMcpAggregatorGrain>((method, args) =>
            {
                if (method.Name == nameof(ISpaceMcpAggregatorGrain.GetBindingAsync))
                    return Task.FromResult<SpaceMcpBinding?>(new(consumer, pin.SpaceId) { Member = pin });
                if (method.Name == nameof(ISpaceMcpAggregatorGrain.TerminateMemberAsync))
                {
                    terminated.Add(Assert.IsType<MemberServicePin>(args![0]));
                    return Task.FromResult(true);
                }
                throw new NotSupportedException(method.Name);
            });
            var cluster = InvalidationFake<IClusterClient>((method, args) =>
            {
                if (method.Name == "GetGrain" && method.IsGenericMethod)
                {
                    var grainType = method.GetGenericArguments().Single();
                    if (grainType == typeof(ISpaceMcpConsumerSessionsGrain) && Equals(args![0], consumer))
                        return registry;
                    if (grainType == typeof(ISpaceMcpAggregatorGrain) && Equals(args![0], handle))
                        return aggregator;
                }
                throw new NotSupportedException(method.Name);
            });

            var services = new ServiceCollection();
            services.AddLogging();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Organizations:MemberRecoveryEnabled"] = "true" }).Build();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddSingleton(businessClock);
            services.AddHttpContextAccessor();
            services.AddSingleton<IAuditLog, AuditLogger>();
            services.AddSingleton(databases);
            services.AddScoped<EfOrganizationSharing>();
            services.AddScoped<OrganizationPublications>();
            services.AddSingleton(cluster);
            services.AddSingleton(InvalidationFake<IMetadataRepository>((method, _) =>
                throw new NotSupportedException(method.Name)));
            services.AddSingleton<IRelayBackplane, NullRelayBackplane>();
            services.AddSingleton<ISessionRouteResolver, OrleansSessionRouteResolver>();
            services.AddSingleton<IMcpToolCallSink, OpenTelemetryToolCallSink>();
            services.AddSingleton<McpToolCallInspector>();
            services.AddSingleton<SessionRoutingTable>();
            services.AddSingleton<SessionTerminator>();
            MemberInvalidationService.Register(services, configuration);
            await using var provider = services.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateOnBuild = true,
                ValidateScopes = true
            });
            Assert.Single(provider.GetServices<IHostedService>().OfType<MemberInvalidationService>());
            await using var first = provider.CreateAsyncScope();
            await using var second = provider.CreateAsyncScope();
            var runner = first.ServiceProvider.GetRequiredService<MemberInvalidationRunner>();
            Assert.Same(runner, first.ServiceProvider.GetRequiredService<MemberInvalidationRunner>());
            Assert.NotSame(runner, second.ServiceProvider.GetRequiredService<MemberInvalidationRunner>());
            Assert.NotSame(first.ServiceProvider.GetRequiredService<MemberInvalidationQueue>(),
                second.ServiceProvider.GetRequiredService<MemberInvalidationQueue>());
            Assert.NotSame(first.ServiceProvider.GetRequiredService<MemberSessionInvalidation>(),
                second.ServiceProvider.GetRequiredService<MemberSessionInvalidation>());
            Assert.NotSame(first.ServiceProvider.GetRequiredService<OrganizationPublications>(),
                second.ServiceProvider.GetRequiredService<OrganizationPublications>());

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            var result = Assert.IsType<MemberInvalidationRunner.Turn>(await runner.RunOnceAsync(ct));
            Assert.Equal(pin.ActivationId, result.ActivationId);
            Assert.True(result.Saved);
            Assert.False(result.Page.Backend);
            Assert.Equal(0, result.Page.Unknown);
            Assert.Equal(1, result.Page.AggregatorMatches);
            Assert.Equal(pin, Assert.Single(terminated));

            await using var db = await databases.CreateDbContextAsync(ct);
            var saved = await db.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync(ct);
            Assert.Equal(pin.ActivationId, saved.ActivationId);
            Assert.Equal(result.OrganizationId, saved.OrganizationId);
            Assert.Null(saved.ClaimId);
            Assert.True(saved.RegistryDone);
            Assert.True(saved.BackendNext);
            Assert.False(saved.BackendDone);
        });
}
