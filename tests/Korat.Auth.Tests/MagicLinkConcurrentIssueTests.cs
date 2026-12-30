using System.Collections.Concurrent;
using System.Data.Common;
using Korat.Cloud.Web.Auth.Services;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using static Korat.Auth.Tests.TestPostgres;

namespace Korat.Auth.Tests;

public sealed class MagicLinkConcurrentIssueTests
{
    [Fact]
    public Task ConcurrentRequestsForOneMailboxKeepFirstPageAndReleaseLockBeforeDelivery() =>
        WithFreshDatabaseAsync(async connection =>
        {
            var options = new DbContextOptionsBuilder<KoratDbContext>().UseNpgsql(connection);
            await using var observer = new KoratDbContext(options.Options);
            await observer.Database.MigrateAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct = deadline.Token;

            var gate = new CooldownReadGate();
            await using var secondDb = new KoratDbContext(options.Options);
            await using var firstDb = new KoratDbContext(options.AddInterceptors(gate).Options);
            await firstDb.Database.OpenConnectionAsync(ct);
            await secondDb.Database.OpenConnectionAsync(ct);
            var firstPid = ((NpgsqlConnection)firstDb.Database.GetDbConnection()).ProcessID;
            var secondPid = ((NpgsqlConnection)secondDb.Database.GetDbConnection()).ProcessID;
            Assert.NotEqual(firstPid, secondPid);

            var mail = new PausedDelivery();
            var first = new MagicLinkService(firstDb, mail, NullLogger<MagicLinkService>.Instance, TimeProvider.System);
            var second = new MagicLinkService(secondDb, mail, NullLogger<MagicLinkService>.Instance, TimeProvider.System);
            var origin = new Uri("https://hub.example");
            var winner = first.IssueAsync(" Person@example.test ", null, null, origin, ct, "/app/grants");
            Task duplicate = Task.CompletedTask;
            try
            {
                await gate.Read.Task.WaitAsync(ct);
                duplicate = second.IssueAsync("PERSON@example.test", null, null, origin, ct, "/app/servers");
                // Pause the first request after its cooldown read, before its insert. Observe real
                // contention, or fail immediately if the second request gets as far as delivery.
                while (!mail.Started.Task.IsCompleted && !duplicate.IsCompleted
                    && !await observer.Database.SqlQuery<bool>($"""
                    SELECT {firstPid} = ANY(pg_catalog.pg_blocking_pids({secondPid})) AS "Value"
                    """).SingleAsync(ct))
                    await Task.Delay(20, ct);

                Assert.False(mail.Started.Task.IsCompleted, "The duplicate reached delivery before the first reservation completed.");
                Assert.False(duplicate.IsCompleted, "The duplicate finished without waiting for the first reservation.");

                gate.Resume.TrySetResult();
                await mail.Started.Task.WaitAsync(ct);
                await duplicate.WaitAsync(ct);
                Assert.False(winner.IsCompleted);
                Assert.Equal("/app/grants", await observer.MagicLinkTokens.Select(t => t.ReturnPath).SingleAsync(ct));
            }
            finally
            {
                gate.Resume.TrySetResult();
                mail.Resume.TrySetResult();
                await Task.WhenAll(winner, duplicate);
            }

            var issued = Assert.Single(mail.Tokens);
            Assert.Equal("/app/grants", (await second.TryConsumeAsync(issued, null, null, ct))!.ReturnPath);
            await second.IssueAsync("person@example.test", null, null, origin, ct, "/app/servers");
            Assert.Equal(2, mail.Tokens.Count);
            Assert.Equal("/app/servers", (await second.TryConsumeAsync(mail.Tokens.Last(), null, null, ct))!.ReturnPath);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FailedDeliveryClearsReservationForImmediateRetry(bool cancel) =>
        WithFreshDatabaseAsync(async connection =>
        {
            var options = new DbContextOptionsBuilder<KoratDbContext>().UseNpgsql(connection).Options;
            await using var observer = new KoratDbContext(options);
            await observer.Database.MigrateAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var ct = deadline.Token;
            var origin = new Uri("https://hub.example");
            var mail = new FailingDelivery(cancel, caller);
            await using var firstDb = new KoratDbContext(options);
            var first = new MagicLinkService(firstDb, mail, NullLogger<MagicLinkService>.Instance, TimeProvider.System);

            if (cancel)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    first.IssueAsync("person@example.test", null, null, origin, caller.Token, "/app/grants"));
            else
                await first.IssueAsync("person@example.test", null, null, origin, caller.Token, "/app/grants");

            Assert.Null(firstDb.Database.CurrentTransaction);
            Assert.False(await observer.MagicLinkTokens.AnyAsync(ct));
            await using var secondDb = new KoratDbContext(options);
            var second = new MagicLinkService(secondDb, mail, NullLogger<MagicLinkService>.Instance, TimeProvider.System);
            await second.IssueAsync("PERSON@example.test", null, null, origin, ct, "/app/servers");
            var issued = Assert.Single(mail.DeliveredTokens);
            Assert.Equal("/app/servers", (await second.TryConsumeAsync(issued, null, null, ct))!.ReturnPath);
        });

    private sealed class CooldownReadGate : DbCommandInterceptor
    {
        public TaskCompletionSource Read { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("EXISTS", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("\"MagicLinkToken\"", StringComparison.Ordinal))
            {
                Read.TrySetResult();
                await Resume.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }

    private sealed class FailingDelivery(bool cancel, CancellationTokenSource caller) : IEmailSender
    {
        private int calls;
        public List<string> DeliveredTokens { get; } = [];

        public Task SendMagicLinkAsync(string toEmail, Uri consumeUrl, TimeSpan ttl, CancellationToken ct)
        {
            if (calls++ == 0)
            {
                if (cancel)
                {
                    caller.Cancel();
                    ct.ThrowIfCancellationRequested();
                }
                throw new InvalidOperationException("Synthetic delivery failure");
            }
            DeliveredTokens.Add(System.Web.HttpUtility.ParseQueryString(consumeUrl.Query)["token"]!);
            return Task.CompletedTask;
        }
    }

    private sealed class PausedDelivery : IEmailSender
    {
        public ConcurrentQueue<string> Tokens { get; } = new();
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task SendMagicLinkAsync(string toEmail, Uri consumeUrl, TimeSpan ttl, CancellationToken ct)
        {
            Tokens.Enqueue(System.Web.HttpUtility.ParseQueryString(consumeUrl.Query)["token"]!);
            Started.TrySetResult();
            await Resume.Task.WaitAsync(ct);
        }
    }
}
