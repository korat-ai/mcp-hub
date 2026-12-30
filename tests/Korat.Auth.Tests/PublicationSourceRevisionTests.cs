using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using static Korat.Auth.Tests.TestPostgres;

namespace Korat.Auth.Tests;

public sealed class PublicationSourceRevisionTests
{
    private static readonly DateTimeOffset PublishedAt = new(2026, 12, 14, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public Task StdioDefinitionEditAndRestore_YieldFreshSnapshotsEvenWithTrackedRow() =>
        WithRepositoryAsync(async (repository, db) =>
        {
            var server = NewStdioServer();
            await repository.UpsertMcpServerAsync(server);
            var original = await ReadPublishedAsync(db, server);
            Assert.Equal(server.LaunchArguments, original.Server.LaunchArguments);
            Assert.Null(await PublicationSourceReader.ReadAsync(db, SpaceId.New(), server.Id));

            // Pin the original entity in the reader's context while the repository writes in new contexts.
            var tracked = await db.McpServers.SingleAsync(row => row.Id == server.Id.Value);
            var originalArguments = tracked.LaunchArguments;

            server.LastSeenAt = server.UpdatedAt = PublishedAt.AddMinutes(1);
            await repository.UpsertMcpServerAsync(server);
            var heartbeat = await ReadPublishedAsync(db, server);
            Assert.Equal(server.LastSeenAt, heartbeat.Server.LastSeenAt);
            Assert.Equal(original.Revision, heartbeat.Revision);

            server.LaunchArguments = "--mode=edited";
            await repository.UpsertMcpServerAsync(server);
            var edited = await ReadPublishedAsync(db, server);
            Assert.Equal("--mode=edited", edited.Server.LaunchArguments);
            Assert.NotEqual(original.Revision, edited.Revision);

            server.LaunchArguments = originalArguments;
            await repository.UpsertMcpServerAsync(server);
            var restored = await ReadPublishedAsync(db, server);
            Assert.Equal(originalArguments, restored.Server.LaunchArguments);
            Assert.NotEqual(edited.Revision, restored.Revision);
            Assert.NotEqual(original.Revision, restored.Revision);
            Assert.Equal(restored.Revision, (await ReadPublishedAsync(db, server)).Revision);
        });

    [Fact]
    public Task DisableRetireAndReinsert_InvalidateEarlierPublications() =>
        WithRepositoryAsync(async (repository, db) =>
        {
            var server = NewStdioServer();
            await repository.UpsertMcpServerAsync(server);
            var initial = await ReadPublishedAsync(db, server);

            server.Status = McpServerStatus.Disabled;
            await repository.UpsertMcpServerAsync(server);
            Assert.Null(await PublicationSourceReader.ReadAsync(db, server.SpaceId, server.Id));
            var disabledRevision = await ReadStoredRevisionAsync(db, server.Id);

            server.Status = McpServerStatus.Published;
            await repository.UpsertMcpServerAsync(server);
            var enabled = await ReadPublishedAsync(db, server);

            server.IsAsserted = false;
            await repository.UpsertMcpServerAsync(server);
            Assert.Null(await PublicationSourceReader.ReadAsync(db, server.SpaceId, server.Id));
            var retiredRevision = await ReadStoredRevisionAsync(db, server.Id);

            server.IsAsserted = true;
            await repository.UpsertMcpServerAsync(server);
            var reasserted = await ReadPublishedAsync(db, server);

            await repository.DeleteMcpServerAsync(server.Id);
            Assert.Null(await PublicationSourceReader.ReadAsync(db, server.SpaceId, server.Id));
            await repository.UpsertMcpServerAsync(server);
            var reinserted = await ReadPublishedAsync(db, server);

            Assert.Equal(6, new HashSet<Guid>
            {
                initial.Revision, disabledRevision, enabled.Revision,
                retiredRevision, reasserted.Revision, reinserted.Revision,
            }.Count);
        });

    [Fact]
    public Task AnEncryptedOnlyServer_IsNoPublicationSource() =>
        WithRepositoryAsync(async (repository, db) =>
        {
            var server = NewStdioServer();
            await repository.UpsertMcpServerAsync(server);
            var published = await ReadPublishedAsync(db, server);

            server.EncryptedOnly = true;
            await repository.UpsertMcpServerAsync(server);
            Assert.Null(await PublicationSourceReader.ReadAsync(db, server.SpaceId, server.Id));

            // The same definition runs, so the owner's earlier decision stands.
            server.EncryptedOnly = false;
            await repository.UpsertMcpServerAsync(server);
            Assert.Equal(published.Revision, (await ReadPublishedAsync(db, server)).Revision);
        });

    [Theory]
    [InlineData(McpServerAuthModes.Bearer)]
    [InlineData(McpServerAuthModes.Oauth)]
    public Task HttpCloudCredentialRotation_ChangesRevisionAndSurvivesDefinitionUpsert(string authMode) =>
        WithRepositoryAsync(async (repository, db) =>
        {
            var server = new McpServer
            {
                Id = McpServerId.New(),
                SpaceId = SpaceId.New(),
                PublisherNodeId = new NodeId(string.Empty),
                DisplayName = "Synthetic HTTP tool",
                Transport = McpServerTransports.HttpCloud,
                RemoteUrl = "https://fixture.invalid/original",
                AuthMode = authMode,
                CreatedAt = PublishedAt,
                UpdatedAt = PublishedAt,
            };

            const string secretHint = "synthetic-hint";
            Task SetCiphertextAsync(string ciphertext) => authMode == McpServerAuthModes.Oauth
                ? repository.SetMcpServerOAuthTokenAsync(server.Id, ciphertext)
                : repository.SetMcpServerSecretAsync(server.Id, ciphertext, secretHint);

            await repository.UpsertMcpServerAsync(server);
            var inserted = await ReadPublishedAsync(db, server);
            Assert.Equal(McpServerTransports.HttpCloud, inserted.Server.Transport);
            Assert.Equal(authMode, inserted.Server.AuthMode);
            await SetCiphertextAsync("synthetic-ciphertext-v1");
            var beforeRotation = await ReadPublishedAsync(db, server);
            Assert.NotEqual(inserted.Revision, beforeRotation.Revision);

            const string rotatedCiphertext = "synthetic-ciphertext-v2";
            await SetCiphertextAsync(rotatedCiphertext);
            var rotated = await ReadPublishedAsync(db, server);
            Assert.NotEqual(beforeRotation.Revision, rotated.Revision);
            Assert.Null(rotated.Server.SecretHint);

            var persisted = await repository.GetMcpServerAsync(server.Id);
            Assert.NotNull(persisted);
            Assert.Equal(authMode == McpServerAuthModes.Oauth ? null : secretHint, persisted.SecretHint);
            persisted.RemoteUrl = "https://fixture.invalid/edited";
            await repository.UpsertMcpServerAsync(persisted);
            var edited = await ReadPublishedAsync(db, server);
            Assert.Equal("https://fixture.invalid/edited", edited.Server.RemoteUrl);
            Assert.NotEqual(rotated.Revision, edited.Revision);
            var savedCiphertext = authMode == McpServerAuthModes.Oauth
                ? await repository.GetMcpServerOAuthTokenCiphertextAsync(server.Id)
                : await repository.GetMcpServerSecretCiphertextAsync(server.Id);
            Assert.Equal(rotatedCiphertext, savedCiphertext);
        });

    [Fact]
    public Task HttpCloudRename_NeedsAFreshPublicationEvenWhenTheNameComesBack() =>
        WithRepositoryAsync(async (repository, db) =>
        {
            var server = NewHttpServer(SpaceId.New(), "Synthetic HTTP tool");
            await repository.UpsertMcpServerAsync(server);
            var original = await ReadPublishedAsync(db, server);

            server.DisplayName = "Renamed HTTP tool";
            await repository.UpsertMcpServerAsync(server);
            var renamed = await ReadPublishedAsync(db, server);
            Assert.Equal("Renamed HTTP tool", renamed.Server.DisplayName);
            Assert.NotEqual(original.Revision, renamed.Revision);

            server.DisplayName = original.Server.DisplayName;
            await repository.UpsertMcpServerAsync(server);
            var restored = await ReadPublishedAsync(db, server);
            Assert.NotEqual(renamed.Revision, restored.Revision);
            Assert.NotEqual(original.Revision, restored.Revision);
        });

    [Fact]
    public Task ARefusedHttpEdit_KeepsThePublicationUntilTheRetrySucceeds() =>
        WithRepositoryAsync(async (repository, db) =>
        {
            var server = NewHttpServer(SpaceId.New(), "Reports");
            var other = NewHttpServer(server.SpaceId, "Notes");
            await repository.UpsertMcpServerAsync(server);
            await repository.UpsertMcpServerAsync(other);
            var original = await ReadPublishedAsync(db, server);
            var neighbor = await ReadPublishedAsync(db, other);

            var edit = server.Copy();
            edit.DisplayName = other.DisplayName;
            edit.AuthMode = McpServerAuthModes.Bearer;
            var error = await Assert.ThrowsAsync<KoratDomainException>(() => repository.UpsertMcpServerAsync(edit));
            Assert.Equal(KoratErrorCode.DuplicateServerName, error.Code);
            var refused = await ReadPublishedAsync(db, server);
            Assert.Equal(original.Revision, refused.Revision);
            Assert.Equal(server.DisplayName, refused.Server.DisplayName);
            Assert.Equal(McpServerAuthModes.None, refused.Server.AuthMode);

            edit.DisplayName = server.DisplayName;
            await repository.UpsertMcpServerAsync(edit);
            var changed = await ReadPublishedAsync(db, server);
            Assert.NotEqual(original.Revision, changed.Revision);
            Assert.Equal(McpServerAuthModes.Bearer, changed.Server.AuthMode);
            Assert.Equal(neighbor.Revision, (await ReadPublishedAsync(db, other)).Revision);
        });

    private static McpServer NewHttpServer(SpaceId spaceId, string name) => new()
    {
        Id = McpServerId.New(),
        SpaceId = spaceId,
        PublisherNodeId = new NodeId(string.Empty),
        DisplayName = name,
        Transport = McpServerTransports.HttpCloud,
        RemoteUrl = "https://fixture.invalid/mcp",
        AuthMode = McpServerAuthModes.None,
        CreatedAt = PublishedAt,
        UpdatedAt = PublishedAt,
    };

    private static McpServer NewStdioServer() => new()
    {
        Id = McpServerId.New(),
        SpaceId = SpaceId.New(),
        PublisherNodeId = NodeId.New(),
        DisplayName = "Synthetic stdio tool",
        LaunchCommand = "fixture-tool",
        LaunchArguments = "--mode=original",
        CreatedAt = PublishedAt,
        UpdatedAt = PublishedAt,
    };

    private static async Task<PublicationSourceSnapshot> ReadPublishedAsync(KoratDbContext db, McpServer server)
    {
        var snapshot = await PublicationSourceReader.ReadAsync(db, server.SpaceId, server.Id);
        Assert.NotNull(snapshot);
        Assert.NotEqual(Guid.Empty, snapshot.Revision);
        Assert.Equal(server.Id, snapshot.Server.Id);
        Assert.Equal(server.SpaceId, snapshot.Server.SpaceId);
        return snapshot;
    }

    private static async Task<Guid> ReadStoredRevisionAsync(KoratDbContext db, McpServerId id)
    {
        var revision = await db.McpServers.Where(row => row.Id == id.Value)
            .Select(row => EF.Property<Guid?>(row, "PublicationRevision"))
            .SingleAsync();
        Assert.NotNull(revision);
        Assert.NotEqual(Guid.Empty, revision.Value);
        return revision.Value;
    }

    private static Task WithRepositoryAsync(Func<EfMetadataRepository, KoratDbContext, Task> run) =>
        WithFreshDatabaseAsync(async connectionString =>
        {
            var options = new DbContextOptionsBuilder<KoratDbContext>().UseNpgsql(connectionString).Options;
            var factory = new ContextFactory(options);
            var repository = new EfMetadataRepository(factory);
            await repository.EnsureCreatedAsync();
            await using var db = factory.CreateDbContext();
            await run(repository, db);
        });

    private sealed class ContextFactory(DbContextOptions<KoratDbContext> options) : IDbContextFactory<KoratDbContext>
    {
        public KoratDbContext CreateDbContext() => new(options);
    }
}
