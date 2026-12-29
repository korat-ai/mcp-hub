using System.Diagnostics;
using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static async Task CheckWriterExitAsync()
    {
        foreach (var (stage, receipt) in new[]
        {
            ("invoked", "progress-not-recorded"),
            ("returned", "returned-pending"),
            ("confirmed", "returned-confirmed")
        })
        {
            foreach (var mode in new[] { "off", "on" })
            {
                await CheckStoppedWriterAsync(stage, mode);
                Signal($"writer-exit.{stage}.{mode}", receipt);
            }
        }
    }

    private static async Task CheckStoppedWriterAsync(string stage, string mode)
    {
        var launch = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { typeof(OrganizationPublicationWebTests).Assembly.Location, "writer-exit", stage, mode }
        };
        using var writer = Process.Start(launch) ?? throw new InvalidOperationException("Writer did not start.");
        var stdout = writer.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        var stderr = writer.StandardError.BaseStream.CopyToAsync(Stream.Null);
        var exit = writer.WaitForExitAsync();
        try
        {
            var signal = AwaitSignalAsync(WriterReadyFile(stage, mode), 60);
            if (await Task.WhenAny(signal, exit) == exit)
                throw new InvalidOperationException($"Writer exited before {stage} ({mode}).");
            var ready = JsonSerializer.Deserialize<WriterExitReady>(await signal)!;
            Assert.Equal(writer.Id, ready.Pid);
            Assert.NotEqual(Environment.ProcessId, ready.Pid);
            Assert.Matches("^korat_orleans_[0-9a-f]{32}$", ready.Database);
            var before = await ReadStoppedWriterAsync(ready, stage);
            Assert.False(writer.HasExited);
            writer.Kill();
            await exit.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(137, writer.ExitCode); // Unix SIGKILL, not a test exception or a normal return.
            // Open a new, non-pooled provider after the OS has confirmed exit.
            Assert.Equal(before, await ReadStoppedWriterAsync(ready, stage));
        }
        finally
        {
            if (!writer.HasExited) writer.Kill();
            await exit;
            await Task.WhenAll(stdout, stderr);
        }
    }

    private sealed record WriterHistory(DateTimeOffset Initialized, DateTimeOffset Reserved,
        DateTimeOffset Invoked, DateTimeOffset? Returned, DateTimeOffset? Confirmed);

    private static async Task<WriterHistory> ReadStoppedWriterAsync(WriterExitReady ready, string stage)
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
        var start = await db.Set<MemberActionStart>().AsNoTracking().SingleAsync(a => a.AttemptId == ready.Attempt, ct);
        Assert.Equal("started", start.State);
        Assert.NotNull(start.FinishedAt);
        var id = start.ActivationId;
        var grant = start.GrantId;
        Assert.Single(await db.Set<MemberActionStart>().Where(a => a.ActivationId == id).ToListAsync(ct));
        var output = await db.Set<MemberActionOutput>().AsNoTracking()
            .SingleAsync(o => o.AttemptId == ready.Attempt && o.Stage == "http", ct);
        Assert.Equal((id, grant, ready.Write), (output.ActivationId, output.GrantId, output.ReservationId));
        Assert.NotNull(output.InvokedAt);
        Assert.Equal(stage == "invoked" ? "invoked" : "returned", output.State);
        Assert.Equal(stage != "invoked", output.FinishedAt.HasValue);
        var writes = await db.Set<MemberResponseWrite>().AsNoTracking().Where(w => w.ActivationId == id).ToListAsync(ct);
        Assert.Equal(2, writes.Count);
        var initial = Assert.Single(writes, w => w.AttemptId == ready.Initializer);
        Assert.NotNull(initial.ConfirmedAt);
        var write = Assert.Single(writes, w => w.AttemptId == ready.Write);
        Assert.NotEqual(initial.AttemptId, write.AttemptId);
        Assert.Equal((initial.Handle, grant, output.ReservedAt), (write.Handle, write.GrantId, write.ReservedAt));
        Assert.Equal(stage == "confirmed", write.ConfirmedAt.HasValue);
        Assert.Equal(2L, await db.Set<MemberResponseCoverage>().Where(c => c.Handle == write.Handle)
            .Select(c => c.AttemptCount).SingleAsync(ct));

        // The action itself may be settled while its HTTP receipt is still missing.
        Assert.False(await MemberActionStart.HasPendingForChangeAsync(db, id, grant, ct));
        Assert.Equal(stage == "invoked", await MemberActionStart.HasOutstandingForRemovalAsync(db, id, grant, ct));
        var page = Assert.IsType<MemberOpeningRecovery.Page>(await new MemberOpeningRecovery(factory)
            .ReadAsync(start.OrganizationId, id, grant, ct: ct));
        Assert.Null(page.Next);
        // PrepareEmployeeListScopeAsync created a separate observation handle
        // on this grant before the registered POST opened its own handle.
        var observation = await db.Set<MemberHandleIntent>()
            .Where(h => h.ActivationId == id && h.GrantId == grant && h.Handle != write.Handle)
            .Select(h => h.Handle).SingleAsync(ct);
        Assert.Equal(2, page.Items.Count);
        Assert.All(page.Items, row => Assert.Equal((id, grant), (row.Pin.ActivationId, row.Pin.GrantId)));
        var listing = Assert.Single(page.Items, row => row.Handle == observation);
        Assert.Equal(MemberOpeningRecovery.ResponseHistory.NoWrites, listing.ResponseWrites);
        var item = Assert.Single(page.Items, row => row.Handle == write.Handle);
        Assert.False(item.DisputedResponse);
        Assert.Equal(stage == "confirmed" ? MemberOpeningRecovery.ResponseHistory.AllReturned
            : MemberOpeningRecovery.ResponseHistory.Pending, item.ResponseWrites);
        Assert.Null(await db.Set<MemberActivation>().Where(a => a.Id == id)
            .Select(a => a.InvalidationCompletedAt).SingleAsync(ct));
        return new(initial.ConfirmedAt.Value, write.ReservedAt, output.InvokedAt.Value,
            output.FinishedAt, write.ConfirmedAt);
    }
}
