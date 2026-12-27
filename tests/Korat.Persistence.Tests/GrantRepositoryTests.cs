using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Persistence.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;
using UserId = Korat.Domain.Auth.UserId;

namespace Korat.Persistence.Tests;

public sealed class GrantRepositoryTests
{
    private readonly PersistenceTestFixture _fixture = new();

    [Fact]
    public async Task UpsertAndGetActiveGrant_RoundTrips()
    {
        var repository = _fixture.CreateRepository();
        var spaceId = SpaceId.New();
        var agentId = ConsumerId.New();
        var serverId = McpServerId.New();
        var grant = CreateActive(spaceId, agentId, serverId);

        await repository.UpsertGrantAsync(grant);
        var active = await repository.GetActiveGrantAsync(spaceId, agentId, serverId);

        Assert.NotNull(active);
        Assert.Equal(grant.Id, active.Id);
    }

    [Fact]
    public async Task ApproveAccessRequest_RejectsDuplicateActiveGrant()
    {
        var repository = _fixture.CreateRepository();
        var spaceId = SpaceId.New();
        var agentId = ConsumerId.New();
        var serverId = McpServerId.New();
        var request = new AccessRequest
        {
            Id = AccessRequestId.New(),
            SpaceId = spaceId,
            ConsumerId = agentId,
            McpServerId = serverId,
            RequestedByNodeId = NodeId.New(),
            PublisherNodeId = NodeId.New(),
            RequestedAt = DateTimeOffset.UtcNow
        };
        var firstGrant = CreateActive(spaceId, agentId, serverId);
        StateTransitions.ApproveAccessRequest(request, UserId.New(), DateTimeOffset.UtcNow);
        await repository.ApproveAccessRequestAsync(request, firstGrant);

        var secondRequest = new AccessRequest
        {
            Id = AccessRequestId.New(),
            SpaceId = spaceId,
            ConsumerId = agentId,
            McpServerId = serverId,
            RequestedByNodeId = NodeId.New(),
            PublisherNodeId = NodeId.New(),
            RequestedAt = DateTimeOffset.UtcNow
        };
        StateTransitions.ApproveAccessRequest(secondRequest, UserId.New(), DateTimeOffset.UtcNow);
        var secondGrant = CreateActive(spaceId, agentId, serverId, GrantId.New());

        await Assert.ThrowsAsync<KoratDomainException>(() =>
            repository.ApproveAccessRequestAsync(secondRequest, secondGrant));
    }

    /// <summary>
    /// The unique index on active grants makes the order of the two writes matter, so this runs
    /// against PostgreSQL: the old permission has to be closed before the new one is inserted.
    /// </summary>
    [SkippableFact]
    public async Task ApproveAccessRequest_ReplacesAGrantOfAnotherDefinition_InPostgres()
    {
        await using var pg = new PostgreSqlBuilder("postgres:16-alpine").Build();
        string? unavailable = null;
        try { await pg.StartAsync(); }
        catch (Exception ex) { unavailable = $"Docker/Postgres container unavailable: {ex.Message}"; }
        Skip.If(unavailable is not null, unavailable);

        var options = new DbContextOptionsBuilder<KoratDbContext>().UseNpgsql(pg.GetConnectionString()).Options;
        await using (var db = new KoratDbContext(options))
            await db.Database.MigrateAsync();
        var repository = new EfMetadataRepository(new Factory(options));

        var (spaceId, agentId, serverId) = (SpaceId.New(), ConsumerId.New(), McpServerId.New());
        await using (var db = new KoratDbContext(options))
        {
            db.Spaces.Add(new SpaceRecord
            {
                Id = spaceId.Value,
                OwnerUserId = UserId.New().Value.ToString("N"),
                DisplayName = "test-space",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var outdated = CreateActive(spaceId, agentId, serverId, digest: "definition-1");
        await repository.ApproveAccessRequestAsync(Approved(outdated), outdated);
        var current = CreateActive(spaceId, agentId, serverId, digest: "definition-2");
        await repository.ApproveAccessRequestAsync(Approved(current), current);

        Assert.Equal(current.Id, (await repository.GetActiveGrantAsync(spaceId, agentId, serverId))!.Id);
        await using (var db = new KoratDbContext(options))
        {
            var closed = await db.Grants.SingleAsync(g => g.Id == outdated.Id.Value);
            Assert.Equal(GrantStatus.Revoked, closed.Status);
            Assert.NotNull(closed.RevokedAt);
            Assert.Null(closed.RevokedByUserId);
        }

        var duplicate = CreateActive(spaceId, agentId, serverId, digest: "definition-2");
        await Assert.ThrowsAsync<KoratDomainException>(() =>
            repository.ApproveAccessRequestAsync(Approved(duplicate), duplicate));
    }

    private static AccessRequest Approved(Grant grant)
    {
        var request = new AccessRequest
        {
            Id = AccessRequestId.New(),
            SpaceId = grant.SpaceId,
            ConsumerId = grant.ConsumerId,
            McpServerId = grant.McpServerId,
            RequestedByNodeId = NodeId.New(),
            PublisherNodeId = NodeId.New(),
            RequestedAt = DateTimeOffset.UtcNow
        };
        StateTransitions.ApproveAccessRequest(request, UserId.New(), DateTimeOffset.UtcNow);
        return request;
    }

    private sealed class Factory(DbContextOptions<KoratDbContext> options) : IDbContextFactory<KoratDbContext>
    {
        public KoratDbContext CreateDbContext() => new(options);
    }

    private static Grant CreateActive(SpaceId spaceId, ConsumerId agentId, McpServerId serverId, GrantId? id = null,
        string digest = "") => new()
    {
        Id = id ?? GrantId.New(),
        SpaceId = spaceId,
        ConsumerId = agentId,
        McpServerId = serverId,
        ApprovedByUserId = UserId.New(),
        ApprovedAt = DateTimeOffset.UtcNow,
        ApprovedDefinitionDigest = digest
    };
}
