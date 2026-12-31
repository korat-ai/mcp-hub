using System.Data.Common;
using System.Text.Json;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    // Only check_employee_processes.py includes these fixtures. It creates a
    // private PostgreSQL cluster and a fresh directory for these handshakes.
    private sealed record Plan(string Database, Guid Installation, Guid Organization,
        Guid Activation, DateTimeOffset Now, int Lifetime, int RecorderPid);

    private static string Handshake(string name)
    {
        var path = Environment.GetEnvironmentVariable("LOCAL_PAIR_DIR");
        if (path is null || !Directory.Exists(path)) throw new InvalidOperationException("Missing rehearsal directory.");
        return Path.Combine(path, name);
    }

    private static void Signal(string name, string value)
    {
        var path = Handshake(name);
        File.WriteAllText(path + ".tmp", value);
        File.Move(path + ".tmp", path);
    }

    private static async Task<string> AwaitSignalAsync(string name, int seconds = 15, Task? childExit = null)
    {
        var path = Handshake(name);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        while (!File.Exists(path))
        {
            if (childExit?.IsCompleted == true) throw new InvalidOperationException($"Child exited before {name}.");
            await Task.Delay(10, deadline.Token);
        }
        return await File.ReadAllTextAsync(path, deadline.Token);
    }

    // Guard even a direct invocation of the alternate assembly. In particular,
    // the recorder must check this before TestPostgres creates any database.
    private static string RequireProcessFixture()
    {
        var directory = Environment.GetEnvironmentVariable("LOCAL_PAIR_DIR") ?? "";
        if (OperatingSystem.IsWindows() ||
            !System.Text.RegularExpressions.Regex.IsMatch(directory, @"\A/tmp/auth-pg-[a-z0-9_]+/pair\z"))
            throw new InvalidOperationException("Expected the rehearsal's private PostgreSQL cluster.");
        var root = Path.GetDirectoryName(directory)!;
        var address = $"Host={root};Port=5432;Username=postgres;Database=postgres";
        const UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        if (Environment.GetEnvironmentVariable("KORAT_TEST_POSTGRES") != address ||
            Environment.GetEnvironmentVariable("KORAT_TEST_POSTGRES_SOCKET") is not null ||
            !Directory.Exists(directory) || new DirectoryInfo(root).LinkTarget is not null ||
            new DirectoryInfo(directory).LinkTarget is not null ||
            File.GetUnixFileMode(root) != privateMode || File.GetUnixFileMode(directory) != privateMode ||
            !File.Exists(Path.Combine(root, ".s.PGSQL.5432")) ||
            !File.Exists(Path.Combine(root, "data", "postmaster.pid")))
            throw new InvalidOperationException("Expected the rehearsal's private PostgreSQL cluster.");
        return address;
    }

    private static async Task<ServiceProvider> ConnectOperatorAsync(string name,
        Plan plan, IInterceptor? interceptor = null)
    {
        Assert.NotEqual(plan.RecorderPid, Environment.ProcessId);
        Assert.Matches("^korat_orleans_[0-9a-f]{32}$", plan.Database);
        var address = RequireProcessFixture();
        var settings = new NpgsqlConnectionStringBuilder(address) { Database = plan.Database };
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config[$"{MemberToolReviewLimits.Section}:{plan.Organization:D}"] =
            plan.Lifetime.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var services = new ServiceCollection();
        services.AddSingleton(_ => CreateMaintenancePool(settings.ConnectionString, "employee-operator"));
        services.AddDbContextFactory<KoratDbContext>((provider, options) =>
        {
            options.UseNpgsql(provider.GetRequiredService<NpgsqlDataSource>());
            if (interceptor is not null) options.AddInterceptors(interceptor);
        });
        services.AddSingleton<TimeProvider>(new ReviewClock { Now = plan.Now });
        services.AddSingleton(MemberToolReviewLimits.Read(config));
        services.AddSingleton(new MemberToolMaintenanceGate(plan.Installation));
        services.AddSingleton<MemberToolRetirement>();
        var host = services.BuildServiceProvider();
        try
        {
            var service = host.GetRequiredService<MemberToolRetirement>();
            var preview = await service.PreviewAsync(plan.Organization, [plan.Activation], default);
            Assert.Equal(1, preview.DueCount);
            Assert.True(preview.DueBytes > 0);
            Signal(name + ".ready", "ready");
            Assert.Equal("go", await AwaitSignalAsync(name + ".start"));
            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    [Fact]
    public async Task EmployeeProcessOperator()
    {
        RequireProcessFixture();
        // One ordered, finite conversation with the recording process.
        foreach (var name in Orders.Concat(["cancel", "retry", "neighbor", "lost", "recover", "after-exit"]))
        {
            var plan = JsonSerializer.Deserialize<Plan>(await AwaitSignalAsync(name + ".plan", 65))!;
            await using var host = await ConnectOperatorAsync(name, plan);
            var service = host.GetRequiredService<MemberToolRetirement>();
            Task<MemberToolRetirementReport> Retire(CancellationToken token) =>
                service.RetireBatchAsync(plan.Organization, [plan.Activation], 1, token);

            string result;
            if (name == "cancel")
            {
                using var cancel = new CancellationTokenSource();
                var pending = Retire(cancel.Token);
                Assert.Equal("cancel", await AwaitSignalAsync("cancel.request"));
                await cancel.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
                result = "cancelled";
            }
            else if (name == "lost")
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => Retire(default));
                result = "timeout";
            }
            else result = JsonSerializer.Serialize(await Retire(default));
            Assert.Equal(0, host.GetRequiredService<MemberToolMaintenanceGate>().TrackedActivationCount);
            Signal(name + ".result", result);
        }
        foreach (var race in BudgetRaces) await RunBudgetOperatorAsync(race);
        Signal("budget.operator", "verified");
        foreach (var order in CapacityOrders) await RunCapacityOperatorAsync(order);
        Signal("capacity.operator", "verified");
        await CheckStartExitAsync();
        await CheckRecoveryExitAsync();
        await CheckReceiverExitAsync();
        foreach (var sample in TransferLossCases) await CheckTransferExitAsync(sample);
    }

    // A private third process exits after the UPDATE and before COMMIT. The
    // test deliberately lets the OS close its connection, with no application
    // rollback or exception handler. No command accepts a deployment address.
    private sealed class StopAfterUpdate : DbCommandInterceptor
    {
        internal TaskCompletionSource Updated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, int result, CancellationToken ct = default)
        {
            if (command.CommandText.StartsWith("UPDATE public.\"MemberToolObservations\"", StringComparison.Ordinal))
            {
                Assert.Equal(1, result);
                Assert.NotNull(command.Transaction);
                Updated.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            return result;
        }
    }

    private static async Task<int> Main(string[] args)
    {
        // This entry point is compiled only in the alternate test artifact.
        RequireProcessFixture();
        if (args is ["receiver-retry", "open-index"])
            return await ObserveChildAsync(args, () => ResumeReceiverExitAsync(args[1], retry: true));
        if (args is ["receiver-exit" or "receiver-resume", var receiverStage] &&
            (receiverStage is "before" or "after" or "open-index" || IsTransferExit(receiverStage) || NeighborCase(receiverStage) is not null))
            return await ObserveChildAsync(args, () => args[0] == "receiver-exit"
                ? PrepareReceiverExitAsync(args[1])
                : ResumeReceiverExitAsync(args[1]));
        if (args is ["recovery-exit" or "recovery-resume", var name] &&
            RecoveryCases.SingleOrDefault(sample => sample.Name == name) is { } recovery)
            return await ObserveChildAsync(args, () => args[0] == "recovery-exit"
                ? PrepareRecoveryExitAsync(recovery)
                : RunRecoveryResumeAsync(recovery));
        if (args is ["recovery-resume", var restoredName, "restored"] &&
            RecoveryCases.SingleOrDefault(sample => sample.Name == restoredName) is { Held: true } restored)
            return await ObserveChildAsync(args, () => RunRecoveryResumeAsync(restored, restored: true));
        if (args is ["start-exit", "running"])
            return await ObserveChildAsync(args, RunInFlightExitChildAsync);
        if (args is ["capacity-exit"]) return await RunCapacityExitChildAsync();
        if (args is ["start-exit", "reserved" or "invoked" or "committed"])
            return await ObserveChildAsync(args, () => RunStartExitChildAsync(args[1]));
        if (args is ["writer-exit", "pending" or "invoked" or "returned" or "confirmed", "on" or "off"])
            return await ObserveChildAsync(args, () => RunWriterExitChildAsync(args[1], args[2]));
        if (args.Length != 0) return 2;
        var plan = JsonSerializer.Deserialize<Plan>(await AwaitSignalAsync("exit.plan"))!;
        var interruption = new StopAfterUpdate();
        var host = await ConnectOperatorAsync("exit", plan, interruption);
        var task = host.GetRequiredService<MemberToolRetirement>()
            .RetireBatchAsync(plan.Organization, [plan.Activation], 1, default);
        await Task.WhenAny(interruption.Updated.Task, task);
        if (!interruption.Updated.Task.IsCompletedSuccessfully || task.IsCompleted) return 3;
        Signal("exit.updated", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("stop", await AwaitSignalAsync("exit.request", 3));
        return task.IsCompleted ? 4 : 0;
    }
}
