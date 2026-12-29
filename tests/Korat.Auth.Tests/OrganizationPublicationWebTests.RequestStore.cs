using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Spaces;
using Korat.Domain.Organizations;
using Korat.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OpenIddict.EntityFrameworkCore.Models;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task RequestStorePinsEveryIdentityAndRejectsChangedRegistrationEvenAfterRestoration() =>
        WithRequestStoreAsync(async (db, service, owner, member, command, _) =>
        {
            var publication = await db.Set<OrganizationPublication>().SingleAsync();
            var applications = db.Set<OpenIddictEntityFrameworkCoreApplication>();
            Task Reject(MemberConsentCommand attempt) => Assert.ThrowsAsync<SharingRejected>(() =>
                service.DecideConsentAsync(member, attempt, default));
            await Reject(command with { PublicationId = null, Fingerprint = null });
            await Reject(command with { Request = command.Request! with { Resource = ConsentOrigin + "/mcp/other" } });
            await Reject(command with { Request = command.Request! with { RedirectDigest = new string('A', 64) } });
            await applications.ExecuteUpdateAsync(x => x.SetProperty(a => a.Properties, """{"korat:dcr":true}"""));
            await Reject(command);
            await applications.ExecuteUpdateAsync(x => x.SetProperty(a => a.Properties, (string?)null));
            Assert.False(await db.Set<MemberConsentDecision>().AnyAsync());

            var revision = await service.DecideConsentAsync(member, command, default);
            var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            Assert.Equal(revision, request.ConsentRevision);
            Assert.Equal(command.ApplicationId, request.ApplicationId);
            Assert.Equal(command.ApplicationVersion, request.ApplicationVersion);
            Assert.Equal(command.ClientId, request.ClientId);
            Assert.Equal(command.Request!.RedirectDigest, request.RedirectDigest);
            Assert.Equal(command.Request.Resource, request.Resource);
            Assert.False(request.OfflineAccess);
            Assert.Equal(owner.Identity.User.Value, request.OwnerId);
            Assert.Equal(owner.LoginId, request.OwnerLoginId);
            Assert.Equal(member.Identity.User.Value, request.EmployeeId);
            Assert.Equal(member.LoginId, request.EmployeeLoginId);
            Assert.Equal(publication.RecipientGeneration, request.MemberGeneration);
            Assert.Equal(publication.RecipientAssignmentId, request.AssignmentId);
            Assert.Equal(publication.BindingId, request.BindingId);
            Assert.Equal(publication.Id, request.PublicationId);
            Assert.Equal(publication.CandidateId, request.CandidateId);
            Assert.Equal(publication.PublisherAssignmentId, request.PublisherAssignmentId);
            Assert.Equal(publication.PublisherPermissionId, request.PublisherPermissionId);
            Assert.Equal(publication.ReviewerAssignmentId, request.ReviewerAssignmentId);
            Assert.Equal(publication.ReviewerPermissionId, request.ReviewerPermissionId);
            Assert.Equal(publication.DefinitionDigest, request.DefinitionDigest);
            Assert.Equal(publication.SourceRevision, request.SourceRevision);
            Assert.Equal(publication.ExecutionBinding, request.ExecutionBinding);
            Assert.Equal(publication.Mode, request.Mode);
            Assert.Equal(publication.ServerId, request.ServerId);
            var offline = command with { AttemptId = Guid.NewGuid(), Request = command.Request with { OfflineAccess = true } };
            await service.DecideConsentAsync(member, offline, default);
            var sent = (await service.ServiceRequestsAsync(member, default)).Sent;
            Assert.Equal(2, sent.Count);
            var other = Assert.Single(sent, r => r.OfflineAccess);
            Assert.NotEqual(request.Id, other.Id);
            await service.DecideRequestAsync(owner, request.Id, request.Version, "approve", default);

            await applications.ExecuteUpdateAsync(x => x.SetProperty(a => a.ConcurrencyToken, "replaced"));
            await applications.ExecuteUpdateAsync(x => x.SetProperty(a => a.ConcurrencyToken, command.ApplicationVersion));
            Assert.Empty((await service.ServiceRequestsAsync(member, default)).Sent);
            Assert.Empty((await service.ServiceRequestsAsync(owner, default)).Received);
            Assert.All(await db.Set<MemberServiceRequest>().AsNoTracking().ToListAsync(), r => Assert.NotNull(r.RegistrationInvalidatedAt));
            await Assert.ThrowsAsync<SharingRejected>(() =>
                service.DecideRequestAsync(owner, other.Id, other.Version, "approve", default));
            await Reject(command);
            await service.DecideConsentAsync(member, command with { AttemptId = Guid.NewGuid() }, default);
            Assert.NotEqual(request.Id, Assert.Single((await service.ServiceRequestsAsync(owner, default)).Received).Id);
            await NoCredentialsAsync(db);
        });

    [Fact]
    public Task RequestStoreKeepsReviewIndependentOfEmployeeSessionAndFencesTheOriginalTab() =>
        WithRequestStoreAsync(async (db, service, owner, member, command, clock) =>
        {
            await service.DecideConsentAsync(member, command, default);
            var pending = Assert.Single((await service.ServiceRequestsAsync(member, default)).Sent);
            await service.DecideRequestAsync(owner, pending.Id, pending.Version, "approve", default);
            // The employee's tab still shows the original pending version.
            await service.DecideRequestAsync(member, pending.Id, pending.Version, "withdraw", default);
            Assert.Equal("withdrawn", Assert.Single((await service.ServiceRequestsAsync(owner, default)).Received).Status);
            await service.DecideConsentAsync(member, command with { AttemptId = Guid.NewGuid() }, default);
            var next = Assert.Single((await service.ServiceRequestsAsync(owner, default)).Received, r => r.Status == "pending");
            await Assert.ThrowsAsync<SharingRejected>(() =>
                service.DecideRequestAsync(member, next.Id, pending.Version, "withdraw", default));
            Assert.Equal(1, await db.AuthSessions.Where(s => s.Id == member.SessionId)
                .ExecuteUpdateAsync(x => x.SetProperty(s => s.RevokedAt, clock.Now)));
            clock.Now += TimeSpan.FromMinutes(6);
            await service.DecideRequestAsync(owner, next.Id, next.Version, "approve", default);
            var result = await service.ServiceRequestsAsync(owner, default);
            Assert.Equal(next.Id, Assert.Single(result.Received, r => r.Status == "approved").Id);
            var stale = await Assert.ThrowsAsync<SharingRejected>(() =>
                service.DecideRequestAsync(member, next.Id, next.Version, "withdraw", default));
            Assert.Equal(SharingFailure.Unauthenticated, stale.Reason);
        });

    [Fact]
    public Task RequestStoreSerializesDuplicateSendsOwnerDecisionsAndRacingWithdrawal() =>
        WithRequestStoreAsync(async (db, service, owner, member, command, _) =>
        {
            static async Task<bool> Compete(Task action)
            {
                try { await action; return true; }
                catch (SharingRejected e) when (e.Reason == SharingFailure.Conflict) { return false; }
            }
            Task<Guid> Send() => service.DecideConsentAsync(member, command with { AttemptId = Guid.NewGuid() }, default);
            var sends = await Task.WhenAll(Compete(Send()), Compete(Send()));
            Assert.Single(sends, won => won);
            Assert.Single(await db.Set<MemberConsentDecision>().ToListAsync());
            var first = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            var votes = await Task.WhenAll(
                Compete(service.DecideRequestAsync(owner, first.Id, first.Version, "approve", default)),
                Compete(service.DecideRequestAsync(owner, first.Id, first.Version, "deny", default)));
            Assert.Single(votes, won => won);
            var decided = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            Assert.Equal(votes[0] ? "approved" : "denied", decided.Status);
            Assert.Equal(first.ExpiresAt, decided.ExpiresAt);
            Assert.Equal(owner.Identity.User.Value, decided.DecidedBy);
            Assert.NotEqual(first.Version, decided.Version);
            Assert.Equal(2, await db.AuditEvents.CountAsync(e => e.Action == AuditActions.MemberServiceRequest));
            if (votes[0])
            {
                Assert.False(await Compete(Send()));
                Assert.False(await Compete(service.DecideRequestAsync(member, first.Id, Guid.NewGuid(), "withdraw", default)));
                await service.DecideRequestAsync(member, first.Id, first.Version, "withdraw", default);
            }

            await Send();
            var second = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(r => r.Id != first.Id);
            var race = await Task.WhenAll(
                Compete(service.DecideRequestAsync(owner, second.Id, second.Version, "approve", default)),
                Compete(service.DecideRequestAsync(member, second.Id, second.Version, "withdraw", default)));
            Assert.True(race[1]);
            var final = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(r => r.Id == second.Id);
            Assert.Equal("withdrawn", final.Status);
            Assert.NotNull(final.WithdrawnAt);
            Assert.Equal(race[0], final.DecidedAt.HasValue);
            Assert.False(await Compete(service.DecideRequestAsync(owner, second.Id, final.Version, "approve", default)));
            var audit = await db.AuditEvents.Where(e => e.Action == AuditActions.MemberServiceRequest &&
                e.TargetId == second.Id.ToString("N")).ToListAsync();
            Assert.Equal(race[0] ? 3 : 2, audit.Count);
            foreach (var row in audit)
            {
                Assert.Equal(second.SpaceId, row.SpaceId);
                using var json = JsonDocument.Parse(row.DetailsJson!);
                Assert.Equal(3, json.RootElement.EnumerateObject().Count());
                Assert.Equal(second.PublicationId, json.RootElement.GetProperty("publicationId").GetGuid());
                Assert.Equal(second.CandidateId, json.RootElement.GetProperty("candidateId").GetGuid());
                var action = json.RootElement.GetProperty("action").GetString();
                Assert.Contains(action, new[] { "submit", "approve", "withdraw" });
                Assert.Equal((action == "approve" ? owner : member).Identity.User.ToString(), row.ActorId);
            }
        });

    [Fact]
    public Task RequestStoreAuditFailuresRollBackEachWriteAndHistoryBlocksDestructiveDowngrade() =>
        WithRequestStoreAsync(async (db, service, owner, member, command, _) =>
        {
            const string failAudit = """
                ALTER TABLE "AuditEvents" ADD CONSTRAINT reject_request_audit
                    CHECK ("Action" <> 'organization.member_service_request') NOT VALID
                """;
            const string allowAudit = """ALTER TABLE "AuditEvents" DROP CONSTRAINT reject_request_audit""";
            var before = await db.AuditChainHead.AsNoTracking().SingleAsync();
            await db.Database.ExecuteSqlRawAsync(failAudit);
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() => service.DecideConsentAsync(member, command, default));
            Assert.Equal("reject_request_audit", Assert.IsType<PostgresException>(failure.GetBaseException()).ConstraintName);
            Assert.False(await db.Set<MemberConsentDecision>().AnyAsync());
            Assert.False(await db.Set<MemberServiceRequest>().AnyAsync());
            Assert.Equal(before.LastSeq, (await db.AuditChainHead.AsNoTracking().SingleAsync()).LastSeq);
            await db.Database.ExecuteSqlRawAsync(allowAudit);
            await service.DecideConsentAsync(member, command, default);
            var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            await db.Database.ExecuteSqlRawAsync(failAudit);
            await Assert.ThrowsAsync<DbUpdateException>(() =>
                service.DecideRequestAsync(owner, request.Id, request.Version, "approve", default));
            Assert.Equal("pending", (await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync()).Status);
            Assert.Equal(before.LastSeq + 2, (await db.AuditChainHead.AsNoTracking().SingleAsync()).LastSeq);
            await db.Database.ExecuteSqlRawAsync(allowAudit);
            await service.DecideRequestAsync(member, request.Id, request.Version, "withdraw", default);
            var blocked = await Assert.ThrowsAsync<PostgresException>(() =>
                db.GetService<IMigrator>().MigrateAsync("20261214102027_AddMemberConsentDecisions"));
            Assert.Contains("request history", blocked.MessageText);
            Assert.Equal("withdrawn", (await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync()).Status);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RequestStoreRechecksDeadlinesAfterWaitingOnAuditLock(bool directoryExpiry) =>
        WithRequestStoreAsync(async (db, service, owner, member, command, clock) =>
        {
            await service.DecideConsentAsync(member, command, default);
            var expires = clock.Now + (directoryExpiry ? DirectoryFixtureLifetime : TimeSpan.FromSeconds(4));
            if (!directoryExpiry)
            {
                await db.Database.ExecuteSqlAsync($"""
                    UPDATE "MemberServiceRequests" SET "SubmittedAt" = {expires.AddHours(-24)}, "ExpiresAt" = {expires}
                    """);
            }
            var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            var before = await db.AuditChainHead.AsNoTracking().SingleAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var tx = await db.Database.BeginTransactionAsync(timeout.Token);
            await db.Database.ExecuteSqlRawAsync("""SELECT "Id" FROM "AuditChainHead" FOR UPDATE""", timeout.Token);
            var decision = service.DecideRequestAsync(owner, request.Id, request.Version, "approve", timeout.Token);
            // Wait for a real competing transaction on this test database, with
            // no clock advance until the owner is blocked inside StageAsync.
            while (!await db.Database.SqlQueryRaw<bool>("""
                SELECT EXISTS (SELECT 1 FROM pg_stat_activity
                    WHERE datname = current_database() AND pg_backend_pid() = ANY(pg_blocking_pids(pid))) AS "Value"
                """).SingleAsync(timeout.Token))
            {
                Assert.False(decision.IsCompleted);
                await Task.Delay(10, timeout.Token);
                await db.Database.ExecuteSqlRawAsync("SELECT pg_stat_clear_snapshot()", timeout.Token);
            }
            Assert.True(clock.Now < expires);
            clock.Now = expires.AddSeconds(2);
            if (directoryExpiry)
            {
                Assert.True(clock.Now < request.ExpiresAt && clock.Now < command.ExpiresAt);
                Assert.True(clock.Now < owner.ProofExpiresAt && clock.Now < member.ProofExpiresAt);
            }
            await tx.CommitAsync(timeout.Token);
            var failed = await Assert.ThrowsAsync<SharingRejected>(() => decision);
            Assert.Equal(SharingFailure.Conflict, failed.Reason);
            Assert.Equal(before.LastSeq, (await db.AuditChainHead.AsNoTracking().SingleAsync()).LastSeq);
            Assert.Equal("pending", (await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync()).Status);
            var inbox = await service.ServiceRequestsAsync(owner, default);
            if (directoryExpiry)
            {
                Assert.Empty(inbox.Received);
                Assert.Empty((await service.ServiceRequestsAsync(member, default)).Sent);
                return;
            }
            Assert.Equal("expired", Assert.Single(inbox.Received).Status);
            await service.DecideConsentAsync(member, command with { AttemptId = Guid.NewGuid() }, default);
            var all = await db.Set<MemberServiceRequest>().AsNoTracking().ToListAsync();
            Assert.Equal(request.Id, Assert.Single(all, r => r.Status == "expired").Id);
            Assert.NotEqual(request.Id, Assert.Single(all, r => r.Status == "pending").Id);
            Assert.Equal(3, await db.AuditEvents.CountAsync(e => e.Action == AuditActions.MemberServiceRequest));
        }, directoryExpiry);

    // Leave real-clock admission checks enough time for setup, while keeping the
    // directory deadline earlier than the five-minute attempt and ten-minute proof.
    private static readonly TimeSpan DirectoryFixtureLifetime = TimeSpan.FromMinutes(3);

    private static async Task<DateTimeOffset> PrepareDirectoryAsync(KoratDbContext db, IDbContextFactory<KoratDbContext> factory,
        ReviewClock clock, Guid organizationId, Account reviewer, Account employee, TimeSpan? remainingLifetime = null)
    {
        using var state = JsonDocument.Parse(await db.Database.SqlQuery<string>($"""
            SELECT "StateJson" AS "Value" FROM "Organizations" WHERE "Id" = {organizationId}
            """).SingleAsync());
        var config = state.RootElement.GetProperty("Configuration").Deserialize<DirectoryConfiguration>()!;
        var page = new DirectoryPage(config.Source, 1, 1, 1, [
            new("r", new(new(reviewer.Id), config.Issuer, "reviewer"), null, [], true),
            new("e", new(new(employee.Id), config.Issuer, "employee"), null, [], true)]);
        var observed = remainingLifetime is { } lifetime
            ? clock.Now - config.MaximumAge + lifetime
            : clock.Now;
        await new EfOrganizationDirectory(factory, clock).ApplyAsync(Guid.NewGuid(),
            new ReconcileDirectory(config.Source, 1, observed, [], [], [page]));
        return observed + config.MaximumAge;
    }

    private static Task WithRequestStoreAsync(
        Func<KoratDbContext, OrganizationPublications, SharingActor, SharingActor, MemberConsentCommand, ReviewClock, Task> test,
        bool directoryExpiry = false, bool expectNoCredentials = true, bool secondService = false) =>
        WithFreshDatabaseAsync(async connection =>
        {
            var clock = new ReviewClock();
            await using var app = await StartAsync(connection, clock);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            var space = await EnableAsync(owner);
            await using var db = Database(app);
            var factory = app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            if (directoryExpiry)
                await PrepareDirectoryAsync(db, factory, clock, space.OrganizationId!.Value, reviewer, employee,
                    DirectoryFixtureLifetime);
            var review = await InviteAsync(owner, space, reviewer);
            var audience = await InviteAsync(owner, space, employee);
            await AddSourceAsync(app, space.SpaceId);
            var id = await SubmitAsync(owner, owner, await AssignmentAsync(owner, review, audience));
            Assert.Equal(NoContent, await ActAsync(reviewer, id, "approve"));
            if (secondService)
            {
                var second = await AddSourceAsync(app, space.SpaceId, name: SourceName + " Status");
                var anotherId = await SubmitAsync(owner, owner, await AssignmentAsync(owner, review, audience, serverId: second.Id.Value));
                Assert.Equal(NoContent, await ActAsync(reviewer, anotherId, "approve"));
            }
            var client = new OpenIddictEntityFrameworkCoreApplication
            {
                Id = Guid.NewGuid().ToString(), ClientId = ConsentClientId, ClientType = "public",
                ConcurrencyToken = Guid.NewGuid().ToString(), RedirectUris = JsonSerializer.Serialize(new[] { ConsentCallback })
            };
            db.Add(client);
            await db.SaveChangesAsync();
            await using var scope = app.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            async Task<SharingActor> Actor(Account account)
            {
                var context = new DefaultHttpContext { RequestServices = services };
                context.Request.Headers.Cookie = account.Client.DefaultRequestHeaders.GetValues("Cookie").Single();
                return Assert.IsType<SharingActor>(await services.GetRequiredService<OrganizationSsoProof>().ResolveAsync(context, default));
            }
            var service = services.GetRequiredService<OrganizationPublications>();
            var member = await Actor(employee);
            var selected = Assert.Single((await service.ConsentOptionsAsync(member, default)).Publications,
                publication => !secondService || publication.Listing.Id == id);
            var redirectDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ConsentCallback)));
            var command = new MemberConsentCommand(Guid.NewGuid(), clock.Now.AddMinutes(5), client.Id, client.ClientId,
                new string('B', 64), client.ConcurrencyToken, id, OrganizationPublications.ConsentFingerprint(selected),
                new(ConsentOrigin + "/mcp", redirectDigest, false));
            await test(db, service, await Actor(owner), member, command, clock);
            if (expectNoCredentials) await NoCredentialsAsync(db);
            Assert.True((await new AuditVerifier(factory).VerifyAsync()).Ok);
        });
}
