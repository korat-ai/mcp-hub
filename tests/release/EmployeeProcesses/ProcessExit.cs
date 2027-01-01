using System.Diagnostics;
using System.Text.Json;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    // The test workers share only a private fixture with the supervisor.
    private interface IExitCheckpoint
    {
        int Pid { get; }
        string Database { get; }
    }

    private static string ChildRole(string[] args) =>
        args[0] == "writer-exit" ? nameof(EmployeeProcessRecorder) : nameof(EmployeeProcessOperator);

    // Only validated case names reach this point. Never forward child output,
    // exception messages, assertion values, connection details or full paths.
    private static async Task<int> ObserveChildAsync(string[] args, Func<Task<int>> run)
    {
        try { return await run(); }
        catch (Exception error)
        {
            var kind = error switch
            {
                OperationCanceledException => "cancelled",
                TimeoutException => "timeout",
                _ when error.GetType().Namespace == "Xunit.Sdk" => "assertion",
                _ => "exception"
            };
            var frame = new StackTrace(error, true).GetFrames().FirstOrDefault(f =>
                Path.GetFileName(f.GetFileName()) is "WriterExitChild.cs" or "StartExitChild.cs" or "RecoveryExitChild.cs"
                    or "ReceiverExitChild.cs" or "TransferExitChild.cs");
            var location = frame is null ? "unknown" : $"{Path.GetFileName(frame.GetFileName())}:{frame.GetFileLineNumber()}";
            Signal($"failure.{ChildRole(args)}", $"{string.Join('.', args)} {kind} {location}");
            return 1;
        }
    }

    private static async Task<T> WithTestChildAsync<T>(string[] arguments, Func<Process, Task, Task<T>> verify,
        bool previousVersion = false)
    {
        var launch = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { previousVersion ? PreviousRecoveryWorker() : typeof(OrganizationPublicationWebTests).Assembly.Location }
        };
        foreach (var argument in arguments) launch.ArgumentList.Add(argument);
        // A hung or abruptly terminated child cannot report its own exception.
        // Each role supervises only one checkpoint at a time.
        var checkpoint = $"checking.{ChildRole(arguments)}";
        Signal(checkpoint, $"{string.Join('.', arguments)} incomplete unknown");
        using var child = Process.Start(launch) ?? throw new InvalidOperationException("Child did not start.");
        var stdout = child.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        var stderr = child.StandardError.BaseStream.CopyToAsync(Stream.Null);
        var exit = child.WaitForExitAsync();
        try
        {
            // Report the assembly actually passed to dotnet, independently of
            // the version requested by the supervisor. The driver checks each role.
            if (arguments[0] is "recovery-exit" or "recovery-resume")
            {
                var assembly = child.StartInfo.ArgumentList[0];
                var version = FileVersionInfo.GetVersionInfo(assembly).ProductVersion;
                Assert.NotNull(version);
                Signal($"revision-{arguments[0]}.{arguments[1]}", version.Split('+')[^1]);
            }
            var result = await verify(child, exit);
            File.Delete(Handshake(checkpoint));
            return result;
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            await exit;
            await Task.WhenAll(stdout, stderr);
        }
    }

    private static Task<(TCheckpoint Ready, THistory History)> CheckProcessExitAsync<TCheckpoint, THistory>(
        string readyFile, string[] arguments,
        Func<TCheckpoint, KoratDbContext, IDbContextFactory<KoratDbContext>, CancellationToken, Task<THistory>> read,
        bool previousVersion = false, Func<Task, Task>? prepare = null)
        where TCheckpoint : IExitCheckpoint =>
        WithTestChildAsync(arguments, async (child, exit) =>
        {
            if (prepare is not null) await prepare(exit);
            var ready = JsonSerializer.Deserialize<TCheckpoint>(await AwaitSignalAsync(readyFile, 60, exit))!;
            Assert.Equal(child.Id, ready.Pid);
            Assert.NotEqual(Environment.ProcessId, ready.Pid);
            // Earlier workers do not publish a preparation stage. A current worker
            // must have replaced the supervisor's initial marker before signalling.
            if (!previousVersion && arguments is ["recovery-exit", var recoveryCase])
            {
                var progress = await File.ReadAllTextAsync(Handshake($"checking.{ChildRole(arguments)}"));
                Assert.True(progress == $"recovery-exit.{recoveryCase} incomplete unknown stage=ready",
                    "Missing recovery preparation stage at the ready checkpoint.");
            }
            var before = await ReadExitSnapshotAsync(ready, read);
            Assert.False(child.HasExited);
            child.Kill();
            await exit.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(137, child.ExitCode); // Unix SIGKILL, not a test exception or a normal return.
            // Open a new, non-pooled provider after the OS has confirmed exit.
            Assert.Equal(before, await ReadExitSnapshotAsync(ready, read));
            return (ready, before);
        }, previousVersion);

    private static async Task<THistory> ReadExitSnapshotAsync<TCheckpoint, THistory>(TCheckpoint ready,
        Func<TCheckpoint, KoratDbContext, IDbContextFactory<KoratDbContext>, CancellationToken, Task<THistory>> read)
        where TCheckpoint : IExitCheckpoint
    {
        Assert.Matches("^korat_orleans_[0-9a-f]{32}$", ready.Database);
        var address = new NpgsqlConnectionStringBuilder(RequireProcessFixture())
        {
            Database = ready.Database, Pooling = false, Options = "-c default_transaction_read_only=on"
        };
        await using var host = new ServiceCollection()
            .AddDbContextFactory<KoratDbContext>(options => options.UseNpgsql(address.ConnectionString))
            .BuildServiceProvider();
        var factory = host.GetRequiredService<IDbContextFactory<KoratDbContext>>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        await using var db = await factory.CreateDbContextAsync(ct);
        Assert.Equal("on", await db.Database.SqlQueryRaw<string>(
            """SELECT current_setting('transaction_read_only') AS "Value" """).SingleAsync(ct));
        return await read(ready, db, factory, ct);
    }
}
