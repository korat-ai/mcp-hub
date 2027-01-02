using System.Collections.Concurrent;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orleans;
using Orleans.Hosting;
using Orleans.Runtime;
using Orleans.Serialization;
using Orleans.TestingHost;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static Task WithConfirmationActorAsync(
        Func<WebApplication, IClusterClient, ConfirmationActorProbe, Task> run, ConfirmationPlanGate? gate = null) =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            IDbContextFactory<KoratDbContext>? database = null;
            var probe = new ConfirmationActorProbe();
            var builder = new InProcessTestClusterBuilder(1);
            builder.Options.ConfigureFileLogging = false;
            builder.ConfigureHost(host => host.Services.AddSerializer(serializers =>
                serializers.AddJsonSerializer(isSupported: type => type.Namespace?.StartsWith("Korat") == true)));
            builder.ConfigureSilo((_, silo) => silo.ConfigureServices(services => services
                .AddSingleton<IIncomingGrainCallFilter>(probe)
                .AddSingleton<TimeProvider>(clock)
                .AddSingleton(_ => database ?? throw new InvalidOperationException("The web database is not ready."))));
            await using var cluster = builder.Build();
            await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
            await using var app = await start(true, cluster.Client, beforeEntry: host =>
                database = host.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            await run(app, cluster.Client, probe);
        }, configureServices: services =>
        {
            // RegisteredHost appends the local binding after the application registrations.
            // Remove only that override. A missing registration in the web entry must fail here.
            services.Remove(services.Last(d => d.ServiceType == typeof(MemberConfirmationCommands)));
            var production = Assert.Single(services, d => d.ServiceType == typeof(MemberConfirmationCommands));
            if (gate is null) return;
            var factory = production.ImplementationFactory!;
            services.RemoveAll<MemberConfirmationCommands>().AddScoped<MemberConfirmationCommands>(provider =>
            {
                var prepare = (MemberConfirmationCommands)factory(provider);
                return async (confirmation, ct) =>
                {
                    var plan = await prepare(confirmation, ct);
                    if (plan is not null) await gate.WaitAsync(ct);
                    return plan;
                };
            });
        });

    private sealed record ConfirmationActorCall(Guid Key, ActivationId SiloActivation,
        MemberConfirmation Choice, MemberConfirmationPlan? Plan);

    private sealed class ConfirmationActorProbe : IIncomingGrainCallFilter
    {
        public ConcurrentQueue<ConfirmationActorCall> Calls { get; } = new();

        public async Task Invoke(IIncomingGrainCallContext context)
        {
            if (context.Grain is not IMemberConfirmationGrain grain ||
                context.InterfaceMethod?.Name != nameof(IMemberConfirmationGrain.PrepareAsync))
            {
                await context.Invoke();
                return;
            }

            var choice = Assert.IsType<MemberConfirmation>(context.Request.GetArgument(0));
            await context.Invoke();
            Calls.Enqueue(new(grain.GetPrimaryKey(), context.TargetContext.ActivationId, choice,
                (MemberConfirmationPlan?)context.Result));
        }
    }

    // Pause on the web side after the real Orleans reply. Holding a silo filter
    // would prevent another request for the same grain from completing Prepare.
    private sealed class ConfirmationPlanGate(int expected)
    {
        private readonly TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrivals;
        public int Arrivals => Volatile.Read(ref arrivals);
        public Task Reached => reached.Task;
        public void Release() => release.TrySetResult();

        public Task WaitAsync(CancellationToken ct)
        {
            if (Interlocked.Increment(ref arrivals) == expected) reached.TrySetResult();
            return release.Task.WaitAsync(ct);
        }
    }
}
