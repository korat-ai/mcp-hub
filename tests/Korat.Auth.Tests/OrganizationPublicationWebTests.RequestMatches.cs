using System.Text.Json;
using Korat.Cloud.Web.Oauth;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore.Models;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task RequestMatchesRequireExactRegistrationIntentAndDecision() =>
        WithRequestStoreAsync(async (db, service, owner, member, command, clock) =>
        {
            const string otherCallback = "http://127.0.0.1:45678/other";
            var callbacks = JsonSerializer.Serialize(new[] { ConsentCallback, otherCallback });
            var applications = db.Set<OpenIddictEntityFrameworkCoreApplication>();
            await applications.ExecuteUpdateAsync(x => x.SetProperty(a => a.RedirectUris, callbacks));

            var lookup = new MemberRequestLookup(command.ApplicationId, command.ClientId, command.ApplicationVersion,
                command.Request!);
            Assert.Equal(nameof(MemberRequestLookup), lookup.ToString());
            await service.DecideConsentAsync(member, command, default);
            var requests = db.Set<MemberServiceRequest>().AsNoTracking();
            var pending = await requests.SingleAsync();
            var before = await db.AuditEvents.CountAsync();

            async Task<MemberConsentOptions> Read(MemberRequestLookup? candidate) =>
                await service.ConsentOptionsAsync(member, default, candidate);

            Assert.Equal(new MemberRequestMatch(pending.Id, pending.Version, false, pending.ExpiresAt),
                Assert.Single((await Read(lookup)).Matches).Value);
            Assert.Empty((await Read(null)).Matches);
            async Task RejectStale(MemberRequestLookup stale)
            {
                var rejected = await Assert.ThrowsAsync<SharingRejected>(() => Read(stale));
                Assert.Equal(SharingFailure.Unavailable, rejected.Reason);
            }

            await RejectStale(lookup with { ApplicationId = Guid.NewGuid().ToString() });
            await RejectStale(lookup with { ClientId = "different-client" });
            await RejectStale(lookup with { ApplicationVersion = "different-version" });
            await RejectStale(lookup with
            {
                Intent = lookup.Intent with { RedirectDigest = MemberRequestCallback.Digest(otherCallback + "-unknown") }
            });
            Assert.Empty((await Read(lookup with
            {
                Intent = lookup.Intent with { RedirectDigest = MemberRequestCallback.Digest(otherCallback) }
            })).Matches);
            Assert.Empty((await Read(lookup with
            {
                Intent = lookup.Intent with { Resource = "https://different.example/mcp" }
            })).Matches);
            Assert.Empty((await Read(lookup with { Intent = lookup.Intent with { OfflineAccess = true } })).Matches);
            Assert.Empty((await service.ConsentOptionsAsync(owner, default, lookup)).Matches);
            Assert.Equal(before, await db.AuditEvents.CountAsync());
            Assert.Equal(pending.Version, (await requests.SingleAsync()).Version);
            Assert.Null((await requests.SingleAsync()).DecidedAt);

            await service.DecideRequestAsync(owner, pending.Id, pending.Version, "approve", default);
            var approved = await requests.SingleAsync();
            Assert.NotEqual(pending.Version, approved.Version);
            Assert.Equal(new MemberRequestMatch(pending.Id, approved.Version, true, pending.ExpiresAt),
                (await Read(lookup)).Matches[pending.PublicationId]);

            // The row can be in the future relative to a reading replica's clock.
            var future = clock.Now.AddSeconds(20);
            await db.Set<MemberServiceRequest>().ExecuteUpdateAsync(x => x.SetProperty(r => r.DecidedAt, future));
            var conflict = await Assert.ThrowsAsync<SharingRejected>(() => Read(lookup));
            Assert.Equal(SharingFailure.Conflict, conflict.Reason);
            await db.Set<MemberServiceRequest>().ExecuteUpdateAsync(x => x.SetProperty(r => r.DecidedAt, approved.DecidedAt));

            // Restoring the same registration cannot revive its old approval.
            await applications.ExecuteUpdateAsync(x => x.SetProperty(a => a.Properties, """{"korat:dcr":true}"""));
            await RejectStale(lookup);
            await applications.ExecuteUpdateAsync(x => x.SetProperty(a => a.Properties, (string?)null));
            Assert.Empty((await Read(lookup)).Matches);
            Assert.NotNull((await requests.SingleAsync()).RegistrationInvalidatedAt);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RequestMatchesUseTheClockAfterWaitingForTheSnapshotQuery(bool backward) =>
        WithRequestStoreAsync(async (db, service, _, member, command, clock) =>
        {
            await service.DecideConsentAsync(member, command, default);
            var expiresAt = clock.Now.AddSeconds(4);
            await db.Database.ExecuteSqlAsync($"""
                UPDATE "MemberServiceRequests" SET "SubmittedAt" = {expiresAt.AddHours(-24)}, "ExpiresAt" = {expiresAt}
                """);
            var lookup = new MemberRequestLookup(command.ApplicationId, command.ClientId, command.ApplicationVersion,
                command.Request!);
            var before = await db.AuditEvents.CountAsync();
            if (backward) clock.Now = expiresAt.AddSeconds(1);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var tx = await db.Database.BeginTransactionAsync(timeout.Token);
            await db.Database.ExecuteSqlRawAsync("""LOCK TABLE "MemberServiceRequests" IN ACCESS EXCLUSIVE MODE""",
                timeout.Token);
            var result = service.ConsentOptionsAsync(member, timeout.Token, lookup);
            while (!await db.Database.SqlQueryRaw<bool>("""
                SELECT EXISTS (SELECT 1 FROM pg_stat_activity
                    WHERE datname = current_database() AND pg_backend_pid() = ANY(pg_blocking_pids(pid))) AS "Value"
                """).SingleAsync(timeout.Token))
            {
                Assert.False(result.IsCompleted);
                await Task.Delay(10, timeout.Token);
                await db.Database.ExecuteSqlRawAsync("SELECT pg_stat_clear_snapshot()", timeout.Token);
            }

            clock.Now = backward ? expiresAt.AddSeconds(-1) : expiresAt;
            await tx.CommitAsync(timeout.Token);
            var options = await result;
            Assert.Single(options.Publications);
            if (backward)
            {
                var match = Assert.Single(options.Matches).Value;
                Assert.False(match.Approved);
                Assert.Equal(expiresAt.ToUnixTimeMilliseconds(), match.ExpiresAt.ToUnixTimeMilliseconds());
            }
            else Assert.Empty(options.Matches);
            Assert.Equal("pending", (await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync()).Status);
            Assert.Equal(before, await db.AuditEvents.CountAsync());
        });
}
