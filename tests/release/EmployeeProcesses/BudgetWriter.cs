using System.Data;
using System.Data.Common;
using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private sealed record BudgetRace(string Name, bool OperatorFirst, bool BeforeCommit);
    private static readonly BudgetRace[] BudgetRaces =
    [
        new("budget.local-first", false, false),
        new("budget.remote-first", true, false),
        new("budget.control-race", false, true),
        new("budget.control-reverse-race", true, true)
    ];

    // Identifiers obtained through the real consent and session opening in this private
    // fixture. The receiving writer still resolves the original authority in its own transaction.
    private sealed record BudgetPlan(string Database, int RecorderPid, Guid Installation,
        DateTimeOffset Now, MemberServicePin Pin, ConsumerId Consumer, string Session);
    private const string BudgetListing = """[{"name":"synthetic_replacement"}]""";

    private sealed class PauseBudgetWriter(BudgetRace race) : DbTransactionInterceptor
    {
        private int _armed;
        internal void Arm() => Interlocked.Exchange(ref _armed, 1);

        private async Task PauseAsync(DbTransaction transaction, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 0) return;
            Assert.Equal(IsolationLevel.Serializable, transaction.IsolationLevel);
            Signal(race.Name + ".held", "held");
            await AwaitSignalAsync(race.Name + ".release", 4).WaitAsync(ct);
        }

        public override async ValueTask<DbTransaction> TransactionUsedAsync(DbConnection connection,
            TransactionEventData eventData, DbTransaction result, CancellationToken ct = default)
        {
            if (!race.BeforeCommit) await PauseAsync(result, ct);
            return result;
        }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken ct = default)
        {
            if (race.BeforeCommit) await PauseAsync(transaction, ct);
            return result;
        }
    }

    private static async Task<MemberToolReading> ObserveBudgetAsync(IServiceProvider services, MemberToolScope scope,
        MemberToolOperation operation, Guid revision = default, string? listing = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var request = services.CreateAsyncScope();
        var publications = request.ServiceProvider.GetRequiredService<OrganizationPublications>();
        return await publications.ObserveMemberToolsAsync(scope, operation, revision,
            listing == null ? null : ObserveDefinitions(listing), timeout.Token);
    }

    // Call the same writer as MemberToolObserver and retain SQLSTATE before the
    // serving facade maps errors to Unavailable. Only a durable row can prove "full".
    private static async Task<string> CompleteBudgetRaceAsync(IServiceProvider services, MemberToolScope scope,
        Guid revision, MemberToolOperation operation)
    {
        try
        {
            var result = await ObserveBudgetAsync(services, scope, operation, revision, BudgetListing);
            Assert.True(result.Status is MemberToolStatus.Current or MemberToolStatus.Unavailable);
            return result.Status == MemberToolStatus.Current ? "current" : "unavailable";
        }
        catch (Exception e) when (e.GetBaseException() is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure })
        {
            return "40001";
        }
    }

    private static ServiceProvider ConnectObservationHost(BudgetPlan plan, int seconds, string application,
        Guid? worker = null, IInterceptor? pause = null)
    {
        Assert.NotEqual(Environment.ProcessId, plan.RecorderPid);
        Assert.Matches("^korat_orleans_[0-9a-f]{32}$", plan.Database);
        var address = new NpgsqlConnectionStringBuilder(RequireProcessFixture()) { Database = plan.Database };
        var settings = new ConfigurationBuilder().AddInMemoryCollection().Build();
        settings[$"{MemberToolReviewLimits.Section}:Default"] = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpContextAccessor();
        services.AddSingleton<IConfiguration>(settings);
        services.AddSingleton<IAuditLog, AuditLogger>();
        services.AddSingleton<TimeProvider>(new ReviewClock { Now = plan.Now });
        services.AddSingleton(_ => CreateMaintenancePool(address.ConnectionString, application));
        services.AddDbContextFactory<KoratDbContext>((provider, options) =>
        {
            options.UseNpgsql(provider.GetRequiredService<NpgsqlDataSource>());
            if (pause is not null) options.AddInterceptors(pause);
        });
        services.AddSingleton(MemberToolReviewLimits.Read(settings));
        services.AddSingleton(_ => new MemberToolMaintenanceGate(plan.Installation, budget: true, observationWorkerId: worker));
        services.AddScoped<EfOrganizationSharing>();
        services.AddScoped<OrganizationPublications>();
        services.AddSingleton<MemberToolObserver>();
        return services.BuildServiceProvider();
    }

    private static async Task RunBudgetOperatorAsync(BudgetRace race)
    {
        var plan = JsonSerializer.Deserialize<BudgetPlan>(await AwaitSignalAsync(race.Name + ".plan", 65))!;
        var pause = new PauseBudgetWriter(race);
        await using var host = ConnectObservationHost(plan, RehearsalSeconds, "employee-operator", pause: pause);
        var scope = new MemberToolScope(plan.Pin, plan.Consumer, plan.Session, Guid.NewGuid());
        var pending = await host.GetRequiredService<MemberToolObserver>().BeginAsync(scope, default);
        Assert.Equal(MemberToolStatus.Pending, pending.Status);
        Signal(race.Name + ".ready", pending.Revision.ToString("D"));
        Assert.Equal("go", await AwaitSignalAsync(race.Name + ".start"));
        if (race.OperatorFirst) pause.Arm();
        var reply = await CompleteBudgetRaceAsync(host, scope, pending.Revision, MemberToolOperation.CompleteDiscovery);
        Signal(race.Name + ".result", reply);
        Assert.Equal("checked", await AwaitSignalAsync(race.Name + ".checked", 30));
    }
}
