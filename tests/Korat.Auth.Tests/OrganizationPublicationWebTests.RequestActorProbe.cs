using System.Collections.Concurrent;
using System.Data.Common;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orleans;
using Orleans.Runtime;
using Orleans.Serialization;
using Orleans.TestingHost;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static Task WithRequestActorAsync(
        Func<WebApplication, InProcessTestCluster, RequestActorProbe, Account, Account, Guid, Task> run) =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            clock.Now = clock.Now.AddTicks(-(clock.Now.Ticks % 10));
            string? connection = null;
            var probe = new RequestActorProbe();
            var builder = new InProcessTestClusterBuilder(1);
            builder.Options.ConfigureFileLogging = false;
            builder.ConfigureHost(host => host.Services.AddSerializer(serializers =>
                serializers.AddJsonSerializer(isSupported: type => type.Namespace?.StartsWith("Korat") == true)));
            builder.ConfigureSilo((_, silo) => silo.ConfigureServices(services =>
            {
                services.AddSingleton<IIncomingGrainCallFilter>(probe);
                services.AddDbContextFactory<KoratDbContext>(options =>
                    options.UseNpgsql(connection ?? throw new InvalidOperationException("Web database not ready."))
                        .AddInterceptors(probe));
                services.AddSingleton<TimeProvider>(clock);
                // Audit must use the caller's supplied origin across the Orleans boundary.
                services.AddSingleton<IHttpContextAccessor>(new RequestSiloHttpContext());
                services.AddSingleton<IAuditLog, AuditLogger>();
                services.AddScoped<EfOrganizationSharing>();
                services.AddScoped<OrganizationPublications>();
            }));
            await using var cluster = builder.Build();
            await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
            await using var app = await start(true, cluster.Client, beforeEntry: host =>
            {
                using var db = Database(host);
                connection = db.Database.GetDbConnection().ConnectionString;
            });
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            var publication = await ShareForConsentAsync(app, owner, reviewer, employee, "North");
            await run(app, cluster, probe, owner, employee, publication);
        }, useSpaceSharingGrain: true);

    private sealed class RequestSiloHttpContext : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }

    private sealed class RequestCallGate
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Entered => entered.Task;
        public void Release() => release.TrySetResult();

        public Task WaitForReleaseAsync()
        {
            entered.TrySetResult();
            return release.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    private sealed class RequestActorProbe : DbCommandInterceptor, IIncomingGrainCallFilter, IDbTransactionInterceptor, ISaveChangesInterceptor
    {
        private readonly ConcurrentQueue<(Guid Key, string Action, ActivationId Activation)> calls = new();
        private readonly ConcurrentDictionary<Guid, RequestCallGate> gates = new();
        private int reads;
        private int auditFailures;
        private int loseCommit;
        private int failCall;

        public int Reads => Volatile.Read(ref reads);
        public int AuditFailures => Volatile.Read(ref auditFailures);
        public ActivationId[] Calls(Guid key) =>
            calls.Where(call => call.Key == key).Select(call => call.Activation).ToArray();
        public string[] Actions(Guid key) =>
            calls.Where(call => call.Key == key).Select(call => call.Action).ToArray();
        public void LoseNextCommit() => Interlocked.Exchange(ref loseCommit, 1);
        public void FailNextCall() => Interlocked.Exchange(ref failCall, 1);

        public Action? OnApprovalSaved { get; set; }
        public ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (OnApprovalSaved != null && eventData.Context is { } db &&
                db.ChangeTracker.Entries<MemberServiceRequest>().Any(entry => entry.Entity.Status == "approved"))
            {
                OnApprovalSaved();
                OnApprovalSaved = null;
            }
            return ValueTask.FromResult(result);
        }

        public RequestCallGate GateNext(Guid key)
        {
            var gate = new RequestCallGate();
            Assert.True(gates.TryAdd(key, gate));
            return gate;
        }

        public async Task Invoke(IIncomingGrainCallContext context)
        {
            if (context.Grain is IMemberRequestGrain grain &&
                context.InterfaceMethod?.Name == nameof(IMemberRequestGrain.DecideAsync))
            {
                var key = grain.GetPrimaryKey();
                calls.Enqueue((key, Assert.IsType<string>(context.Request.GetArgument(2)), context.TargetContext.ActivationId));
                if (gates.TryRemove(key, out var gate))
                    await gate.WaitForReleaseAsync();
                if (Interlocked.Exchange(ref failCall, 0) == 1)
                    throw new TimeoutException("Synthetic failure before entering the request grain.");
            }
            await context.Invoke();
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            // Count the silo's persisted request snapshot, excluding decision transactions and HTTP reads.
            if (command.Transaction is null && command.CommandText.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) &&
                command.CommandText.Contains("FROM \"MemberServiceRequests\"", StringComparison.Ordinal))
                Interlocked.Increment(ref reads);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context is { } db && db.ChangeTracker.Entries<MemberServiceRequest>().Any() &&
                Interlocked.Exchange(ref loseCommit, 0) == 1)
                throw new TimeoutException("Synthetic loss of the request commit acknowledgement.");
            return Task.CompletedTask;
        }

        public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Exception is PostgresException
                { SqlState: PostgresErrorCodes.CheckViolation, ConstraintName: "reject_request_actor_audit" })
                Interlocked.Increment(ref auditFailures);
            return base.CommandFailedAsync(command, eventData, cancellationToken);
        }
    }
}
