using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task MemberPilotSetupMatchesOnlyTheSelectedApprovedPublicationAndRegisteredClient() =>
        WithRegisteredDeploymentAsync(async (start, _) =>
        {
            await using var app = await start();
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var source = await AddSourceAsync(app, space.SpaceId);
            var publication = await SubmitAsync(owner, owner,
                await AssignmentAsync(owner, review, assignment, serverId: source.Id.Value));

            await using var db = Database(app);
            var submitted = await db.Set<OrganizationPublication>().AsNoTracking().SingleAsync(p => p.Id == publication);
            Assert.NotNull(submitted.CandidateId);
            Assert.NotEqual(submitted.SourceRevision, submitted.CandidateId.Value);
            var selected = new PilotSetupInput(space.OrganizationId!.Value, space.SpaceId, source.Id.Value,
                submitted.SourceRevision, publication, employee.Id, ConsentClientId, ConsentCallback);
            Assert.False(await ReadPilotSetupAsync(db, selected));

            Assert.Equal(NoContent, await ActAsync(reviewer, publication, "approve"));
            Assert.Equal(publication, Assert.Single((await ReadServicesAsync(employee)).Catalog).Id);
            Assert.True(await ReadPilotSetupAsync(db, selected));

            foreach (var mismatch in new[]
            {
                selected with { Organization = Guid.NewGuid() },
                selected with { Space = reviewer.PrivateSpaceId },
                selected with { Server = source.Id.Value + "-other" },
                selected with { Revision = submitted.CandidateId.Value },
                selected with { Publication = Guid.NewGuid() },
                selected with { Recipient = reviewer.Id },
                selected with { Client = ConsentClientId.ToUpperInvariant() },
                selected with { Callback = ConsentCallback.Replace(".test/", ".test:443/", StringComparison.Ordinal) },
                selected with { Callback = ConsentCallback.Replace("/callback", "/Callback", StringComparison.Ordinal) }
            })
                Assert.False(await ReadPilotSetupAsync(db, mismatch));

            var alternateClient = selected with { Client = ConsentClientId + "-alternate" };
            Assert.False(await ReadPilotSetupAsync(db, alternateClient));
            await RegisterConsentClientAsync(app, alternateClient.Client);
            Assert.True(await ReadPilotSetupAsync(db, alternateClient));
            var dynamicClient = selected with { Client = ConsentClientId + "-dynamic" };
            await RegisterConsentClientAsync(app, dynamicClient.Client, dcr: true);
            Assert.False(await ReadPilotSetupAsync(db, dynamicClient));

            Assert.Equal(NoContent, await ActAsync(owner, publication, "withdraw"));
            Assert.Empty((await ReadServicesAsync(employee)).Catalog);
            Assert.False(await ReadPilotSetupAsync(db, selected));

            // A new approval for the same server must not revive the first listing.
            var replacement = await SubmitAsync(owner, owner,
                await AssignmentAsync(owner, review, assignment, serverId: source.Id.Value));
            Assert.Equal(NoContent, await ActAsync(reviewer, replacement, "approve"));
            var current = selected with { Publication = replacement };
            Assert.True(await ReadPilotSetupAsync(db, current));
            Assert.False(await ReadPilotSetupAsync(db, selected));

            // A source edit rotates the live version while the approval refers to the old one.
            var server = db.McpServers.Where(s => s.Id == source.Id.Value);
            Assert.Equal(1, await server.ExecuteUpdateAsync(set => set.SetProperty(s => s.RemoteUrl,
                "https://replacement-service.example.invalid/mcp")));
            var latest = await server.Select(s => EF.Property<Guid?>(s, "PublicationRevision")).SingleAsync();
            Assert.NotNull(latest);
            Assert.NotEqual(current.Revision, latest.Value);
            Assert.False(await ReadPilotSetupAsync(db, current));
            Assert.False(await ReadPilotSetupAsync(db, current with { Revision = latest.Value }));
            Assert.False(await db.Set<MemberServiceRequest>().AnyAsync());
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            AssertNoClusterCalls(app);
        }, dcr: false);

    private sealed record PilotSetupInput(Guid Organization, string Space, string Server, Guid Revision,
        Guid Publication, Guid Recipient, string Client, string Callback);

    private static async Task<bool> ReadPilotSetupAsync(KoratDbContext db, PilotSetupInput input)
    {
        using var resource = typeof(OrganizationPublicationWebTests).Assembly.GetManifestResourceStream("Employee.pilot-setup.sql");
        Assert.NotNull(resource);
        using var source = new StreamReader(resource);
        var sql = await source.ReadToEndAsync();
        Assert.Contains("BEGIN READ ONLY;", sql);
        Assert.EndsWith("COMMIT;", sql.TrimEnd());

        var parameters = new Dictionary<string, object>
        {
            ["organization_id"] = input.Organization,
            ["space_id"] = input.Space,
            ["server_id"] = input.Server,
            ["source_revision"] = input.Revision,
            ["publication_id"] = input.Publication,
            ["recipient_id"] = input.Recipient,
            ["client_id"] = input.Client,
            ["redirect_uri"] = input.Callback
        };
        foreach (var name in parameters.Keys)
        {
            var placeholder = $":'{name}'";
            Assert.Contains(placeholder, sql);
            sql = sql.Replace(placeholder, $"@{name}", StringComparison.Ordinal);
        }
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var command = new NpgsqlCommand(sql, (NpgsqlConnection)db.Database.GetDbConnection());
            foreach (var (name, value) in parameters)
                command.Parameters.AddWithValue(name, value);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.Equal(1, reader.FieldCount);
            Assert.Equal("setup_matches", reader.GetName(0));
            Assert.True(await reader.ReadAsync());
            var result = reader.GetBoolean(0);
            Assert.False(await reader.ReadAsync());
            Assert.False(await reader.NextResultAsync());
            return result;
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }
}
