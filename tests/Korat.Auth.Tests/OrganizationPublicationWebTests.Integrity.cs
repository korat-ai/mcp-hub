using Korat.Cloud.Security.Audit;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task LocalReviewRequiresOneOperatorProfileForThisBindingNodeAndRevision() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection);
            await RegisterConsentClientAsync(app);
            app.Configuration[RequestSwitch] = "true";
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var recipient = await SignInAsync(app, "recipient");
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var audience = await InviteAsync(owner, space, recipient);
            await using var db = Database(app);
            var now = DateTimeOffset.UtcNow;
            var node = NodeId.New();
            db.Nodes.Add(new NodeRecord
            {
                Id = node.Value, Kind = NodeKind.Publisher, SpaceId = space.SpaceId,
                DisplayName = "Synthetic publisher", CreatedAt = now, UpdatedAt = now
            });
            await db.SaveChangesAsync();
            var server = new McpServer
            {
                Id = McpServerId.New(), SpaceId = new(space.SpaceId), PublisherNodeId = node,
                DisplayName = SourceName, LaunchCommand = "synthetic-launch-marker",
                LaunchArguments = "--synthetic-argument-marker", CreatedAt = now, UpdatedAt = now,
            };
            var repository = new EfMetadataRepository(app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            await repository.UpsertMcpServerAsync(server);
            var source = await PublicationSourceReader.ReadAsync(db, server.SpaceId, server.Id);
            Assert.NotNull(source);
            Assert.Empty(Assert.Single((await ReadServicesAsync(owner)).Managed).Sources);
            var profile = Guid.NewGuid();
            async Task RegisterAsync(string publisher, Guid sourceRevision)
            {
                var registration = new OrganizationPublisherProfile
                {
                    BindingId = space.BindingId!.Value, ServerId = server.Id.Value,
                    NodeId = publisher, SourceRevision = sourceRevision, ProfileId = profile
                };
                db.Add(registration);
                await db.SaveChangesAsync();
                Assert.NotEqual(Guid.Empty, registration.Revision);
                db.Entry(registration).State = EntityState.Detached;
            }

            await RegisterAsync(NodeId.New().Value, source.Revision);
            Assert.Empty(Assert.Single((await ReadServicesAsync(owner)).Managed).Sources);
            await db.Set<OrganizationPublisherProfile>().ExecuteDeleteAsync();
            await RegisterAsync(node.Value, Guid.NewGuid());
            Assert.Empty(Assert.Single((await ReadServicesAsync(owner)).Managed).Sources);
            await db.Set<OrganizationPublisherProfile>().ExecuteDeleteAsync();
            await RegisterAsync(node.Value, source.Revision);
            var assign = await AssignmentAsync(owner, review, audience);
            Assert.Equal(source.Revision, assign.SourceRevision);
            Assert.NotNull(assign.ProfileRevision);
            Assert.Equal(Conflict, await PostAsync(owner.Client, Services + "/assign", assign with { ProfileRevision = null }));
            Assert.Equal(BadRequest, await PostAsync(owner.Client, Services + "/assign", new
            {
                assign.AccountId, assign.OperationId, assign.BindingId, assign.ServerId, assign.SourceRevision,
                assign.ReviewerAssignmentId, assign.RecipientAssignmentId
            }));
            var id = await SubmitAsync(owner, owner, assign);
            Assert.Equal(NoContent, await ActAsync(reviewer, id, "approve"));
            Assert.Equal("localProfile", Assert.Single((await ReadServicesAsync(recipient)).Catalog).Mode);
            await AssertListingAsync(db, recipient, id, space, "localProfile");
            using var browser = ConsentBrowser(app, recipient);
            await SubmitServiceRequestAsync(browser);
            var original = Assert.Single((await ReadRequestsAsync(owner)).Received);
            Assert.Equal("localProfile", original.Mode);
            foreach (var account in new[] { owner, reviewer, recipient })
            {
                var json = await account.Client.GetStringAsync(Services) + await account.Client.GetStringAsync(Requests);
                Assert.DoesNotContain(server.LaunchCommand, json);
                Assert.DoesNotContain(server.LaunchArguments, json);
                Assert.DoesNotContain(profile.ToString(), json);
                Assert.DoesNotContain(node.Value, json);
            }

            await db.Set<OrganizationPublisherProfile>().ExecuteDeleteAsync();
            Assert.Empty((await ReadServicesAsync(recipient)).Catalog);
            await RegisterAsync(node.Value, source.Revision);
            await AssertListingDeniedAsync(recipient.Client, id);
            Assert.Empty((await ReadServicesAsync(recipient)).Catalog);
            Assert.Empty((await ReadRequestsAsync(owner)).Received);
            Assert.Empty((await ReadRequestsAsync(recipient)).Sent);
            Assert.Equal(NotFound, await ActOnRequestAsync(owner, original, "approve"));
            await NoCredentialsAsync(db);
            await WithdrawStaleAsync(owner, id);
            var next = await AssignmentAsync(owner, review, audience);
            Assert.NotEqual(assign.ProfileRevision, next.ProfileRevision);
            Assert.Equal(Conflict, await PostAsync(owner.Client, Services + "/assign",
                assign with { OperationId = Guid.NewGuid() }));
            var nextId = await SubmitAsync(owner, owner, next);
            await db.Set<OrganizationPublisherProfile>().ExecuteUpdateAsync(
                x => x.SetProperty(p => p.ProfileId, Guid.NewGuid()));
            await db.Set<OrganizationPublisherProfile>().ExecuteUpdateAsync(x => x.SetProperty(p => p.ProfileId, profile));
            Assert.Equal(Conflict, await ActAsync(reviewer, nextId, "approve"));
            await WithdrawStaleAsync(owner, nextId);
            var current = await AssignmentAsync(owner, review, audience);
            Assert.NotEqual(next.ProfileRevision, current.ProfileRevision);
            await db.Nodes.Where(n => n.Id == node.Value).ExecuteUpdateAsync(x => x.SetProperty(n => n.Kind, NodeKind.Agent));
            await db.Nodes.Where(n => n.Id == node.Value).ExecuteUpdateAsync(x => x.SetProperty(n => n.Kind, NodeKind.Publisher));
            Assert.False(await db.Set<OrganizationPublisherProfile>().AnyAsync());
            Assert.Empty(Assert.Single((await ReadServicesAsync(owner)).Managed).Sources);

            server.LaunchArguments = "fixture\u001freserved";
            await repository.UpsertMcpServerAsync(server);
            source = await PublicationSourceReader.ReadAsync(db, server.SpaceId, server.Id);
            Assert.NotNull(source);
            await RegisterAsync(node.Value, source.Revision);
            Assert.Empty(Assert.Single((await ReadServicesAsync(owner)).Managed).Sources);
        });

    [Fact]
    public Task FailedAuditCannotPublishAndRetryCommitsOneDecisionBeforeSafeDowngrade() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartAsync(connection);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var recipient = await SignInAsync(app, "recipient");
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var audience = await InviteAsync(owner, space, recipient);
            await AddSourceAsync(app, space.SpaceId);
            var assign = await AssignmentAsync(owner, review, audience);
            var id = await SubmitAsync(owner, owner, assign);
            var approve = new Operation(reviewer.Id, Guid.NewGuid());
            await using var db = Database(app);
            var verifier = new AuditVerifier(app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            var before = await verifier.VerifyAsync();
            Assert.True(before.Ok);

            // Fail only the new audit insert, with previous audit rows left intact.
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "AuditEvents" ADD CONSTRAINT "SyntheticAuditOutage"
                    CHECK ("Action" <> 'organization.publication') NOT VALID
                """);
            try
            {
                var ex = await Assert.ThrowsAsync<DbUpdateException>(() => ActAsync(reviewer, id, "approve", approve));
                var failure = Assert.IsType<PostgresException>(ex.GetBaseException());
                Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
                Assert.Equal("SyntheticAuditOutage", failure.ConstraintName);
            }
            finally
            {
                await db.Database.ExecuteSqlRawAsync("""
                    ALTER TABLE "AuditEvents" DROP CONSTRAINT "SyntheticAuditOutage"
                    """);
            }
            Assert.Equal(before, await verifier.VerifyAsync());
            Assert.Empty((await ReadServicesAsync(recipient)).Catalog);
            Assert.Equal("pending", Assert.Single((await ReadServicesAsync(reviewer)).Work).Status);
            Assert.False(await db.Set<OrganizationPublicationChange>().AnyAsync(c => c.OperationId == approve.OperationId));
            Assert.Equal(NoContent, await ActAsync(reviewer, id, "approve", approve));
            Assert.Equal(NoContent, await ActAsync(reviewer, id, "approve", approve));
            await AssertChangeAsync(db, reviewer.Id, approve.OperationId, id, "approve");
            var after = await verifier.VerifyAsync();
            Assert.True(after.Ok);
            Assert.Equal(before.CheckedCount + 1, after.CheckedCount);
            Assert.Equal(id, Assert.Single((await ReadServicesAsync(recipient)).Catalog).Id);

            const string prior = "20261214072747_AddPublicationSourceRevision";
            var migrator = db.GetService<IMigrator>();
            var exDown = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(prior));
            Assert.Contains("Withdraw publications", exDown.MessageText);
            // The migrations after the one that refused are already undone. Today's code needs them.
            await db.Database.MigrateAsync();
            Assert.Equal(id, Assert.Single((await ReadServicesAsync(recipient)).Catalog).Id);
            Assert.Equal(NoContent, await ActAsync(reviewer, id, "withdraw"));
            var retired = await verifier.VerifyAsync();
            Assert.True(retired.Ok);
            Assert.Equal(after.CheckedCount + 1, retired.CheckedCount);
            await migrator.MigrateAsync(prior);
            await db.Database.MigrateAsync();
            Assert.Empty((await ReadServicesAsync(recipient)).Catalog);
            Assert.Equal(retired, await verifier.VerifyAsync());
        });
}
