using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Persistence.Tests.Infrastructure;

namespace Korat.Persistence.Tests;

public sealed class SessionRepositoryTests
{
    private readonly PersistenceTestFixture _fixture = new();

    [Fact]
    public async Task UpsertAndGetSession_RoundTripsMetadataOnly()
    {
        var repository = _fixture.CreateRepository();
        var session = CreateSession();

        await repository.UpsertSessionAsync(session);
        var loaded = await repository.GetSessionAsync(session.Id);

        Assert.NotNull(loaded);
        Assert.Equal(SessionStatus.Active, loaded.Status);
        Assert.Equal(42, loaded.BytesClientToServer);
        Assert.Equal(24, loaded.BytesServerToClient);
    }

    [Fact]
    public async Task ListSessions_ReturnsPersistedRowsForSpace()
    {
        var repository = _fixture.CreateRepository();
        var spaceId = SpaceId.New();
        var session = CreateSession(spaceId);
        await repository.UpsertSessionAsync(session);

        var listed = await repository.ListSessionsAsync(spaceId);
        Assert.Single(listed);
    }

    /// <summary>A hub that runs since then still knows the way of a session that was closed silently.</summary>
    [Fact]
    public async Task ListRoutableSessions_HasThoseThatWereClosedSilentlySinceTheOldestHubStarted()
    {
        var repository = _fixture.CreateRepository();
        var spaceId = SpaceId.New();
        var started = DateTimeOffset.UtcNow.AddDays(-3);
        string[] expected =
        [
            await SaveAsync(null, -1),
            await SaveAsync(SessionCloseReason.ServiceRestart, 1),
            await SaveAsync(SessionCloseReason.Abandoned, 1)
        ];
        await SaveAsync(SessionCloseReason.ServiceRestart, -1);
        await SaveAsync(SessionCloseReason.Abandoned, -1);
        await SaveAsync(SessionCloseReason.Completed, 1);

        var listed = await repository.ListRoutableSessionsAsync(spaceId, started);

        Assert.Equal(expected.Order(), listed.Select(s => s.Id.Value).Order());
        Assert.Equal(expected[0], Assert.Single(await repository.ListSessionsAsync(spaceId, includeClosed: false)).Id.Value);

        async Task<string> SaveAsync(SessionCloseReason? reason, int minutesLater)
        {
            var session = CreateSession(spaceId);
            if (reason is not null)
                (session.Status, session.CloseReason, session.EndedAt) =
                    (SessionStatus.Closed, reason, started.AddMinutes(minutesLater));
            await repository.UpsertSessionAsync(session);
            return session.Id.Value;
        }
    }

    private static RelaySession CreateSession(SpaceId? spaceId = null) => new()
    {
        Id = SessionId.New(),
        SpaceId = spaceId ?? SpaceId.New(),
        GrantId = GrantId.New(),
        ConsumerId = ConsumerId.New(),
        McpServerId = McpServerId.New(),
        ClientNodeId = NodeId.New(),
        PublisherNodeId = NodeId.New(),
        HomeGatewayId = GatewayId.New(),
        Status = SessionStatus.Active,
        StartedAt = DateTimeOffset.UtcNow,
        BytesClientToServer = 42,
        BytesServerToClient = 24
    };
}
