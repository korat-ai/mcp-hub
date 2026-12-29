using Korat.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    // Advance after building the status rows, before returning HTML. Use the
    // real protector so the same rendering path runs on either side of the limit.
    private sealed class AdvanceOnFormProtection(ReviewClock clock) : IDataProtectionProvider
    {
        private readonly EphemeralDataProtectionProvider inner = new();
        public TimeSpan? AdvanceOnNextAttempt { get; set; }
        public IDataProtector CreateProtector(string purpose) =>
            purpose == "Korat.MemberConsent.ServiceRequest.v1"
                ? new AdvancingProtector(inner.CreateProtector(purpose), Advance)
                : inner.CreateProtector(purpose);
        private void Advance()
        {
            if (AdvanceOnNextAttempt is not { } advance) return;
            clock.Now += advance;
            AdvanceOnNextAttempt = null;
        }
        private sealed class AdvancingProtector(IDataProtector protector, Action advance) : IDataProtector
        {
            public byte[] Protect(byte[] bytes)
            {
                var result = protector.Protect(bytes);
                advance();
                return result;
            }
            public byte[] Unprotect(byte[] bytes) => protector.Unprotect(bytes);
            public IDataProtector CreateProtector(string purpose) => protector.CreateProtector(purpose);
        }
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("clock-back-before-decision")]
    [InlineData("proof")]
    [InlineData("attempt")]
    [InlineData("request")]
    public Task RequestReturnDiscardsTheRenderedPageWhenAuthorityOrTimeIsNoLongerValid(string limit) =>
        WithFreshDatabaseAsync(async connection =>
        {
            var clock = new ReviewClock();
            var keys = new AdvanceOnFormProtection(clock);
            await using var app = await StartConsentHostAsync(connection, clock: clock, keys: keys);
            app.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            var space = await EnableAsync(owner, "North");
            await using var db = Database(app);
            DateTimeOffset? directoryDeadline = null;
            if (limit == "directory")
            {
                var factory = app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>();
                directoryDeadline = await PrepareDirectoryAsync(db, factory, clock, space.OrganizationId!.Value,
                    reviewer, employee, DirectoryFixtureLifetime);
            }
            var review = await InviteAsync(owner, space, reviewer);
            var audience = await InviteAsync(owner, space, employee);
            await AddSourceAsync(app, space.SpaceId);
            var id = await SubmitAsync(owner, owner, await AssignmentAsync(owner, review, audience));
            Assert.Equal(NoContent, await ActAsync(reviewer, id, "approve"));
            using var browser = ConsentBrowser(app, employee);
            await SubmitServiceRequestAsync(browser);
            var pending = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            if (limit == "clock-back-before-decision") clock.Now += TimeSpan.FromSeconds(20);
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, pending, "approve"));
            if (limit == "request")
            {
                var expiresAt = clock.Now.AddSeconds(5);
                await db.Database.ExecuteSqlAsync($"""
                    UPDATE "MemberServiceRequests" SET "SubmittedAt" = {expiresAt.AddHours(-24)}, "ExpiresAt" = {expiresAt}
                    """);
            }
            var before = await ReadReturnPageAsync(browser, ConsentUrl());
            Assert.Matches("""<li\b[^>]*\sdata-request-status="approved"[^>]*>""", before);
            if (directoryDeadline is { } deadline)
            {
                Assert.True(clock.Now < deadline);
                Assert.True(deadline.AddSeconds(1) < clock.Now.AddMinutes(5));
            }
            keys.AdvanceOnNextAttempt = limit switch
            {
                "directory" => directoryDeadline!.Value.AddSeconds(1) - clock.Now,
                "proof" => TimeSpan.FromMinutes(11),
                "attempt" => TimeSpan.FromMinutes(5),
                "clock-back-before-decision" => TimeSpan.FromSeconds(-2),
                _ => TimeSpan.FromSeconds(6),
            };
            using var response = await browser.GetAsync(ConsentUrl());
            var body = await response.Content.ReadAsStringAsync();
            Assert.Null(keys.AdvanceOnNextAttempt);
            if (limit == "directory")
            {
                Assert.True(clock.Now >= directoryDeadline!.Value);
                Assert.Empty((await ReadServicesAsync(employee)).Catalog);
                using var fresh = await browser.GetAsync(ConsentUrl());
                AssertNoRequestStatus(await fresh.Content.ReadAsStringAsync());
            }
            await AssertReturnWritesAsync(db, decisions: 1, requestEvents: 2);
            Assert.True(response.StatusCode is BadRequest or Forbidden);
            Assert.True(response.Headers.CacheControl?.NoStore);
            AssertNoRequestStatus(body);
            Assert.DoesNotContain(SourceName, body);
            Assert.DoesNotContain("value=\"member_request\"", body);
        });
}
