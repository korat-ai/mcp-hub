using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Oauth;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public Task ToolObservationRegistrationRequiresEmployeeEntryAndExplicitOptIn(string? optIn, bool expected) =>
        WithRegisteredDeploymentAsync(async (start, _) =>
        {
            await using var closed = await start();
            await using (var scope = closed.Services.CreateAsyncScope())
            {
                var services = scope.ServiceProvider;
                Assert.Null(services.GetService<MemberEntryPilot>());
                Assert.Null(services.GetService<MemberAuthorizationIssuer>());
                Assert.False(services.GetService<IMemberServicePolicy>() is MemberServicePolicy);
                Assert.Null(services.GetService<MemberToolObserver>());
                Assert.Null(services.GetService<MemberToolStreams>());
            }

            await using var pilot = await start(pilot: settings =>
                SetPilot(settings, Guid.NewGuid(), "synthetic-space", "synthetic-source", Guid.NewGuid()));
            Assert.NotNull(pilot.Services.GetService<MemberEntryPilot>());
            var policy = Assert.IsType<MemberServicePolicy>(pilot.Services.GetRequiredService<IMemberServicePolicy>());
            var observer = pilot.Services.GetService<MemberToolObserver>();
            Assert.Equal(expected, observer is not null);
            Assert.Equal(expected, pilot.Services.GetService<MemberToolStreams>() is not null);
            Assert.Same(observer, policy.ToolObserver);
            AssertNoClusterCalls(closed);
            AssertNoClusterCalls(pilot);
        }, configureStartup: settings =>
        {
            if (optIn is not null) settings["Organizations:MemberToolObservationsEnabled"] = optIn;
        });

    [Fact]
    public Task ToolObservationReportsApprovedLocalProfileAsUnsupportedWithoutAccessChanges()
    {
        var id = SessionId.New();
        return WithLocalProfileActivationAsync(async (_, services, clock, key, profile, _) =>
        {
            var attempt = await OpenPublisherAttemptAsync(services, clock, key, profile, id);
            await using var witness = await attempt.Databases.CreateDbContextAsync();
            await using var scope = services.CreateAsyncScope();
            var publications = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var live = Assert.IsType<MemberServiceSnapshot>(await publications.ResolveServiceAsync(key, null, default));
            Assert.Equal("localProfile", live.Binding.Mode);
            var session = attempt.Session;
            Assert.Equal(SessionStatus.Active, session.Status);
            Assert.True(Assert.IsType<Func<bool>>(await attempt.CheckAsync())());
            var pin = Assert.IsType<MemberServicePin>(MemberServicePolicy.Pin(live));
            var observation = new MemberToolScope(pin, session.ConsumerId, session.Id.Value, Guid.NewGuid());
            var observer = new MemberToolObserver(services.GetRequiredService<IServiceScopeFactory>());
            var before = await CaptureLiveBindingStoreAsync(witness);
            Assert.False(await witness.Set<MemberToolObservation>().AnyAsync());

            Assert.Equal(MemberToolReading.Unsupported, await observer.BeginAsync(observation, default));
            Assert.Equal(MemberToolReading.Unsupported, await observer.ReadAsync(observation, default));

            Assert.False(await witness.Set<MemberToolObservation>().AnyAsync());
            Assert.Equal(before, await CaptureLiveBindingStoreAsync(witness));
            Assert.True(Assert.IsType<Func<bool>>(await attempt.CheckAsync())());
            Assert.NotNull(await MemberSessionReceipt.ReadActiveSessionAsync(witness, id.Value, default));
            await attempt.CloseAsync();
        }, id);
    }
}
