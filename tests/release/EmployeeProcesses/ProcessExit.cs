using System.Diagnostics;
using System.Text.Json;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    // Both the action worker and the HTTP writer stop inside their own
    // private fixture. The supervisor never receives a connection string.
    private interface IExitCheckpoint
    {
        int Pid { get; }
        string Database { get; }
    }

    private static async Task CheckProcessExitAsync<TCheckpoint, THistory>(string readyFile, string[] arguments,
        Func<TCheckpoint, KoratDbContext, IDbContextFactory<KoratDbContext>, CancellationToken, Task<THistory>> read)
        where TCheckpoint : IExitCheckpoint
    {
        var launch = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { typeof(OrganizationPublicationWebTests).Assembly.Location }
        };
        foreach (var argument in arguments) launch.ArgumentList.Add(argument);
        using var child = Process.Start(launch) ?? throw new InvalidOperationException("Child did not start.");
        var stdout = child.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        var stderr = child.StandardError.BaseStream.CopyToAsync(Stream.Null);
        var exit = child.WaitForExitAsync();
        try
        {
            var signal = AwaitSignalAsync(readyFile, 60);
            if (await Task.WhenAny(signal, exit) == exit)
                throw new InvalidOperationException($"Child exited before {readyFile}.");
            var ready = JsonSerializer.Deserialize<TCheckpoint>(await signal)!;
            Assert.Equal(child.Id, ready.Pid);
            Assert.NotEqual(Environment.ProcessId, ready.Pid);
            Assert.Matches("^korat_orleans_[0-9a-f]{32}$", ready.Database);
            var before = await SnapshotAsync(ready);
            Assert.False(child.HasExited);
            child.Kill();
            await exit.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(137, child.ExitCode); // Unix SIGKILL, not a test exception or a normal return.
            // Open a new, non-pooled provider after the OS has confirmed exit.
            Assert.Equal(before, await SnapshotAsync(ready));
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            await exit;
            await Task.WhenAll(stdout, stderr);
        }

        async Task<THistory> SnapshotAsync(TCheckpoint ready)
        {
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
}
