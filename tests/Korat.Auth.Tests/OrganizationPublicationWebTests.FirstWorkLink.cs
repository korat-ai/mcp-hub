using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Korat.Cloud.Web.Auth.Endpoints;
using Korat.Cloud.Web.Auth.Services;
using Korat.Domain.Auth;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Serialization;
using Orleans.TestingHost;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string LinkApi = "/api/auth/pending-link";
    private const string AttemptHeader = "X-Korat-Link-Attempt";
    private const string WorkFragment = "/app/signin/link-confirm#work=";

    private static HttpClient LinkBrowser(WebApplication host, CookieContainer jar) =>
        new(new CookieContainerHandler(jar) { InnerHandler = host.GetTestServer().CreateHandler() })
        {
            BaseAddress = new Uri(ConsentOrigin)
        };

    private static async Task<(Guid User, string Space)> ExistingPersonalAccountAsync(WebApplication host)
    {
        const string email = "anna@example.test";
        await using var scope = host.Services.CreateAsyncScope();
        var provider = scope.ServiceProvider.GetRequiredService<IUserProvisioningService>();
        var (user, space) = await provider.CreateUserWithDefaultSpaceAsync(email, "Anna", CancellationToken.None);
        var db = scope.ServiceProvider.GetRequiredService<KoratDbContext>();
        db.ExternalLogins.Add(new ExternalLogin
        {
            Id = Guid.NewGuid(), UserId = user.Id, Provider = LoginProvider.Google,
            ProviderUserId = "personal-anna", EmailAtLink = email, EmailVerified = true,
            LinkedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        return (user.Id.Value, space.Id);
    }

    // Both web hosts see the same test browser through normal HTTP cookie handling.
    private static async Task<string> ChooseWorkAsync(WebApplication host, HttpClient browser, string original)
    {
        using var challenge = await browser.GetAsync(QueryHelpers.AddQueryString("/signin/korat", "returnUrl", original));
        Assert.Equal(Redirect, challenge.StatusCode);
        using var callback = await browser.GetAsync(
            OrganizationSsoHost.ProviderCallback(host, "anna", challenge.Headers.Location!));
        Assert.Equal(Redirect, callback.StatusCode);
        using var finish = await browser.GetAsync(callback.Headers.Location);
        Assert.Equal(Redirect, finish.StatusCode);
        return finish.Headers.Location!.OriginalString;
    }

    private static async Task<string> BeginLinkAsync(WebApplication host, HttpClient browser, string original)
    {
        using var start = await browser.GetAsync(original);
        Assert.Equal(Redirect, start.StatusCode);
        var location = new Uri(browser.BaseAddress!, start.Headers.Location!);
        Assert.Equal("/app/signin", location.AbsolutePath);
        Assert.True(QueryHelpers.ParseQuery(location.Query)["returnUrl"].Single() == original);
        var destination = await ChooseWorkAsync(host, browser, original);
        Assert.StartsWith(WorkFragment, destination, StringComparison.Ordinal);
        var attempt = destination[WorkFragment.Length..];
        Assert.True(Guid.TryParseExact(attempt, "N", out var id) && id != Guid.Empty);
        return attempt;
    }

    private static async Task<HttpResponseMessage> LinkRequestAsync(HttpClient browser, string? attempt, string action = "", string? promptId = null)
    {
        using var request = new HttpRequestMessage(action == "" ? HttpMethod.Get : HttpMethod.Post, LinkApi + action);
        if (attempt is not null) request.Headers.Add(AttemptHeader, attempt);
        if (promptId is not null) request.Headers.Add("X-Korat-Link-Prompt", promptId);
        if (action != "") request.Headers.Add(CsrfHeader, await browser.GetStringAsync("/test/csrf"));
        return await browser.SendAsync(request);
    }

    private static InProcessTestCluster WorkLinkCluster()
    {
        var builder = new InProcessTestClusterBuilder(2);
        builder.Options.ConfigureFileLogging = false;
        builder.ConfigureHost(host => host.Services.AddSerializer(serializers =>
            serializers.AddJsonSerializer(isSupported: t => t.Namespace?.StartsWith("Korat") == true)));
        return builder.Build();
    }

    [Fact]
    public Task FirstWorkLinkReturnsToTheAppAcrossWebHostsAndStillNeedsExplicitDecisions() =>
        WithRegisteredDeploymentAsync(async (start, unusedClock) =>
        {
            await using var cluster = WorkLinkCluster();
            await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
            static void Map(WebApplication app) => app.MapPendingLinkEndpoints();
            await using var first = await start(cluster: cluster.Client, beforeEntry: Map);
            await using var next = await start(cluster: cluster.Client, beforeEntry: Map);
            var account = await ExistingPersonalAccountAsync(first);
            var jar = new CookieContainer();
            using var a = LinkBrowser(first, jar);
            using var b = LinkBrowser(next, jar);
            var original = ConsentUrl();
            var attempt = await BeginLinkAsync(first, a, original);
            // The browser carries the attempt identifier. The original app request stays on the server.
            var cookieContext = new DefaultHttpContext();
            cookieContext.Request.Headers.Cookie = jar.GetCookieHeader(new Uri(ConsentOrigin));
            cookieContext.Request.Headers[AttemptHeader] = attempt;
            var cookie = PendingLinkCookies.Read(cookieContext, next.Services.GetRequiredService<IPendingLinkService>());
            Assert.Equal(Guid.Parse(attempt), cookie!.WorkAppAttempt);
            Assert.Null(cookie.ReturnUrl);
            await using var db = Database(next);
            using var prompt = await LinkRequestAsync(b, attempt);
            Assert.Equal(OK, prompt.StatusCode);
            Assert.True(prompt.Headers.CacheControl?.NoStore);
            using var description = await prompt.Content.ReadFromJsonAsync<JsonDocument>();
            Assert.Equal("KoratSso", description!.RootElement.GetProperty("provider").GetString());
            Assert.False(description.RootElement.TryGetProperty("workReturnUrl", out _));
            Assert.False(description.RootElement.TryGetProperty("returnUrl", out _));
            Assert.False(description.RootElement.TryGetProperty("promptId", out _));
            Assert.Single(await db.ExternalLogins.AsNoTracking().ToListAsync());
            using var confirmation = await LinkRequestAsync(b, attempt, "/confirm");
            Assert.Equal(OK, confirmation.StatusCode);
            Assert.True(confirmation.Headers.CacheControl?.NoStore);
            using var result = await confirmation.Content.ReadFromJsonAsync<JsonDocument>();
            var resume = result!.RootElement.GetProperty("workReturnUrl").GetString();
            Assert.True(resume == original);
            Assert.Null(await cluster.Client.GetGrain<IWorkAppReturnGrain>(Guid.Parse(attempt)).TakeAsync());
            var logins = await db.ExternalLogins.AsNoTracking().ToListAsync();
            Assert.Equal(2, logins.Count);
            Assert.All(logins, l => Assert.Equal(account.User, l.UserId.Value));
            Assert.Single(logins, l => l.Provider == LoginProvider.Google);
            Assert.Single(logins, l => l.Provider == LoginProvider.KoratSso);
            Assert.Equal(account.Space, Assert.Single(await db.Spaces.AsNoTracking().ToListAsync()).Id);
            using var before = await a.GetAsync(Sharing);
            Assert.Equal(Forbidden, before.StatusCode);
            Assert.False(await db.Set<MemberConsentDecision>().AnyAsync());
            await NoCredentialsAsync(db);

            // Only a new work sign-in establishes the proof for team operations.
            Assert.True(original == await ChooseWorkAsync(next, b, resume!));
            using var page = await a.GetAsync(original);
            Assert.Equal(OK, page.StatusCode);
            var html = await page.Content.ReadAsStringAsync();
            Assert.Contains("<bdi>" + ConsentClientId + "</bdi>", html);
            Assert.Contains(account.Space, html);
            var overview = await a.GetFromJsonAsync<SharingOverview>(Sharing);
            Assert.Equal(account.User, overview!.AccountId);
            Assert.Equal(account.Space, Assert.Single(overview.OwnedSpaces).SpaceId);
            Assert.Empty(overview.Received);
            await NoCredentialsAsync(db);

            // The owner must invite this account and the employee must accept.
            // The old personal sign-in never supplied a work membership.
            using var employee = new Account(LinkBrowser(first, jar), account.User, account.Space);
            employee.Client.DefaultRequestHeaders.Add(CsrfHeader, await employee.Client.GetStringAsync("/test/csrf"));
            using var owner = await SignInAsync(first, "marina");
            using var reviewer = await SignInAsync(first, "reviewer");
            var publication = await ShareForConsentAsync(first, owner, reviewer, employee, "Team");
            Assert.Empty((await ReadRequestsAsync(employee)).Sent);
            Assert.False(await db.Set<MemberConsentDecision>().AnyAsync());
            await SubmitServiceRequestAsync(a, url: original);
            var row = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            Assert.Equal(publication, row.PublicationId);
            Assert.Equal("pending", row.Status);
            Assert.Equal(row, Assert.Single((await ReadRequestsAsync(owner)).Received));
            await NoCredentialsAsync(db);
        });

    [Theory]
    [InlineData("no-start")]
    [InlineData("different-start")]
    [InlineData("forgotten")]
    [InlineData("unconfigured")]
    public Task FirstWorkLinkOffersRestartForMissingOrDifferentAppRequest(string scenario) =>
        WithRegisteredDeploymentAsync(async (start, unusedClock) =>
        {
            await using var cluster = WorkLinkCluster();
            await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
            await using var host = await start(cluster: cluster.Client, beforeEntry: app => app.MapPendingLinkEndpoints());
            var account = await ExistingPersonalAccountAsync(host);
            using var browser = LinkBrowser(host, new CookieContainer());
            var original = ConsentUrl();
            string attempt;
            if (scenario is "no-start" or "different-start")
            {
                if (scenario == "different-start")
                {
                    using var other = await browser.GetAsync(ConsentUrl());
                    Assert.Equal(Redirect, other.StatusCode);
                }
                var destination = await ChooseWorkAsync(host, browser, original);
                Assert.StartsWith(WorkFragment, destination, StringComparison.Ordinal);
                attempt = destination[WorkFragment.Length..];
            }
            else
            {
                attempt = await BeginLinkAsync(host, browser, original);
                if (scenario == "forgotten")
                    await cluster.Client.GetGrain<IWorkAppReturnGrain>(Guid.Parse(attempt)).ForgetAsync();
                else
                    host.Configuration["Organizations:Enabled"] = "false";
            }
            using var confirmed = await LinkRequestAsync(browser, attempt, "/confirm");
            Assert.Equal(OK, confirmed.StatusCode);
            Assert.True(confirmed.Headers.CacheControl?.NoStore);
            using var answer = await confirmed.Content.ReadFromJsonAsync<JsonDocument>();
            Assert.Equal(JsonValueKind.Null, answer!.RootElement.GetProperty("workReturnUrl").ValueKind);
            await using var db = Database(host);
            Assert.Equal(account.User, Assert.Single(await db.Users.AsNoTracking().ToListAsync()).Id.Value);
            Assert.Equal(account.Space, Assert.Single(await db.Spaces.AsNoTracking().ToListAsync()).Id);
            Assert.Equal(2, await db.ExternalLogins.CountAsync());
            Assert.False(await db.Set<MemberConsentDecision>().AnyAsync());
            await NoCredentialsAsync(db);
        });

    [Fact]
    public Task FirstWorkLinkFromProfileKeepsExistingConfirmationProtocol() =>
        WithRegisteredDeploymentAsync(async (start, unusedClock) =>
        {
            await using var cluster = WorkLinkCluster();
            await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
            await using var host = await start(cluster: cluster.Client, beforeEntry: app => app.MapPendingLinkEndpoints());
            var account = await ExistingPersonalAccountAsync(host);
            using var browser = LinkBrowser(host, new CookieContainer());
            Assert.Equal("/app/signin/link-confirm", await ChooseWorkAsync(host, browser, "/app/"));
            using var prompt = await LinkRequestAsync(browser, null);
            Assert.Equal(OK, prompt.StatusCode);
            var profile = await prompt.Content.ReadFromJsonAsync<JsonElement>();
            Assert.False(profile.TryGetProperty("workReturnUrl", out _));
            Assert.False(profile.TryGetProperty("returnUrl", out _));
            var promptId = profile.GetProperty("promptId").GetString();
            Assert.True(Guid.TryParseExact(promptId, "N", out _));
            using var confirmed = await LinkRequestAsync(browser, null, "/confirm", promptId);
            Assert.Equal(NoContent, confirmed.StatusCode);
            // The account session after a personal confirmation carries no work proof.
            // This second signed-in entry point also offers fresh work sign-in.
            var original = ConsentUrl();
            using var promptFromApp = await browser.GetAsync(original);
            Assert.Equal(OK, promptFromApp.StatusCode);
            Assert.Contains("/signin/korat?returnUrl=", await promptFromApp.Content.ReadAsStringAsync());
            Assert.Contains(promptFromApp.Headers.GetValues("Set-Cookie"),
                value => value.StartsWith("__Host-korat-work-app-start=", StringComparison.Ordinal));
            Assert.True(original == await ChooseWorkAsync(host, browser, original));
            using var returned = await browser.GetAsync(original);
            Assert.Equal(OK, returned.StatusCode);
            Assert.DoesNotContain("/signin/korat?returnUrl=", await returned.Content.ReadAsStringAsync());
            await using var db = Database(host);
            Assert.Equal(account.Space, Assert.Single(await db.Spaces.AsNoTracking().ToListAsync()).Id);
            Assert.Equal(2, await db.ExternalLogins.CountAsync());
            Assert.False(await db.Set<MemberConsentDecision>().AnyAsync());
            await NoCredentialsAsync(db);
        });

    private sealed class DelayCancellation(HttpMessageHandler handler) : DelegatingHandler(handler)
    {
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if (request.RequestUri!.AbsolutePath == LinkApi + "/cancel")
            {
                Ready.TrySetResult();
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            }
            return response;
        }
    }

    [Fact]
    public Task FirstWorkLinkLateCancellationResponseDoesNotEraseTheNewPrompt() =>
        WithRegisteredDeploymentAsync(async (start, unusedClock) =>
        {
            await using var cluster = WorkLinkCluster();
            await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
            await using var host = await start(cluster: cluster.Client, beforeEntry: app => app.MapPendingLinkEndpoints());
            await ExistingPersonalAccountAsync(host);
            var jar = new CookieContainer();
            var delay = new DelayCancellation(host.GetTestServer().CreateHandler());
            using var first = new HttpClient(new CookieContainerHandler(jar) { InnerHandler = delay })
                { BaseAddress = new Uri(ConsentOrigin) };
            using var next = LinkBrowser(host, jar);
            var oldTab = await BeginLinkAsync(host, first, ConsentUrl());
            var delayed = LinkRequestAsync(first, oldTab, "/cancel");
            var original = ConsentUrl();
            string current;
            try
            {
                await delay.Ready.Task.WaitAsync(TimeSpan.FromSeconds(20));
                current = await BeginLinkAsync(host, next, original);
            }
            finally { delay.Release.TrySetResult(); }
            using var cancelled = await delayed;
            Assert.Equal(NoContent, cancelled.StatusCode);
            using var stale = await LinkRequestAsync(first, oldTab);
            Assert.Equal(NotFound, stale.StatusCode);
            using var prompt = await LinkRequestAsync(next, current);
            Assert.Equal(OK, prompt.StatusCode);
            using var confirmed = await LinkRequestAsync(next, current, "/confirm");
            Assert.Equal(OK, confirmed.StatusCode);
            using var result = await confirmed.Content.ReadFromJsonAsync<JsonDocument>();
            Assert.True(original == result!.RootElement.GetProperty("workReturnUrl").GetString());
            using var finished = await LinkRequestAsync(next, current);
            Assert.Equal(NotFound, finished.StatusCode);
            await using var db = Database(host);
            Assert.False(await db.Set<MemberConsentDecision>().AnyAsync());
            await NoCredentialsAsync(db);
        });

    [Fact]
    public Task FirstWorkLinkKeepsTheNewerTabSeparateAndSupportsCancelAndExpiry() =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            await using var cluster = WorkLinkCluster();
            await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
            await using var host = await start(cluster: cluster.Client, beforeEntry: app => app.MapPendingLinkEndpoints());
            var account = await ExistingPersonalAccountAsync(host);
            using var browser = LinkBrowser(host, new CookieContainer());
            var oldTab = await BeginLinkAsync(host, browser, ConsentUrl());
            var newTab = await BeginLinkAsync(host, browser, ConsentUrl());
            Assert.NotEqual(oldTab, newTab);
            using var stale = await LinkRequestAsync(browser, oldTab);
            Assert.Equal(NotFound, stale.StatusCode);
            using var oldConfirm = await LinkRequestAsync(browser, oldTab, "/confirm");
            Assert.Equal(BadRequest, oldConfirm.StatusCode);
            using var oldCancel = await LinkRequestAsync(browser, oldTab, "/cancel");
            Assert.Equal(BadRequest, oldCancel.StatusCode);
            using var previousScreen = await LinkRequestAsync(browser, null, "/confirm");
            Assert.Equal(BadRequest, previousScreen.StatusCode);
            using var current = await LinkRequestAsync(browser, newTab);
            Assert.Equal(OK, current.StatusCode);
            using var cancel = await LinkRequestAsync(browser, newTab, "/cancel");
            Assert.Equal(NoContent, cancel.StatusCode);
            Assert.Null(await cluster.Client.GetGrain<IWorkAppReturnGrain>(Guid.Parse(newTab)).TakeAsync());
            using var canceled = await LinkRequestAsync(browser, newTab);
            Assert.Equal(NotFound, canceled.StatusCode);
            var expired = await BeginLinkAsync(host, browser, ConsentUrl());
            clock.Now = clock.Now.AddMinutes(10);
            using var late = await LinkRequestAsync(browser, expired, "/confirm");
            Assert.Equal(BadRequest, late.StatusCode);
            await using var db = Database(host);
            Assert.Equal(LoginProvider.Google, Assert.Single(await db.ExternalLogins.AsNoTracking().ToListAsync()).Provider);
            Assert.Equal(account.Space, Assert.Single(await db.Spaces.AsNoTracking().ToListAsync()).Id);
            await NoCredentialsAsync(db);
        });
}
