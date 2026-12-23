using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Auth.Endpoints;
using Korat.Domain.Auth;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task EmployeeGrantReviewProfileAndReadRouteUseTheSameStartupSwitch(bool pilot, bool observe) =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            var boundary = DispatchProxy.Create<IClusterClient, ProfileReader>();
            var observer = new AdvanceLiveBindingClockOnCommit(clock);
            await using var app = await start(cluster: boundary, observer: observer,
                beforeEntry: host => host.MapAuthApiEndpoints(),
                pilot: pilot ? settings => SetPilot(settings, Guid.NewGuid(), "synthetic", "source", Guid.NewGuid()) : null);
            using var owner = await SignInAsync(app, "owner");
            await using var db = Database(app);
            ((ProfileReader)boundary).Profile = await db.Users.AsNoTracking().SingleAsync(u => u.Id == new UserId(owner.Id));

            var profile = await owner.Client.GetFromJsonAsync<JsonElement>("/api/auth/me");
            Assert.Equal(owner.Id.ToString("N"), profile.GetProperty("userId").GetString());
            var enabled = pilot && observe;
            Assert.Equal(enabled, profile.TryGetProperty("employeeGrantReviewEnabled", out var flag));
            var path = EmployeeGrantInventoryPath(owner);
            if (!enabled)
            {
                await AssertEmployeeGrantStatusAsync(owner.Client, path, NotFound);
                return;
            }

            Assert.True(flag.GetBoolean());
            clock.Now += OrganizationSsoProof.Lifetime - TimeSpan.FromSeconds(3);
            using var response = await owner.Client.GetAsync(path);
            response.EnsureSuccessStatusCode();
            var page = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.InRange(page.GetProperty("recheckAt").GetDateTimeOffset(), clock.Now, clock.Now.AddSeconds(3));
            observer.Armed = true;
            await AssertEmployeeGrantStatusAsync(owner.Client, path, Forbidden);
            Assert.False(observer.Armed);
        }, configureStartup: settings => settings["Organizations:MemberToolObservationsEnabled"] = observe.ToString());

    // The identity comes from the normal synthetic SSO flow. Permit only the
    // profile grain read for that exact account and reject any other RPC.
    public class ProfileReader : NoCluster
    {
        internal User? Profile { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "GetGrain" && targetMethod.ReturnType == typeof(IUserGrain) &&
                args?[0] is string id && Profile is { } user && id == user.Id.ToString())
            {
                var grain = Create<IUserGrain, ProfileReader>();
                ((ProfileReader)grain).Profile = user;
                return grain;
            }
            if (targetMethod?.Name == nameof(IUserGrain.GetAsync) && Profile is not null)
                return Task.FromResult(Profile);
            return base.Invoke(targetMethod, args);
        }
    }
}
