using System.Collections.Concurrent;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Hosting;
using Orleans.Serialization;
using Orleans.TestingHost;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RequestActor_RevocationStopsOnlyTheTargetEmployeeRead(bool ownerRevokes)
    {
        IClusterClient? requestClient = null;
        return WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            IDbContextFactory<KoratDbContext>? database = null;
            var probe = new RequestDecisionProbe();
            var builder = new InProcessTestClusterBuilder(1);
            builder.Options.ConfigureFileLogging = false;
            builder.ConfigureHost(host => host.Services.AddSerializer(serializers =>
                serializers.AddJsonSerializer(isSupported: type => type.Namespace?.StartsWith("Korat") == true)));
            builder.ConfigureSilo((_, silo) => silo.ConfigureServices(services => services
                .AddSingleton<IIncomingGrainCallFilter>(probe)
                .AddSingleton<TimeProvider>(clock)
                .AddSingleton(_ => database ?? throw new InvalidOperationException("The web database is not ready."))
                .AddHttpContextAccessor()
                .AddSingleton<IAuditLog, AuditLogger>()
                .AddScoped<EfOrganizationSharing>()
                .AddScoped<OrganizationPublications>()));
            await using var cluster = builder.Build();
            await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
            requestClient = cluster.Client;

            var routes = new RegisteredRunbookRoutes();
            await using var app = await start(true, routes.Cluster, beforeEntry: host =>
                database = host.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            using var client = CreateRenewalClient(app);
            var (anna, boris, south) = await ConnectThreeEmployeesAsync(app, client);
            var employees = new[] { anna, boris, south };
            Assert.Equal(anna.Approval.OwnerId, boris.Approval.OwnerId);
            Assert.NotEqual(anna.Approval.OwnerId, south.Approval.OwnerId);
            Assert.Equal(anna.Binding.Key.ServerId, boris.Binding.Key.ServerId);
            Assert.NotEqual(anna.Binding.Key.SpaceId, south.Binding.Key.SpaceId);
            Assert.Equal(3, employees.Select(person => person.Approval.EmployeeId).Distinct().Count());
            var approvals = employees.Select(person => (person.Approval.Id, person.Approval.OwnerId, "approve")).ToArray();
            Assert.Equal(approvals, probe.Calls.ToArray());

            // Extend the confirmed connections beyond the 24-hour request window.
            // Open the streams using fresh access tokens, then keep their handles.
            for (var step = 0; step < 3; step++)
            {
                clock.Now += Month / 3;
                foreach (var person in employees) await person.RenewAsync(app, client);
            }
            var sourceReads = new ConcurrentQueue<Guid>();
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = budget.Token;
            var handles = new Dictionary<Guid, string>();
            foreach (var person in employees)
            {
                var principal = await AssertMemberEntryAsync(app, person.Tokens.Access!, person.Binding, person.Approval.OwnerId);
                var handle = await routes.OpenAsync(client, "/mcp", person.Tokens.Access!, principal, async key =>
                    await OpenRunbookAsync(app, clock, principal, key, _ =>
                    {
                        sourceReads.Enqueue(person.Approval.Id);
                        return Task.FromResult(person == south ? AlternateRunbookResult : RunbookResult);
                    }), ct);
                handles.Add(person.Approval.Id, handle);
                await AssertReadAsync(person);
            }
            Assert.Equal(3, handles.Values.Distinct().Count());

            using var actor = await SignInAsync(app, ownerRevokes ? "owner" : anna.Name);
            var inbox = await ReadRequestsAsync(actor);
            var selected = Assert.Single(ownerRevokes ? inbox.Received : inbox.Sent, row => row.Id == anna.Approval.Id);
            Assert.True(selected.AccessUntilRevoked);
            Assert.True(selected.ExpiresAt < clock.Now);
            var action = ownerRevokes ? "revoke" : "withdraw";
            using var traced = RequestAuditAccount(app, actor, "request-end-access", "192.0.2.42");
            Assert.Equal(NoContent, await ActOnRequestAsync(traced, selected, action));
            await using var db = Database(app);
            var events = await db.AuditEvents.AsNoTracking().Where(e => e.TraceId == "request-end-access")
                .OrderBy(e => e.Seq).ToArrayAsync();
            Assert.Equal(new[] { AuditActions.MemberActivationRevoked, AuditActions.MemberServiceRequest },
                events.Select(e => e.Action).ToArray());
            Assert.All(events, e =>
            {
                Assert.Equal("192.0.2.42", e.SourceIp);
                Assert.Equal(actor.Id, Guid.Parse(e.ActorId));
            });
            Assert.Equal(approvals.Append((selected.Id, actor.Id, action)).ToArray(), probe.Calls.ToArray());

            var denied = await SendRegisteredRunbookAsync(client, "/mcp", anna.Tokens.Access!, ReadRunbook, handles[selected.Id], ct);
            Assert.Equal(((int)Unauthorized, 0, 0), denied.Summary);
            Assert.Equal(employees.Select(person => person.Approval.Id).ToArray(), sourceReads.ToArray());
            await AssertReadAsync(boris);
            await AssertReadAsync(south);

            async Task AssertReadAsync(ConnectedEmployee person)
            {
                var expected = sourceReads.Append(person.Approval.Id).ToArray();
                var reply = await ReadRegisteredRunbookAsync(client, "/mcp", person.Tokens.Access!, handles[person.Approval.Id], ct);
                AssertRunbook(reply, alternate: person == south);
                Assert.Equal(expected, sourceReads.ToArray());
            }
        }, configureServices: services => services.AddMemberRequestCommands(
            requestClient ?? throw new InvalidOperationException("The request silo is not ready.")));
    }

    private sealed class RequestDecisionProbe : IIncomingGrainCallFilter
    {
        public ConcurrentQueue<(Guid Request, Guid Caller, string Action)> Calls { get; } = new();

        public Task Invoke(IIncomingGrainCallContext context)
        {
            if (context.Grain is IMemberRequestGrain request &&
                context.InterfaceMethod?.Name == nameof(IMemberRequestGrain.DecideAsync))
            {
                var caller = Assert.IsType<SpaceSharingCaller>(context.Request.GetArgument(0));
                var action = Assert.IsType<string>(context.Request.GetArgument(2));
                Calls.Enqueue((request.GetPrimaryKey(), caller.AccountId, action));
            }
            return context.Invoke();
        }
    }
}
