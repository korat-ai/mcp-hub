using Korat.Cloud.Web.Auth.Services;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using static Korat.Auth.Tests.TestPostgres;

namespace Korat.Auth.Tests;

/// <summary>The page of an emailed link in a real database, and links that are on their way during an update.</summary>
public sealed class MagicLinkReturnPathMigrationTests
{
    private const string WithReturnPath = "20261229235206_AddMagicLinkReturnPath";
    private const string Prior = "20261229205118_AddPublisherConnection";

    [Fact]
    public Task ALinkSentBeforeAnUpdateOrARollbackStillWorks() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var db = new KoratDbContext(
                new DbContextOptionsBuilder<KoratDbContext>().UseNpgsql(connection).Options);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(Prior);
            const string old = "sent-by-the-older-hub";
            await InsertAsOlderHubAsync(db, old, "old@example.com");

            await migrator.MigrateAsync(WithReturnPath);
            var mail = new Letters();
            var links = new MagicLinkService(db, mail, NullLogger<MagicLinkService>.Instance, TimeProvider.System);
            var consumed = await links.TryConsumeAsync(old, null, null, default);
            Assert.Equal(("old@example.com", null), (consumed!.Email, consumed.ReturnPath));

            // An older hub beside this one leaves the column out.
            await InsertAsOlderHubAsync(db, "sent-during-the-update", "beside@example.com");
            Assert.Null((await links.TryConsumeAsync("sent-during-the-update", null, null, default))!.ReturnPath);

            await links.IssueAsync("new@example.com", null, null, new("https://hub.example"), default, "/app/approve/r1?tab=2");
            await links.IssueAsync("new@example.com", null, null, new("https://hub.example"), default, "/app/grants");
            Assert.Single(mail.Tokens);
            await links.IssueAsync("later@example.com", null, null, new("https://hub.example"), default, "/app/grants");
            var used = await links.TryConsumeAsync(mail.Tokens[0], null, null, default);
            Assert.Equal(("new@example.com", "/app/approve/r1"), (used!.Email, used.ReturnPath));
            Assert.Null(await links.TryConsumeAsync(mail.Tokens[0], null, null, default));

            await migrator.MigrateAsync(Prior);
            var kept = await db.Database.SqlQueryRaw<string>("""
                UPDATE "MagicLinkToken" SET "ConsumedAt" = now()
                 WHERE "TokenHash" = {0} AND "ConsumedAt" IS NULL RETURNING "Email"
                """, AuthTokens.Sha256Hex(mail.Tokens[1])).ToListAsync();
            Assert.Equal(["later@example.com"], kept);
        });

    private static Task InsertAsOlderHubAsync(KoratDbContext db, string token, string email) =>
        db.Database.ExecuteSqlRawAsync("""
            INSERT INTO "MagicLinkToken" ("Id", "TokenHash", "Email", "IssuedAt", "ExpiresAt")
            VALUES (gen_random_uuid(), {0}, {1}, now(), now() + interval '1 hour')
            """, AuthTokens.Sha256Hex(token), email);

    private sealed class Letters : IEmailSender
    {
        public List<string> Tokens { get; } = [];

        public Task SendMagicLinkAsync(string toEmail, Uri consumeUrl, TimeSpan ttl, CancellationToken ct)
        {
            Tokens.Add(System.Web.HttpUtility.ParseQueryString(consumeUrl.Query)["token"]!);
            return Task.CompletedTask;
        }
    }
}
