using System.Security.Cryptography;
using System.Text;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Oauth;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.EntityFrameworkCore.Models;
using static Korat.Auth.Tests.TestPostgres;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData("missing")]
    [InlineData("revoked")]
    [InlineData("owner properties")]
    [InlineData("invalid properties")]
    [InlineData("extra scope")]
    [InlineData("invalid scopes")]
    [InlineData("wrong subject")]
    [InlineData("wrong creation time")]
    [InlineData("wrong application")]
    [InlineData("substituted row")]
    public Task LiveBindingRejectsMissingOrInconsistentAuthorization(string change) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            await CommitActivationAsync(first, member, command);
            var (key, activation, request) = await ReadLiveBindingKeyAsync(db, command);
            Assert.NotNull(await ResolveLiveBindingForTestAsync(second, key));
            var authorizations = db.Set<OpenIddictEntityFrameworkCoreAuthorization>();
            var row = authorizations.Where(a => a.Id == key.AuthorizationId);
            if (change == "substituted row")
            {
                // Keep the correct app, subject, status and scopes but pin
                // another row carrying a different activation's properties.
                var replacement = await row.AsNoTracking().SingleAsync();
                replacement.Id = Guid.NewGuid().ToString();
                replacement.Properties = $$"""{"korat:kind":"member","korat:activation":"{{Guid.NewGuid():N}}"}""";
                db.Add(replacement).Property<string>("ApplicationId").CurrentValue = request.ApplicationId;
                await db.SaveChangesAsync();
                Assert.Equal(1, await db.Set<MemberActivation>().Where(a => a.Id == key.ActivationId)
                    .ExecuteUpdateAsync(update => update.SetProperty(a => a.AuthorizationId, replacement.Id)));
                key = key with { AuthorizationId = replacement.Id };
            }
            else
            {
                var affected = change switch
                {
                    "missing" => await row.ExecuteDeleteAsync(),
                    "revoked" => await row.ExecuteUpdateAsync(update => update.SetProperty(a => a.Status, Statuses.Revoked)),
                    "owner properties" => await row.ExecuteUpdateAsync(update => update.SetProperty(a => a.Properties,
                        $$"""{"korat:kind":"member","korat:activation":"{{activation.Id:N}}","{{KoratOAuthConstants.AuthorizationSpaceProperty}}":"{{request.SpaceId}}"}""")),
                    "invalid properties" => await row.ExecuteUpdateAsync(update => update.SetProperty(a => a.Properties, "{")),
                    "extra scope" => await row.ExecuteUpdateAsync(update => update.SetProperty(a => a.Scopes,
                        $$"""["{{KoratOAuthConstants.McpScope}}","{{Scopes.OfflineAccess}}"]""")),
                    "invalid scopes" => await row.ExecuteUpdateAsync(update => update.SetProperty(a => a.Scopes, "[null]")),
                    "wrong subject" => await row.ExecuteUpdateAsync(update => update.SetProperty(a => a.Subject, $"{request.EmployeeId:D}")),
                    "wrong creation time" => await row.ExecuteUpdateAsync(update => update.SetProperty(a => a.CreationDate,
                        activation.IssuedAt.UtcDateTime.AddSeconds(1))),
                    "wrong application" => await row.ExecuteUpdateAsync(update =>
                        update.SetProperty(a => EF.Property<string?>(a, "ApplicationId"), (string?)null)),
                    _ => throw new ArgumentOutOfRangeException(nameof(change))
                };
                Assert.Equal(1, affected);
            }
            var before = await CaptureLiveBindingStoreAsync(db);
            Assert.Null(await ResolveLiveBindingForTestAsync(second, key));
            Assert.Equal(before, await CaptureLiveBindingStoreAsync(db));
            await AssertNoLiveBindingCredentialsAsync(db);
        });

    [Theory]
    [InlineData("original receipt")]
    [InlineData("fresh receipt")]
    [InlineData("reused digest")]
    [InlineData("same digest lowercase fresh")]
    [InlineData("same digest lowercase original")]
    [InlineData("noncanonical fresh digest")]
    [InlineData("late assignment")]
    [InlineData("late publication")]
    [InlineData("late review")]
    [InlineData("request version")]
    [InlineData("grant consumer")]
    [InlineData("grant status")]
    [InlineData("path expiry")]
    [InlineData("activation expiry")]
    [InlineData("candidate")]
    public Task LiveBindingRejectsOneInconsistentSavedFact(string change) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            await CommitActivationAsync(first, member, command);
            var (key, activation, request) = await ReadLiveBindingKeyAsync(db, command);
            Assert.NotNull(await ResolveLiveBindingForTestAsync(second, key));
            var receipts = db.Set<MemberConsentDecision>();
            var publication = db.Set<OrganizationPublication>().Where(p => p.Id == request.PublicationId);
            var afterRequest = request.SubmittedAt.AddSeconds(1);
            var grants = db.Grants.Where(g => g.Id == activation.GrantId);
            var activations = db.Set<MemberActivation>().Where(a => a.Id == key.ActivationId);
            var affected = change switch
            {
                "original receipt" => await receipts.Where(d => d.Revision == request.ConsentRevision)
                    .ExecuteUpdateAsync(update => update.SetProperty(d => d.LoginId, owner.LoginId)),
                "fresh receipt" => await receipts.Where(d => d.Revision == activation.ConsentRevision)
                    .ExecuteUpdateAsync(update => update.SetProperty(d => d.CandidateId, Guid.NewGuid())),
                "reused digest" => await receipts.Where(d => d.Revision == activation.ConsentRevision)
                    .ExecuteUpdateAsync(update => update.SetProperty(d => d.RequestDigest, consent.RequestDigest)),
                "same digest lowercase fresh" => await receipts.Where(d => d.Revision == activation.ConsentRevision)
                    .ExecuteUpdateAsync(update => update.SetProperty(d => d.RequestDigest, consent.RequestDigest.ToLowerInvariant())),
                "same digest lowercase original" => await receipts.Where(d => d.Revision == request.ConsentRevision)
                    .ExecuteUpdateAsync(update => update.SetProperty(d => d.RequestDigest, command.Consent.RequestDigest.ToLowerInvariant())),
                "noncanonical fresh digest" => await receipts.Where(d => d.Revision == activation.ConsentRevision)
                    .ExecuteUpdateAsync(update => update.SetProperty(d => d.RequestDigest, new string('a', 64))),
                "late assignment" => await publication.ExecuteUpdateAsync(update => update.SetProperty(p => p.AssignedAt, afterRequest)),
                "late publication" => await publication.ExecuteUpdateAsync(update => update.SetProperty(p => p.SubmittedAt, afterRequest)),
                "late review" => await publication.ExecuteUpdateAsync(update => update.SetProperty(p => p.DecidedAt, afterRequest)),
                "request version" => await db.Set<MemberServiceRequest>().Where(r => r.Id == request.Id)
                    .ExecuteUpdateAsync(update => update.SetProperty(r => r.Version, Guid.NewGuid())),
                "grant consumer" => await grants.ExecuteUpdateAsync(update => update.SetProperty(g => g.ConsumerId,
                    "unrelated-test-consumer")),
                "grant status" => await grants.ExecuteUpdateAsync(update => update
                    .SetProperty(g => g.Status, GrantStatus.Revoked).SetProperty(g => g.RevokedAt, clock.Now)),
                // Still in the future, so checking only expiry would pass.
                "path expiry" => await activations.ExecuteUpdateAsync(update =>
                    update.SetProperty(a => a.PathExpiresAt, request.ExpiresAt)),
                // Access ends with its request or lasts until it is revoked. Nothing issues another date.
                "activation expiry" => await activations.ExecuteUpdateAsync(update =>
                    update.SetProperty(a => a.ExpiresAt, request.ExpiresAt.AddHours(1))),
                "candidate" => await db.Set<OrganizationPublication>().Where(p => p.Id == request.PublicationId)
                    .ExecuteUpdateAsync(update => update.SetProperty(p => p.CandidateId, Guid.NewGuid())),
                _ => throw new ArgumentOutOfRangeException(nameof(change))
            };
            Assert.Equal(1, affected);
            var before = await CaptureLiveBindingStoreAsync(db);
            Assert.Null(await ResolveLiveBindingForTestAsync(second, key));
            Assert.Equal(before, await CaptureLiveBindingStoreAsync(db));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LiveBindingNeverAcceptsOneReceiptInBothRoles(bool retiredActivation) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            // Both decisions have the same employee, application, publication
            // and timestamp. Only their roles and requested scopes differ.
            var one = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var issued = (await CommitActivationAsync(first, member, one)).Activation;
            var another = FreshActivationConsent(consent, clock) with
            {
                Request = consent.Request! with { OfflineAccess = true }
            };
            var two = await ApproveForActivationAsync(db, service, owner, member, another, clock);
            if (retiredActivation)
            {
                await service.DecideRequestAsync(member, one.RequestId, one.ApprovedVersion, "withdraw", default);
                await CommitActivationAsync(first, member, two);
            }
            var (key, _, _) = await ReadLiveBindingKeyAsync(db, retiredActivation ? two : one);
            Assert.NotNull(await ResolveLiveBindingForTestAsync(second, key));

            if (retiredActivation)
                Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                    UPDATE "MemberServiceRequests" SET "ConsentRevision" = {issued.ConsentRevision}
                    WHERE "Id" = {two.RequestId}
                    """));
            else
                Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                    UPDATE "MemberActivations" SET "ConsentRevision" =
                        (SELECT "ConsentRevision" FROM "MemberServiceRequests" WHERE "Id" = {two.RequestId})
                    WHERE "Id" = {issued.Id}
                    """));
            Assert.Null(await ResolveLiveBindingForTestAsync(second, key));
        });

    [Fact]
    public Task LiveBindingRequiresAnExactActiveStatusInStorage() =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            await CommitActivationAsync(first, member, command);
            var (key, activation, _) = await ReadLiveBindingKeyAsync(db, command);
            Assert.NotNull(await ResolveLiveBindingForTestAsync(second, key));
            // Some of these spellings materialize as enum value zero (Active).
            foreach (var status in new[] { "", "0", "active", " Active ", "Unknown", "Revoked" })
            {
                Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                    UPDATE "Grants" SET "Status" = {status} WHERE "Id" = {activation.GrantId}
                    """));
                Assert.Null(await ResolveLiveBindingForTestAsync(second, key));
            }
        });

    [Fact]
    public Task LiveBindingDeniesUnreadableRegistrationProperties() =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            await CommitActivationAsync(first, member, command);
            var (key, _, request) = await ReadLiveBindingKeyAsync(db, command);
            Assert.NotNull(await ResolveLiveBindingForTestAsync(second, key));
            foreach (var invalid in new[] { "[", """{"name":"\u0000"}""", """{"value":1e140000}""" })
            {
                Assert.Equal(1, await db.Set<OpenIddictEntityFrameworkCoreApplication>()
                    .Where(a => a.Id == key.ApplicationId)
                    .ExecuteUpdateAsync(update => update.SetProperty(a => a.Properties, invalid)));
                Assert.Null(await ResolveLiveBindingForTestAsync(second, key));
                // Even if a damaged snapshot lost the registry tombstone,
                // reading invalid JSON must give the same unavailable result.
                Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                    UPDATE "MemberServiceRequests" SET "RegistrationInvalidatedAt" = NULL
                    WHERE "Id" = {request.Id} AND "RegistrationInvalidatedAt" IS NOT NULL
                    """));
                Assert.Null(await ResolveLiveBindingForTestAsync(second, key));
            }
        });

    [Fact]
    public Task LiveBindingRejectsAChangedSourceAndApplicationEvenAfterRestoration() =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var other = Assert.Single((await service.ConsentOptionsAsync(member, default)).Publications,
                item => item.Listing.Id != consent.PublicationId);
            var oneCommand = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var twoCommand = await ApproveForActivationAsync(db, service, owner, member, FreshActivationConsent(consent, clock) with
            {
                PublicationId = other.Listing.Id, Fingerprint = OrganizationPublications.ConsentFingerprint(other)
            }, clock);
            await CommitActivationAsync(first, member, oneCommand);
            await CommitActivationAsync(first, member, twoCommand);
            var (one, _, _) = await ReadLiveBindingKeyAsync(db, oneCommand);
            var (two, _, _) = await ReadLiveBindingKeyAsync(db, twoCommand);
            Assert.NotNull(await ResolveLiveBindingForTestAsync(second, one));
            var intact = Assert.IsType<LiveMemberBinding>(await ResolveLiveBindingForTestAsync(second, two));

            var sources = new EfMetadataRepository(first.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            var source = await sources.GetMcpServerAsync(new(one.ServerId));
            Assert.NotNull(source);
            source.RemoteUrl = SourceUrl + "/revised";
            await sources.UpsertMcpServerAsync(source);
            Assert.Null(await ResolveLiveBindingForTestAsync(second, one));
            Assert.Equal(intact, await ResolveLiveBindingForTestAsync(second, two));
            source.RemoteUrl = SourceUrl;
            await sources.UpsertMcpServerAsync(source);
            Assert.Null(await ResolveLiveBindingForTestAsync(second, one));
            Assert.Equal(intact, await ResolveLiveBindingForTestAsync(second, two));

            var app = db.Set<OpenIddictEntityFrameworkCoreApplication>().Where(a => a.Id == two.ApplicationId);
            Assert.Equal(1, await app.ExecuteUpdateAsync(update => update.SetProperty(a => a.ConcurrencyToken, "new-version")));
            Assert.Null(await ResolveLiveBindingForTestAsync(second, two));
            Assert.Equal(1, await app.ExecuteUpdateAsync(update => update.SetProperty(a => a.ConcurrencyToken, consent.ApplicationVersion)));
            Assert.NotNull((await db.Set<MemberServiceRequest>().AsNoTracking()
                .SingleAsync(r => r.Id == twoCommand.RequestId)).RegistrationInvalidatedAt);
            Assert.Null(await ResolveLiveBindingForTestAsync(second, two));
            await AssertNoLiveBindingCredentialsAsync(db);
        }, secondService: true);

    [Fact]
    public Task LiveBindingRejectsAReplacedLocalProfileEvenAfterRestoration() =>
        WithLocalProfileActivationAsync(async (db, second, _, key, profileId, _) =>
        {
            var profiles = db.Set<OrganizationPublisherProfile>().Where(p => p.ServerId == key.ServerId);
            Assert.Equal(1, await profiles.ExecuteUpdateAsync(update => update.SetProperty(p => p.ProfileId, Guid.NewGuid())));
            Assert.Null(await ResolveLiveBindingForTestAsync(second, key));
            Assert.Equal(1, await profiles.ExecuteUpdateAsync(update => update.SetProperty(p => p.ProfileId, profileId)));
            Assert.Null(await ResolveLiveBindingForTestAsync(second, key));
        });

    private static Task WithLocalProfileActivationAsync(
        Func<KoratDbContext, IServiceProvider, ReviewClock, MemberBindingKey, Guid, Func<Task>, Task> run,
        SessionId? expectedClosed = null) =>
        WithLocalProfileApprovalsAsync((db, services, clock, key, profileId, withdraw, _) =>
            run(db, services, clock, key, profileId, withdraw), expectedClosed is { } id ? [id] : []);

    private static Task WithLocalProfileApprovalsAsync(
        Func<KoratDbContext, IServiceProvider, ReviewClock, MemberBindingKey, Guid, Func<Task>,
            Func<Task<MemberBindingKey>>, Task> run, params SessionId[] expectedClosed) =>
        WithFreshDatabaseAsync(async connection =>
        {
            var clock = new ReviewClock();
            await using var app = await StartConsentHostAsync(connection, clock: clock);
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var audience = await InviteAsync(owner, space, employee);
            await using var db = Database(app);
            var node = NodeId.New();
            db.Nodes.Add(new NodeRecord
            {
                Id = node.Value, Kind = NodeKind.Publisher, SpaceId = space.SpaceId,
                DisplayName = "Synthetic publisher", CreatedAt = clock.Now, UpdatedAt = clock.Now
            });
            await db.SaveChangesAsync();
            var server = new McpServer
            {
                Id = McpServerId.New(), SpaceId = new(space.SpaceId), PublisherNodeId = node,
                DisplayName = SourceName, LaunchCommand = "synthetic-launch-marker",
                CreatedAt = clock.Now, UpdatedAt = clock.Now
            };
            await new EfMetadataRepository(app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>())
                .UpsertMcpServerAsync(server);
            var source = Assert.IsType<PublicationSourceSnapshot>(
                await PublicationSourceReader.ReadAsync(db, server.SpaceId, server.Id));
            var profileId = Guid.NewGuid();
            db.Add(new OrganizationPublisherProfile
            {
                BindingId = space.BindingId!.Value, ServerId = server.Id.Value, SourceRevision = source.Revision,
                NodeId = node.Value, ProfileId = profileId
            });
            await db.SaveChangesAsync();
            var id = await SubmitAsync(owner, owner, await AssignmentAsync(owner, review, audience));
            Assert.Equal(NoContent, await ActAsync(reviewer, id, "approve"));

            await using var scope = app.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            async Task<SharingActor> Actor(Account account)
            {
                var ctx = new DefaultHttpContext { RequestServices = services };
                ctx.Request.Headers.Cookie = account.Client.DefaultRequestHeaders.GetValues("Cookie").Single();
                return Assert.IsType<SharingActor>(await services.GetRequiredService<OrganizationSsoProof>().ResolveAsync(ctx, default));
            }
            var service = services.GetRequiredService<OrganizationPublications>();
            var member = await Actor(employee);
            var publication = Assert.Single((await service.ConsentOptionsAsync(member, default)).Publications);
            var client = await db.Set<OpenIddictEntityFrameworkCoreApplication>().AsNoTracking().SingleAsync();
            var redirectDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ConsentCallback)));
            var consent = new MemberConsentCommand(Guid.NewGuid(), clock.Now.AddMinutes(5), client.Id!, client.ClientId!,
                new string('B', 64), client.ConcurrencyToken!, id, OrganizationPublications.ConsentFingerprint(publication),
                new(ConsentOrigin + "/mcp", redirectDigest, false));
            var command = await ApproveForActivationAsync(db, service, await Actor(owner), member, consent, clock);
            await using var first = BuildActivationProvider(connection, clock);
            await using var second = BuildActivationProvider(connection, clock);
            await CommitActivationAsync(first, member, command);
            var (key, _, request) = await ReadLiveBindingKeyAsync(db, command);
            var original = Assert.IsType<LiveMemberBinding>(await ResolveLiveBindingForTestAsync(second, key));
            Assert.Equal("localProfile", original.Mode);
            Assert.Equal(request.ExecutionBinding, original.ExecutionBinding);

            async Task<MemberBindingKey> Reapprove()
            {
                var replacement = await ApproveForActivationAsync(db, service, await Actor(owner), member,
                    FreshActivationConsent(consent, clock), clock);
                await CommitActivationAsync(first, member, replacement);
                return (await ReadLiveBindingKeyAsync(db, replacement)).Key;
            }
            await run(db, second, clock, key, profileId, () =>
                service.DecideRequestAsync(member, command.RequestId, command.ApprovedVersion, "withdraw", default),
                Reapprove);
            await AssertNoLiveBindingCredentialsAsync(db, expectedClosed);
        });
}
