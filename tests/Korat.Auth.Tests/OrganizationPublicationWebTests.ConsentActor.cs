using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orleans;
using Orleans.Core.Internal;
using Orleans.Runtime;
using Orleans.Serialization;
using Orleans.TestingHost;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ConsentActor_HttpSubmitAndDeclinePersistOnceWithoutGrant() =>
        WithConsentActorAsync(async (app, _, probe, owner, employee, publication) =>
        {
            using var browser = ConsentBrowser(app, employee);
            var denyForm = await GetConsentFormAsync(browser, ConsentUrl(), requestOption: 0);
            using var denied = await PostConsentAsync(browser, denyForm.Submit("member_deny", null));
            Assert.Equal(Redirect, denied.StatusCode);
            var location = Assert.IsType<Uri>(denied.Headers.Location);
            Assert.Equal(ConsentCallback, location.GetLeftPart(UriPartial.Path));
            var query = QueryHelpers.ParseQuery(location.Query);
            Assert.Equal("access_denied", query["error"].ToString());
            Assert.Equal(denyForm.Hidden["state"], query["state"].ToString());
            Assert.False(query.ContainsKey("code"));
            Assert.Equal(1, probe.DecisionReads);
            using var deniedReplay = await PostConsentAsync(browser, denyForm.Submit("member_request"));
            Assert.Equal(Conflict, deniedReplay.StatusCode);
            Assert.Equal(1, probe.DecisionReads);

            await using var db = Database(app);
            var denial = await db.Set<MemberConsentDecision>().AsNoTracking().SingleAsync();
            Assert.False(denial.Approved);
            Assert.Null(denial.PublicationId);
            Assert.Equal(employee.Id, denial.AccountId);
            Assert.Equal(2, probe.Calls(denial.AttemptId).Length);
            Assert.Single(probe.Calls(denial.AttemptId).Distinct());
            Assert.Empty((await ReadRequestsAsync(owner)).Received);
            await AssertReturnWritesAsync(db, decisions: 1, requestEvents: 0);

            var sendForm = await GetConsentFormAsync(browser, ConsentUrl(), requestOption: 0);
            using var left = ConsentAuditBrowser(app, browser, "consent-submit-left", "192.0.2.31");
            using var right = ConsentAuditBrowser(app, browser, "consent-submit-right", "192.0.2.32");
            var responses = await Task.WhenAll(PostConsentAsync(left, sendForm.Submit("member_request")),
                PostConsentAsync(right, sendForm.Submit("member_request")));
            using var first = responses[0];
            using var second = responses[1];
            var receipt = Assert.Single(responses, r => r.StatusCode == OK);
            Assert.Single(responses, r => r.StatusCode == Conflict);
            Assert.Null(receipt.Headers.Location);
            Assert.True(receipt.Headers.CacheControl?.NoStore);
            Assert.Contains("/app/catalog", await receipt.Content.ReadAsStringAsync());

            var approved = await db.Set<MemberConsentDecision>().AsNoTracking().SingleAsync(d => d.Approved);
            var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            var pending = Assert.Single((await ReadRequestsAsync(owner)).Received);
            Assert.Equal(pending, Assert.Single((await ReadRequestsAsync(employee)).Sent));
            Assert.Equal("pending", pending.Status);
            Assert.Equal(publication, pending.PublicationId);
            Assert.Equal(request.Id, pending.Id);
            Assert.Equal(approved.Revision, request.ConsentRevision);
            Assert.Equal(2, probe.Calls(approved.AttemptId).Length);
            Assert.Single(probe.Calls(approved.AttemptId).Distinct());
            var audit = await db.AuditEvents.AsNoTracking().Where(row =>
                row.Action == AuditActions.MemberConsentDecision && row.TargetId == approved.Revision.ToString("N") ||
                row.Action == AuditActions.MemberServiceRequest && row.TargetId == request.Id.ToString("N")).ToArrayAsync();
            Assert.Equal(2, audit.Length);
            Assert.All(audit, row =>
            {
                Assert.Equal(employee.Id, Guid.Parse(row.ActorId));
                Assert.Equal(first == receipt ? "consent-submit-left" : "consent-submit-right", row.TraceId);
                Assert.Equal(first == receipt ? "192.0.2.31" : "192.0.2.32", row.SourceIp);
            });
            await AssertReturnWritesAsync(db, decisions: 2, requestEvents: 1);
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
        });

    [Fact]
    public Task ConsentActor_WithdrawalAfterDisplayPreventsSubmission() =>
        WithConsentActorAsync(async (app, _, probe, owner, employee, publication) =>
        {
            using var browser = ConsentBrowser(app, employee);
            var form = await GetConsentFormAsync(browser, ConsentUrl(), requestOption: 0);
            Assert.Equal(NoContent, await ActAsync(owner, publication, "withdraw"));
            using var refused = await PostConsentAsync(browser, form.Submit("member_request"));
            Assert.Equal(Conflict, refused.StatusCode);
            Assert.Null(refused.Headers.Location);
            Assert.Equal(1, probe.DecisionReads);
            Assert.Empty((await ReadRequestsAsync(owner)).Received);
            await using var db = Database(app);
            Assert.False(await db.Set<MemberServiceRequest>().AnyAsync());
            Assert.False(await db.Set<MemberConsentProof>().AnyAsync());
            await AssertReturnWritesAsync(db, decisions: 0, requestEvents: 0);
        });

    [Fact]
    public Task ConsentActor_ReactivationAndWriteFailurePreserveAttemptOutcome() =>
        WithConsentActorAsync(async (app, cluster, probe, owner, employee, _) =>
        {
            using var browser = ConsentBrowser(app, employee);
            var form = await GetConsentFormAsync(browser, ConsentUrl(), requestOption: 0);
            await using var db = Database(app);
            var verifier = new AuditVerifier(app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            var before = await verifier.VerifyAsync();
            Assert.True(before.Ok);
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "AuditEvents" ADD CONSTRAINT reject_consent_actor_audit
                CHECK ("Action" <> 'organization.member_consent_decision') NOT VALID
                """);
            try
            {
                using var failed = await PostConsentAsync(browser, form.Submit("member_request"));
                Assert.Equal(ServiceUnavailable, failed.StatusCode);
                Assert.Null(failed.Headers.Location);
                await AssertUncertainSendAsync(failed);
                Assert.Equal(1, probe.AuditFailures);
                Assert.False(await db.Set<MemberConsentProof>().AnyAsync());
                Assert.False(await db.Set<MemberServiceRequest>().AnyAsync());
                await AssertReturnWritesAsync(db, decisions: 0, requestEvents: 0);
                Assert.Equal(before, await verifier.VerifyAsync());
                Assert.Empty((await ReadRequestsAsync(owner)).Received);
            }
            finally
            {
                await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "AuditEvents" DROP CONSTRAINT reject_consent_actor_audit""");
            }

            using var recovered = await PostConsentAsync(browser, form.Submit("member_request"));
            Assert.Equal(OK, recovered.StatusCode);
            Assert.Null(recovered.Headers.Location);
            var decision = await db.Set<MemberConsentDecision>().AsNoTracking().SingleAsync();
            Assert.True(decision.Approved);
            Assert.True(await db.Set<MemberConsentProof>().AnyAsync(p => p.AttemptId == decision.AttemptId));
            var calls = probe.Calls(decision.AttemptId);
            Assert.Equal(2, calls.Length);
            var committed = await verifier.VerifyAsync();
            Assert.True(committed.Ok);
            Assert.Equal(before.CheckedCount + 2, committed.CheckedCount);
            var request = Assert.Single((await ReadRequestsAsync(owner)).Received);
            var reads = probe.DecisionReads;
            var grain = cluster.Client.GetGrain<IMemberConsentGrain>(decision.AttemptId);
            await grain.AsReference<IGrainManagementExtension>().DeactivateOnIdle();

            using var replay = await PostConsentAsync(browser, form.Submit("member_request"));
            Assert.Equal(Conflict, replay.StatusCode);
            Assert.Null(replay.Headers.Location);
            var after = probe.Calls(decision.AttemptId);
            Assert.Equal(3, after.Length);
            Assert.NotEqual(calls[^1], after[^1]);
            Assert.Equal(reads + 1, probe.DecisionReads);
            Assert.Equal(committed, await verifier.VerifyAsync());
            Assert.Equal(request, Assert.Single((await ReadRequestsAsync(owner)).Received));
            Assert.Equal(request.Id, (await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync()).Id);
            await AssertReturnWritesAsync(db, decisions: 1, requestEvents: 1);
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
        });

    [Fact]
    public Task ConsentActor_LostReplyDoesNotDuplicateOrIssueAccess() =>
        CheckLostConsentReplyAsync(commit: false);

    [Fact]
    public Task ConsentActor_LostCommitConfirmationReloadsDecision() =>
        CheckLostConsentReplyAsync(commit: true);

    [Fact]
    public Task ConsentActor_LostCancelReplyDoesNotMentionASentRequestOrChangeEarlierOnes() =>
        WithConsentActorAsync(async (app, _, probe, owner, employee, _) =>
        {
            using var browser = ConsentBrowser(app, employee);
            var first = await GetConsentFormAsync(browser, ConsentUrl(), requestOption: 0);
            using (var sent = await PostConsentAsync(browser, first.Submit("member_request")))
                Assert.Equal(OK, sent.StatusCode);
            var pending = Assert.Single((await ReadRequestsAsync(owner)).Received);

            var second = await GetConsentFormAsync(browser, ConsentUrl());
            probe.LoseNextReceipt(commit: true);
            using var lost = await PostConsentAsync(browser, second.Submit("member_deny", selection: null));
            Assert.Equal(ServiceUnavailable, lost.StatusCode);
            Assert.Null(lost.Headers.Location);
            var page = await lost.Content.ReadAsStringAsync();
            Assert.Contains("Could not confirm the cancellation", page);
            Assert.DoesNotContain("request was sent", page);
            Assert.Equal(pending, Assert.Single((await ReadRequestsAsync(owner)).Received));
        });

    private static async Task AssertUncertainSendAsync(HttpResponseMessage response)
    {
        var page = await response.Content.ReadAsStringAsync();
        Assert.Contains("Could not confirm that the request was sent", page);
        Assert.Contains("""<a href="/app/catalog">""", page);
        Assert.DoesNotContain("no longer available", page);
        Assert.DoesNotContain("<form", page);
    }

    private static Task CheckLostConsentReplyAsync(bool commit) =>
        WithConsentActorAsync(async (app, _, probe, owner, employee, _) =>
        {
            using var browser = ConsentBrowser(app, employee);
            var form = await GetConsentFormAsync(browser, ConsentUrl(), requestOption: 0);
            probe.LoseNextReceipt(commit);
            using var lost = await PostConsentAsync(browser, form.Submit("member_request"));
            Assert.Equal(ServiceUnavailable, lost.StatusCode);
            Assert.Null(lost.Headers.Location);
            await AssertUncertainSendAsync(lost);

            await using var db = Database(app);
            var committed = await db.Set<MemberConsentDecision>().AsNoTracking().SingleAsync();
            var pending = Assert.Single((await ReadRequestsAsync(owner)).Received);
            Assert.Equal("pending", pending.Status);
            Assert.Single(probe.Calls(committed.AttemptId));
            Assert.Equal(1, probe.DecisionReads);
            await AssertReturnWritesAsync(db, decisions: 1, requestEvents: 1);

            using var retry = await PostConsentAsync(browser, form.Submit("member_request"));
            Assert.Equal(Conflict, retry.StatusCode);
            Assert.Null(retry.Headers.Location);
            var calls = probe.Calls(committed.AttemptId);
            Assert.Equal(2, calls.Length);
            Assert.Single(calls.Distinct());
            Assert.Equal(commit ? 2 : 1, probe.DecisionReads);
            Assert.Equal(pending, Assert.Single((await ReadRequestsAsync(owner)).Received));
            Assert.Equal(committed.Revision, (await db.Set<MemberConsentDecision>().AsNoTracking().SingleAsync()).Revision);
            await AssertReturnWritesAsync(db, decisions: 1, requestEvents: 1);
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
        });

    private static HttpClient ConsentAuditBrowser(WebApplication app, HttpClient browser, string trace, string address)
    {
        var client = new HttpClient(app.GetTestServer().CreateHandler(context =>
        {
            context.TraceIdentifier = trace;
            context.Connection.RemoteIpAddress = IPAddress.Parse(address);
        })) { BaseAddress = browser.BaseAddress };
        client.DefaultRequestHeaders.Add("Cookie", browser.DefaultRequestHeaders.GetValues("Cookie").Single());
        return client;
    }

    private static Task WithConsentActorAsync(
        Func<WebApplication, InProcessTestCluster, ConsentActorProbe, Account, Account, Guid, Task> run) =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            string? connection = null;
            var probe = new ConsentActorProbe();
            var builder = new InProcessTestClusterBuilder(1);
            builder.Options.ConfigureFileLogging = false;
            builder.ConfigureHost(host => host.Services.AddSerializer(serializers =>
                serializers.AddJsonSerializer(isSupported: type => type.Namespace?.StartsWith("Korat") == true)));
            builder.ConfigureSilo((_, silo) => silo.ConfigureServices(services =>
            {
                services.AddSingleton<IIncomingGrainCallFilter>(probe);
                services.AddDbContextFactory<KoratDbContext>(options =>
                    options.UseNpgsql(connection ?? throw new InvalidOperationException("Web database not ready."))
                        .AddInterceptors(probe));
                services.AddSingleton<TimeProvider>(clock);
                // The silo must receive audit origin through the grain call even in this in-process test.
                services.AddSingleton<IHttpContextAccessor>(new ConsentSiloHttpContext());
                services.AddSingleton<IAuditLog, AuditLogger>();
                services.AddScoped<EfOrganizationSharing>();
                services.AddScoped<OrganizationPublications>();
            }));
            await using var cluster = builder.Build();
            await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
            await using var app = await start(true, cluster.Client, beforeEntry: host =>
            {
                using var db = Database(host);
                connection = db.Database.GetDbConnection().ConnectionString;
            });
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            var publication = await ShareForConsentAsync(app, owner, reviewer, employee, "North");
            await run(app, cluster, probe, owner, employee, publication);
        }, useSpaceSharingGrain: true);

    private sealed class ConsentSiloHttpContext : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }

    private sealed class ConsentActorProbe : SaveChangesInterceptor, IIncomingGrainCallFilter,
        IDbCommandInterceptor, IDbTransactionInterceptor
    {
        private readonly ConcurrentQueue<(Guid Key, ActivationId Activation)> calls = new();
        private int auditFailures;

        internal int AuditFailures => Volatile.Read(ref auditFailures);
        internal ActivationId[] Calls(Guid key) => calls.Where(call => call.Key == key)
            .Select(call => call.Activation).ToArray();

        private int reads;
        private int loseReceipt;
        private int loseCommit;
        internal int DecisionReads => Volatile.Read(ref reads);

        internal void LoseNextReceipt(bool commit)
        {
            if (commit) Interlocked.Exchange(ref loseCommit, 1);
            else Interlocked.Exchange(ref loseReceipt, 1);
        }

        public ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            // Only the silo factory has this interceptor. Exclude inserts and HTTP-side reads.
            if (command.CommandText.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) &&
                command.CommandText.Contains("FROM \"MemberConsentDecisions\"", StringComparison.Ordinal))
                Interlocked.Increment(ref reads);
            return ValueTask.FromResult(result);
        }

        public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context is { } db && db.ChangeTracker.Entries<MemberConsentDecision>().Any() &&
                Interlocked.Exchange(ref loseCommit, 0) == 1)
                throw new TimeoutException();
            return Task.CompletedTask;
        }

        public async Task Invoke(IIncomingGrainCallContext context)
        {
            if (context.Grain is not IMemberConsentGrain grain ||
                context.InterfaceMethod?.Name != nameof(IMemberConsentGrain.SaveAsync))
            {
                await context.Invoke();
                return;
            }

            calls.Enqueue((grain.GetPrimaryKey(), context.TargetContext.ActivationId));
            await context.Invoke();
            // Commit succeeded at the silo. The HTTP host receives no receipt.
            if (Interlocked.Exchange(ref loseReceipt, 0) == 1)
                throw new TimeoutException();
        }

        public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Exception.GetBaseException() is PostgresException
                { SqlState: PostgresErrorCodes.CheckViolation, ConstraintName: "reject_consent_actor_audit" })
                Interlocked.Increment(ref auditFailures);
            return base.SaveChangesFailedAsync(eventData, cancellationToken);
        }
    }
}
