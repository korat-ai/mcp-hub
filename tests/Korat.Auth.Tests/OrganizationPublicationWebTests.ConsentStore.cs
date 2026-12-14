using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
    public Task MemberConsentStoreBindsTheReviewedSelectionAndProtectsReplayHistory() =>
        WithConsentStoreAsync(async (db, service, actor, command, choices) =>
        {
            var selected = choices[0];
            var revision = await service.DecideConsentAsync(actor, command, default);
            var decision = await db.Set<MemberConsentDecision>().AsNoTracking().SingleAsync();
            Assert.True(decision.Approved);
            Assert.Equal(command.AttemptId, decision.AttemptId);
            Assert.Equal(revision, decision.Revision);
            Assert.NotEqual(selected.Review.Revision, decision.Revision);
            Assert.Equal(actor.Identity.User.Value, decision.AccountId);
            Assert.Equal(actor.LoginId, decision.LoginId);
            Assert.Equal(command.ApplicationId, decision.ApplicationId);
            Assert.Equal(command.ApplicationVersion, decision.ApplicationVersion);
            Assert.Equal(command.RequestDigest, decision.RequestDigest);
            Assert.Equal(command.ExpiresAt.UtcTicks / 10, decision.ExpiresAt.UtcTicks / 10);
            Assert.Equal(selected.Assignment.Member.Organization.Value, decision.OrganizationId);
            Assert.Equal(selected.Assignment.Member.Generation, decision.MemberGeneration);
            Assert.Equal(selected.Assignment.AssignmentId, decision.AssignmentId);
            Assert.Equal(selected.Assignment.BindingId, decision.BindingId);
            Assert.Equal(selected.Review.Service.Space.Value, decision.SpaceId);
            Assert.Equal(selected.Listing.Id, decision.PublicationId);
            Assert.Equal(selected.Review.Revision, decision.CandidateId);
            Assert.Equal(command.Fingerprint, decision.Fingerprint);
            var entry = await db.AuditEvents.SingleAsync(e => e.Action == AuditActions.MemberConsentDecision);
            Assert.Equal(revision.ToString("N"), entry.TargetId);
            Assert.Equal(actor.Identity.User.ToString(), entry.ActorId);
            Assert.Equal(decision.SpaceId, entry.SpaceId);
            Assert.Equal(AuditOutcomes.Success, entry.Outcome);
            Assert.DoesNotContain(command.ClientId, entry.DetailsJson);
            Assert.DoesNotContain(actor.SessionId.ToString("N"), entry.DetailsJson);
            Assert.False(await db.Set<OpenIddictEntityFrameworkCoreAuthorization>().AnyAsync());
            Assert.False(await db.Set<OpenIddictEntityFrameworkCoreToken>().AnyAsync());
            Assert.False(await db.AgentClients.AnyAsync());
            Assert.False(await db.AccessRequests.AnyAsync());
            Assert.False(await db.Grants.AnyAsync());

            // The DCR reaper must remain free to remove an unused registration.
            Assert.Equal(1, await db.Set<OpenIddictEntityFrameworkCoreApplication>().ExecuteDeleteAsync());
            Assert.True(await db.Set<MemberConsentDecision>().AnyAsync());
            var migrator = db.GetService<IMigrator>();
            const string prior = "20261214075418_AddOrganizationPublications";
            var failure = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(prior));
            Assert.Contains("member consent attempts", failure.MessageText);
            Assert.True(await db.Set<MemberConsentDecision>().AnyAsync());
            await db.Database.ExecuteSqlRawAsync("""
                UPDATE "MemberConsentDecisions" SET "DecidedAt" = now() - interval '2 minutes',
                    "ExpiresAt" = now() - interval '1 minute'
                """);
            await migrator.MigrateAsync(prior);
            await db.Database.MigrateAsync();
            Assert.Empty(await db.Set<MemberConsentDecision>().ToListAsync());
            Assert.Equal(choices.Count, (await service.ConsentOptionsAsync(actor, default)).Publications.Count);
            Assert.True(await db.AuditEvents.AnyAsync(e => e.TargetId == entry.TargetId));
        });

    [Fact]
    public Task MemberConsentStoreRejectsStaleAuthorityAndChangedRegistration() =>
        WithConsentStoreAsync(async (db, service, actor, command, choices) =>
        {
            Task Reject(MemberConsentCommand stale) =>
                Assert.ThrowsAsync<SharingRejected>(() => service.DecideConsentAsync(actor, stale, default));
            await Reject(command with { PublicationId = choices[1].Listing.Id });
            await Reject(command with { Fingerprint = null });
            await Reject(command with { ClientId = "another-client" });
            await Reject(command with { ApplicationId = Guid.NewGuid().ToString() });
            await Reject(command with { ExpiresAt = actor.ProofExpiresAt.AddSeconds(1) });

            var user = db.Users.Where(u => u.Id == actor.Identity.User);
            await user.ExecuteUpdateAsync(x => x.SetProperty(u => u.DisplayName, "Changed account label"));
            await Reject(command);
            var fresh = (await service.ConsentOptionsAsync(actor, default)).Publications;
            var first = fresh.Single(p => p.Listing.Id == command.PublicationId);
            command = command with { Fingerprint = OrganizationPublications.ConsentFingerprint(first) };
            await db.Set<OpenIddictEntityFrameworkCoreApplication>().ExecuteUpdateAsync(x =>
                x.SetProperty(a => a.ConcurrencyToken, "new-registration-version"));
            await Reject(command);
            command = command with { ApplicationVersion = "new-registration-version" };
            await db.Set<OrganizationPublication>().Where(p => p.Id == first.Listing.Id)
                .ExecuteUpdateAsync(x => x.SetProperty(p => p.WithdrawnAt, DateTimeOffset.UtcNow));
            await Reject(command);
            Assert.Equal(choices[1].Listing.Id, Assert.Single((await service.ConsentOptionsAsync(actor, default)).Publications).Listing.Id);
            await db.Set<OpenIddictEntityFrameworkCoreApplication>().ExecuteDeleteAsync();
            await Reject(command with { PublicationId = null, Fingerprint = null });
            Assert.False(await db.Set<MemberConsentDecision>().AnyAsync());
            Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.MemberConsentDecision));
        });

    [Fact]
    public Task MemberConsentStoreHasOneWinnerAcrossChoicesOrDenial() =>
        WithConsentStoreAsync(async (db, service, actor, command, choices) =>
        {
            var other = command with { PublicationId = choices[1].Listing.Id,
                Fingerprint = OrganizationPublications.ConsentFingerprint(choices[1]) };
            var deny = command with { PublicationId = null, Fingerprint = null };
            var denial = await service.DecideConsentAsync(actor, deny, default);
            foreach (var replay in new[] { command, other, deny })
            {
                var rejected = await Assert.ThrowsAsync<SharingRejected>(() => service.DecideConsentAsync(actor, replay, default));
                Assert.Equal(SharingFailure.Conflict, rejected.Reason);
            }
            var denied = await db.Set<MemberConsentDecision>().SingleAsync();
            Assert.False(denied.Approved);
            Assert.Null(denied.PublicationId);
            Assert.Null(denied.SpaceId);
            Assert.Null(denied.Fingerprint);
            var audit = await db.AuditEvents.SingleAsync(e => e.Action == AuditActions.MemberConsentDecision);
            Assert.Equal(denial.ToString("N"), audit.TargetId);
            Assert.Equal(AuditOutcomes.Denied, audit.Outcome);

            foreach (var competitor in new[] { other, deny })
            {
                var attempt = Guid.NewGuid();
                async Task<Guid?> Decide(MemberConsentCommand input)
                {
                    try { return await service.DecideConsentAsync(actor, input with { AttemptId = attempt }, default); }
                    catch (SharingRejected e) when (e.Reason == SharingFailure.Conflict) { return null; }
                }
                var results = await Task.WhenAll(Decide(command), Decide(competitor));
                var winner = Assert.Single(results, r => r.HasValue);
                var row = await db.Set<MemberConsentDecision>().SingleAsync(d => d.AttemptId == attempt);
                Assert.Equal(winner, row.Revision);
                Assert.Equal((results[0].HasValue ? command : competitor).PublicationId, row.PublicationId);
                Assert.True(await db.AuditEvents.AnyAsync(e => e.TargetId == row.Revision.ToString("N")));
            }
            Assert.Equal(3, await db.AuditEvents.CountAsync(e => e.Action == AuditActions.MemberConsentDecision));
        });

    [Fact]
    public Task MemberConsentStoreRollsBackReceiptAndAuditWhenAttemptExpiresDuringWrite()
    {
        var clock = new ReviewClock();
        var observer = new ExpireConsentAfterWrite(clock);
        return WithConsentStoreAsync(async (db, service, actor, command, _) =>
        {
            var head = await db.AuditChainHead.AsNoTracking().SingleAsync();
            // PostgreSQL rounds timestamps down to whole microseconds. A final
            // sub-microsecond must not become a failed CHECK constraint and 500.
            clock.Now = new DateTimeOffset(clock.Now.UtcTicks / 10 * 10, TimeSpan.Zero);
            var lastTick = command with { ExpiresAt = clock.Now.AddTicks(1) };
            await Assert.ThrowsAsync<SharingRejected>(() => service.DecideConsentAsync(actor, lastTick, default));
            var rejected = await Assert.ThrowsAsync<SharingRejected>(() => service.DecideConsentAsync(actor, command, default));
            Assert.Equal(SharingFailure.Conflict, rejected.Reason);
            Assert.True(clock.Now >= command.ExpiresAt);
            Assert.True(clock.Now < actor.ProofExpiresAt);
            Assert.False(await db.Set<MemberConsentDecision>().AnyAsync());
            Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.MemberConsentDecision));
            Assert.Equal(head.LastSeq, (await db.AuditChainHead.AsNoTracking().SingleAsync()).LastSeq);
        }, clock, observer);
    }

    private sealed class ExpireConsentAfterWrite(ReviewClock clock) : SaveChangesInterceptor
    {
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<MemberConsentDecision>().Any())
                clock.Now = clock.Now.AddMinutes(5).AddTicks(10);
            return new(result);
        }
    }

    private static Task WithConsentStoreAsync(
        Func<KoratDbContext, OrganizationPublications, SharingActor, MemberConsentCommand,
            IReadOnlyList<RecipientPublication>, Task> test, ReviewClock? clock = null, IInterceptor? observer = null) =>
        WithFreshDatabaseAsync(async connection =>
        {
            clock ??= new ReviewClock();
            await using var app = await StartAsync(connection, clock, observer);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            using var second = await SignInAsync(app, "second");
            await ShareForConsentAsync(app, owner, reviewer, employee, "Operations");
            await ShareForConsentAsync(app, second, reviewer, employee, "Billing");

            await using var db = Database(app);
            var client = new OpenIddictEntityFrameworkCoreApplication
            {
                Id = Guid.NewGuid().ToString(), ClientId = "synthetic-consent-client",
                ConcurrencyToken = Guid.NewGuid().ToString()
            };
            db.Add(client);
            await db.SaveChangesAsync();
            await using var scope = app.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var context = new DefaultHttpContext { RequestServices = services };
            context.Request.Headers.Cookie = employee.Client.DefaultRequestHeaders.GetValues("Cookie").Single();
            var actor = await services.GetRequiredService<OrganizationSsoProof>().ResolveAsync(context, default);
            Assert.NotNull(actor);
            var service = services.GetRequiredService<OrganizationPublications>();
            var choices = (await service.ConsentOptionsAsync(actor, default)).Publications;
            Assert.Equal(2, choices.Count);
            Assert.Equal(choices[0].Listing.Name, choices[1].Listing.Name);
            Assert.False(await db.Set<MemberConsentDecision>().AnyAsync());
            var command = new MemberConsentCommand(Guid.NewGuid(), clock.Now.AddMinutes(5), client.Id, client.ClientId,
                new string('A', 64), client.ConcurrencyToken, choices[0].Listing.Id,
                OrganizationPublications.ConsentFingerprint(choices[0]));
            await test(db, service, actor, command, choices);
        });
}
