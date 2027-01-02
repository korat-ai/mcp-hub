using System.Net;
using System.Text.Json;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Core.Internal;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task RequestActor_HttpOwnerDecisionsAndRevoke() =>
        WithRequestActorAsync(async (app, _, probe, owner, employee, _) =>
        {
            await using var db = Database(app);
            var first = await NewActorRequestAsync(app, owner, employee);
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, first, "deny"));
            Assert.Equal(Conflict, await ActOnRequestAsync(owner, first, "deny"));
            Assert.Equal("denied", Assert.Single((await ReadRequestsAsync(employee)).Sent).Status);
            Assert.Equal(new[] { "deny", "deny" }, probe.Actions(first.Id));
            await AssertRequestActorAuditAsync(db, first.Id, "submit", "deny");

            var second = await NewActorRequestAsync(app, owner, employee);
            using var traced = RequestAuditAccount(app, owner, "request-review-approve", "192.0.2.41");
            Assert.Equal(NoContent, await ActOnRequestAsync(traced, second, "approve"));
            var approved = Assert.Single((await ReadRequestsAsync(employee)).Sent, r => r.Id == second.Id);
            Assert.Equal("approved", approved.Status);
            Assert.NotEqual(second.Version, approved.Version);
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            await NoCredentialsAsync(db);
            var audit = await db.AuditEvents.AsNoTracking().SingleAsync(row =>
                row.Action == AuditActions.MemberServiceRequest && row.TraceId == "request-review-approve");
            Assert.Equal(second.Id.ToString("N"), audit.TargetId);
            Assert.Equal(owner.Id, Guid.Parse(audit.ActorId));
            Assert.Equal("192.0.2.41", audit.SourceIp);

            Assert.Equal(Conflict, await ActOnRequestAsync(owner, second, "revoke"));
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, approved, "revoke"));
            Assert.Equal(Conflict, await ActOnRequestAsync(owner, approved, "revoke"));
            Assert.Equal("withdrawn", Assert.Single((await ReadRequestsAsync(employee)).Sent, r => r.Id == second.Id).Status);
            Assert.Equal(new[] { "approve", "revoke", "revoke", "revoke" }, probe.Actions(second.Id));
            Assert.Single(probe.Calls(second.Id).Distinct());
            await AssertRequestActorAuditAsync(db, second.Id, "submit", "approve", "revoke");

            var third = await NewActorRequestAsync(app, owner, employee);
            var statuses = await Task.WhenAll(ActOnRequestAsync(owner, third, "approve"), ActOnRequestAsync(owner, third, "deny"));
            Assert.True((statuses[0], statuses[1]) is (NoContent, Conflict) or (Conflict, NoContent));
            var winner = statuses[0] == NoContent ? "approve" : "deny";
            var result = Assert.Single((await ReadRequestsAsync(owner)).Received, r => r.Id == third.Id);
            Assert.Equal(winner == "approve" ? "approved" : "denied", result.Status);
            Assert.Equal(new[] { "approve", "deny" }, probe.Actions(third.Id).Order(StringComparer.Ordinal).ToArray());
            Assert.Single(probe.Calls(third.Id).Distinct());
            await AssertRequestActorAuditAsync(db, third.Id, "submit", winner);
        });

    [Fact]
    public Task RequestActor_HttpEmployeeWithdrawalSurvivesApprovalRace() =>
        WithRequestActorAsync(async (app, _, probe, owner, employee, _) =>
        {
            await using var db = Database(app);
            var earlier = await NewActorRequestAsync(app, owner, employee);
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, earlier, "approve"));
            // The employee still has the original pending version open after the owner approved.
            Assert.Equal(Conflict, await ActOnRequestAsync(employee, earlier with { Version = Guid.NewGuid() }, "withdraw"));
            Assert.Equal(NoContent, await ActOnRequestAsync(employee, earlier, "withdraw"));
            Assert.Equal(Conflict, await ActOnRequestAsync(employee, earlier, "withdraw"));
            Assert.Equal("withdrawn", Assert.Single((await ReadRequestsAsync(owner)).Received).Status);
            Assert.Equal(new[] { "approve", "withdraw", "withdraw", "withdraw" }, probe.Actions(earlier.Id));
            await AssertRequestActorAuditAsync(db, earlier.Id, "submit", "approve", "withdraw");

            var next = await NewActorRequestAsync(app, owner, employee);
            var statuses = await Task.WhenAll(ActOnRequestAsync(employee, next, "withdraw"), ActOnRequestAsync(owner, next, "approve"));
            Assert.Equal(NoContent, statuses[0]);
            Assert.True(statuses[1] is Conflict or NoContent);
            Assert.Equal("withdrawn", Assert.Single((await ReadRequestsAsync(owner)).Received, r => r.Id == next.Id).Status);
            Assert.Equal(new[] { "approve", "withdraw" }, probe.Actions(next.Id).Order(StringComparer.Ordinal).ToArray());
            Assert.Single(probe.Calls(next.Id).Distinct());
            await AssertRequestActorAuditAsync(db, next.Id, statuses[1] == Conflict
                ? ["submit", "withdraw"] : ["submit", "approve", "withdraw"]);
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            await NoCredentialsAsync(db);
        });

    [Fact]
    public Task RequestActor_HttpAuditFailureAndReactivation() =>
        WithRequestActorAsync(async (app, cluster, probe, owner, employee, _) =>
        {
            var request = await NewActorRequestAsync(app, owner, employee);
            await using var db = Database(app);
            var verifier = new AuditVerifier(app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            var before = await verifier.VerifyAsync();
            Assert.True(before.Ok);
            var stored = db.Set<MemberServiceRequest>().AsNoTracking();
            var pending = await stored.SingleAsync();
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "AuditEvents" ADD CONSTRAINT reject_request_actor_audit
                CHECK ("Action" <> 'organization.member_service_request') NOT VALID
                """);
            try
            {
                Assert.Equal(ServiceUnavailable, await ActOnRequestAsync(owner, request, "approve"));
                Assert.Equal(1, probe.AuditFailures);
                Assert.Single(probe.Calls(request.Id));
                Assert.Equivalent(pending, await stored.SingleAsync(), strict: true);
                Assert.Equal(before, await verifier.VerifyAsync());
            }
            finally
            {
                await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "AuditEvents" DROP CONSTRAINT reject_request_actor_audit""");
            }

            Assert.Equal(NoContent, await ActOnRequestAsync(owner, request, "approve"));
            var approved = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            Assert.Equal("approved", approved.Status);
            var activation = probe.Calls(request.Id)[^1];
            var reads = probe.Reads;
            var committed = await verifier.VerifyAsync();
            Assert.True(committed.Ok);
            Assert.Equal(before.CheckedCount + 1, committed.CheckedCount);
            var grain = cluster.Client.GetGrain<IMemberRequestGrain>(request.Id);
            await grain.AsReference<IGrainManagementExtension>().DeactivateOnIdle();

            Assert.Equal(Conflict, await ActOnRequestAsync(owner, request, "approve"));
            Assert.NotEqual(activation, probe.Calls(request.Id)[^1]);
            Assert.Equal(reads + 1, probe.Reads);
            Assert.Equal(approved, Assert.Single((await ReadRequestsAsync(owner)).Received));
            Assert.Equal(committed, await verifier.VerifyAsync());
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, approved, "revoke"));
            await AssertRequestActorAuditAsync(db, request.Id, "submit", "approve", "revoke");
        });

    [Fact]
    public Task RequestActor_HttpLostCommitConfirmation() =>
        WithRequestActorAsync(async (app, _, probe, owner, employee, _) =>
        {
            var request = await NewActorRequestAsync(app, owner, employee);
            await using var db = Database(app);
            probe.LoseNextCommit();
            Assert.Equal(ServiceUnavailable, await ActOnRequestAsync(owner, request, "approve"));
            var approved = Assert.Single((await ReadRequestsAsync(owner)).Received);
            Assert.Equal("approved", approved.Status);
            Assert.NotEqual(request.Version, approved.Version);
            var reads = probe.Reads;
            Assert.Single(probe.Calls(request.Id));
            Assert.Equal(Conflict, await ActOnRequestAsync(owner, request, "approve"));
            Assert.Equal(reads + 1, probe.Reads);
            Assert.Equal(2, probe.Calls(request.Id).Length);
            Assert.Equal(approved, Assert.Single((await ReadRequestsAsync(employee)).Sent));
            await AssertRequestActorAuditAsync(db, request.Id, "submit", "approve");
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            await NoCredentialsAsync(db);
        });

    [Fact]
    public Task RequestActor_HttpUnavailableBeforeWrite() =>
        WithRequestActorAsync(async (app, _, probe, owner, employee, _) =>
        {
            var request = await NewActorRequestAsync(app, owner, employee);
            await using var db = Database(app);
            probe.FailNextCall();
            Assert.Equal(ServiceUnavailable, await ActOnRequestAsync(owner, request, "deny"));
            Assert.Single(probe.Calls(request.Id));
            Assert.Equal(request, Assert.Single((await ReadRequestsAsync(owner)).Received));
            await AssertRequestActorAuditAsync(db, request.Id, "submit");
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, request, "deny"));
            Assert.Equal(2, probe.Calls(request.Id).Length);
            await AssertRequestActorAuditAsync(db, request.Id, "submit", "deny");
        });

    [Fact]
    public Task RequestActor_ExpiryDuringApprovalAndReplacementKeepTheOriginalClosed() =>
        WithRequestActorAsync(async (app, _, probe, owner, employee, _) =>
        {
            var first = await NewActorRequestAsync(app, owner, employee);
            var clock = Assert.IsType<ReviewClock>(app.Services.GetRequiredService<TimeProvider>());
            Assert.Equal(first.SubmittedAt.AddHours(24), first.ExpiresAt);
            clock.Now = first.ExpiresAt.AddSeconds(-2);
            using var currentOwner = await SignInAsync(app, "owner");
            using var currentEmployee = await SignInAsync(app, "employee");
            await using var db = Database(app);
            var verifier = new AuditVerifier(app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            var before = await verifier.VerifyAsync();
            Assert.True(before.Ok);

            // The approval and its audit row reached PostgreSQL just before
            // expiry. Time passes before the final check and commit.
            probe.OnApprovalSaved = () => clock.Now = first.ExpiresAt;
            Assert.Equal(Conflict, await ActOnRequestAsync(currentOwner, first, "approve"));
            Assert.Equal(first.ExpiresAt, clock.Now);
            Assert.Equal(before, await verifier.VerifyAsync());
            await AssertRequestActorPendingAsync(db, first);
            var original = Assert.Single(probe.Calls(first.Id));

            // Another transaction replaces the expired request. The active
            // writer for the original must observe its new persisted state.
            var next = await NewActorRequestAsync(app, currentOwner, currentEmployee);
            Assert.NotEqual(first.Id, next.Id);
            var expired = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(r => r.Id == first.Id);
            Assert.Equal("expired", expired.Status);
            Assert.NotEqual(first.Version, expired.Version);
            var reads = probe.Reads;
            Assert.Equal(Conflict, await ActOnRequestAsync(currentOwner, first, "approve"));
            Assert.Equal(new[] { original, original }, probe.Calls(first.Id));
            Assert.Equal(reads + 1, probe.Reads);
            Assert.Equal(next.Version, (await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(r => r.Id == next.Id)).Version);
            await AssertRequestActorAuditAsync(db, first.Id, "submit", "expire");
            await AssertRequestActorAuditAsync(db, next.Id, "submit");
            await NoCredentialsAsync(db);
        });

    private static async Task<RequestRow> NewActorRequestAsync(WebApplication app, Account owner, Account employee)
    {
        using var browser = ConsentBrowser(app, employee);
        await SubmitServiceRequestAsync(browser);
        return Assert.Single((await ReadRequestsAsync(owner)).Received, row => row.Status == "pending");
    }

    private static Account RequestAuditAccount(WebApplication app, Account account, string trace, string address)
    {
        var client = new HttpClient(app.GetTestServer().CreateHandler(context =>
        {
            context.TraceIdentifier = trace;
            context.Connection.RemoteIpAddress = IPAddress.Parse(address);
        })) { BaseAddress = account.Client.BaseAddress };
        foreach (var header in account.Client.DefaultRequestHeaders)
            client.DefaultRequestHeaders.Add(header.Key, header.Value);
        return account with { Client = client };
    }

    private static async Task AssertRequestActorAuditAsync(KoratDbContext db, Guid id, params string[] actions)
    {
        var target = id.ToString("N");
        var rows = await db.AuditEvents.AsNoTracking()
            .Where(row => row.Action == AuditActions.MemberServiceRequest && row.TargetId == target)
            .OrderBy(row => row.Seq).Select(row => row.DetailsJson).ToArrayAsync();
        Assert.Equal(actions, rows.Select(json =>
        {
            using var details = JsonDocument.Parse(json!);
            return details.RootElement.GetProperty("action").GetString();
        }).ToArray());
    }
}
