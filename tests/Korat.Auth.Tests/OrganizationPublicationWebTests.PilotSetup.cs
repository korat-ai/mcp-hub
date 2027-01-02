using System.Text.Json;
using Korat.Cloud.Web.Oauth;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OpenIddict.EntityFrameworkCore.Models;
using static System.Net.HttpStatusCode;
using static OpenIddict.Abstractions.OpenIddictConstants;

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
            using var peer = await SignInAsync(app, "peer");
            Assert.NotEqual(employee.Id, peer.Id);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var peerAssignment = await InviteAsync(owner, space, peer);
            var source = await AddSourceAsync(app, space.SpaceId);
            var publication = await SubmitAsync(owner, owner,
                await AssignmentAsync(owner, review, assignment, serverId: source.Id.Value));

            await using var db = Database(app);
            var submitted = await db.Set<OrganizationPublication>().AsNoTracking().SingleAsync(p => p.Id == publication);
            Assert.NotNull(submitted.CandidateId);
            Assert.NotEqual(submitted.SourceRevision, submitted.CandidateId.Value);
            var selected = new PilotSetupInput(space.OrganizationId!.Value, space.SpaceId, source.Id.Value,
                submitted.SourceRevision, publication.ToString(), employee.Id.ToString(), ConsentClientId, ConsentCallback);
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
                selected with { Publication = Guid.NewGuid().ToString() },
                selected with { Recipient = reviewer.Id.ToString() },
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

            var peerDraft = await AssignmentAsync(owner, review, peerAssignment, serverId: source.Id.Value);
            Assert.Equal(selected.Revision, peerDraft.SourceRevision);
            var peerPublication = await SubmitAsync(owner, owner, peerDraft);
            Assert.NotEqual(publication, peerPublication);
            var peerSelected = selected with { Publication = peerPublication.ToString(), Recipient = peer.Id.ToString() };
            var pair = selected.PairWith(peerSelected);
            Assert.False(await ReadPilotSetupAsync(db, peerSelected));
            Assert.False(await ReadPilotSetupAsync(db, pair));
            Assert.False(await ReadPilotSetupAsync(db, peerSelected.PairWith(selected)));

            Assert.Equal(NoContent, await ActAsync(reviewer, peerPublication, "approve"));
            Assert.Equal(peerPublication, Assert.Single((await ReadServicesAsync(peer)).Catalog).Id);
            Assert.True(await ReadPilotSetupAsync(db, peerSelected));
            Assert.True(await ReadPilotSetupAsync(db, pair));
            Assert.True(await ReadPilotSetupAsync(db, peerSelected.PairWith(selected)));

            // The same approved source and callback must work for both recipients.
            await CheckPilotRegistrationAsync(db, alternateClient, pair with { Client = alternateClient.Client });

            foreach (var mismatch in new[]
            {
                pair with { Publication = $"{peerSelected.Publication},{selected.Publication}" },
                pair with { Publication = $"{selected.Publication},{selected.Publication}" },
                pair with { Recipient = $"{selected.Recipient},{selected.Recipient}" },
                selected.PairWith(selected),
                pair with { Publication = selected.Publication },
                pair with { Recipient = selected.Recipient }
            })
                Assert.False(await ReadPilotSetupAsync(db, mismatch));

            // Three individually valid recipients exercise the pair limit independently of duplicate detection.
            using var colleague = await SignInAsync(app, "colleague");
            var thirdAssignment = await InviteAsync(owner, space, colleague);
            var thirdPublication = await SubmitAsync(owner, owner,
                await AssignmentAsync(owner, review, thirdAssignment, serverId: source.Id.Value));
            Assert.Equal(NoContent, await ActAsync(reviewer, thirdPublication, "approve"));
            var third = selected with { Publication = thirdPublication.ToString(), Recipient = colleague.Id.ToString() };
            Assert.True(await ReadPilotSetupAsync(db, selected.PairWith(third)));
            Assert.True(await ReadPilotSetupAsync(db, peerSelected.PairWith(third)));
            Assert.False(await ReadPilotSetupAsync(db, pair.PairWith(third)));

            Assert.Equal(NoContent, await ActAsync(owner, publication, "withdraw"));
            Assert.Empty((await ReadServicesAsync(employee)).Catalog);
            Assert.False(await ReadPilotSetupAsync(db, selected));
            Assert.Equal(peerPublication, Assert.Single((await ReadServicesAsync(peer)).Catalog).Id);
            Assert.True(await ReadPilotSetupAsync(db, peerSelected));
            Assert.False(await ReadPilotSetupAsync(db, pair));

            // A new approval for the same server must not revive the first listing.
            var replacement = await SubmitAsync(owner, owner,
                await AssignmentAsync(owner, review, assignment, serverId: source.Id.Value));
            Assert.Equal(NoContent, await ActAsync(reviewer, replacement, "approve"));
            var current = selected with { Publication = replacement.ToString() };
            Assert.True(await ReadPilotSetupAsync(db, current));
            Assert.False(await ReadPilotSetupAsync(db, selected));
            Assert.True(await ReadPilotSetupAsync(db, current.PairWith(peerSelected)));
            Assert.False(await ReadPilotSetupAsync(db, pair));

            var otherSource = await AddSourceAsync(app, space.SpaceId, name: "Synthetic onboarding handbook");
            var otherDraft = await AssignmentAsync(owner, review, peerAssignment, serverId: otherSource.Id.Value);
            var otherPublication = await SubmitAsync(owner, owner, otherDraft);
            Assert.Equal(NoContent, await ActAsync(reviewer, otherPublication, "approve"));
            var otherSelected = peerSelected with
            {
                Server = otherSource.Id.Value,
                Revision = otherDraft.SourceRevision,
                Publication = otherPublication.ToString()
            };
            Assert.True(await ReadPilotSetupAsync(db, otherSelected));
            Assert.True(await ReadPilotSetupAsync(db, current.PairWith(peerSelected)));
            Assert.False(await ReadPilotSetupAsync(db, current.PairWith(otherSelected)));
            Assert.False(await ReadPilotSetupAsync(db, otherSelected.PairWith(current)));

            // A source edit rotates the live version while the approval refers to the old one.
            var server = db.McpServers.Where(s => s.Id == source.Id.Value);
            Assert.Equal(1, await server.ExecuteUpdateAsync(set => set.SetProperty(s => s.RemoteUrl,
                "https://replacement-service.example.invalid/mcp")));
            var latest = await server.Select(s => EF.Property<Guid?>(s, "PublicationRevision")).SingleAsync();
            Assert.NotNull(latest);
            Assert.NotEqual(current.Revision, latest.Value);
            Assert.False(await ReadPilotSetupAsync(db, current));
            Assert.False(await ReadPilotSetupAsync(db, current with { Revision = latest.Value }));

            await WithdrawStaleAsync(owner, peerPublication);
            var newPeerDraft = await AssignmentAsync(owner, review, peerAssignment, serverId: source.Id.Value);
            Assert.Equal(latest.Value, newPeerDraft.SourceRevision);
            var newPeerPublication = await SubmitAsync(owner, owner, newPeerDraft);
            Assert.Equal(NoContent, await ActAsync(reviewer, newPeerPublication, "approve"));
            var newPeer = peerSelected with { Revision = latest.Value, Publication = newPeerPublication.ToString() };
            Assert.True(await ReadPilotSetupAsync(db, newPeer));
            Assert.False(await ReadPilotSetupAsync(db, current.PairWith(newPeer)));
            Assert.False(await ReadPilotSetupAsync(db, newPeer.PairWith(current)));
            Assert.False(await db.Set<MemberServiceRequest>().AnyAsync());
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            AssertNoClusterCalls(app);
        }, dcr: false);

    private sealed record PilotSetupInput(Guid Organization, string Space, string Server, Guid Revision,
        string Publication, string Recipient, string Client, string Callback)
    {
        public PilotSetupInput PairWith(PilotSetupInput peer) => this with
        {
            Publication = $"{Publication},{peer.Publication}",
            Recipient = $"{Recipient},{peer.Recipient}"
        };
    }

    private static async Task CheckPilotRegistrationAsync(KoratDbContext db, PilotSetupInput single, PilotSetupInput pair)
    {
        Assert.True(await ReadPilotSetupAsync(db, single));
        Assert.True(await ReadPilotSetupAsync(db, pair));
        var registration = db.Set<OpenIddictEntityFrameworkCoreApplication>()
            .Where(a => a.ClientId == single.Client);
        var savedPermissions = await registration.Select(a => a.Permissions).SingleAsync();
        Assert.NotNull(savedPermissions);
        var seededPermissions = JsonSerializer.Deserialize<string[]>(savedPermissions);
        Assert.NotNull(seededPermissions);
        string[] requiredPermissions =
        [
            Permissions.Endpoints.Authorization,
            Permissions.Endpoints.Token,
            Permissions.GrantTypes.AuthorizationCode,
            Permissions.ResponseTypes.Code,
            Permissions.Prefixes.Scope + KoratOAuthConstants.McpScope
        ];
        try
        {
            foreach (var missing in requiredPermissions)
            {
                Assert.Contains(missing, seededPermissions);
                var reduced = JsonSerializer.Serialize(seededPermissions.Where(p => p != missing).ToArray());
                Assert.Equal(1, await registration.ExecuteUpdateAsync(x => x.SetProperty(a => a.Permissions, reduced)));
                Assert.False(await ReadPilotSetupAsync(db, single), $"Missing permission: {missing}");
                Assert.False(await ReadPilotSetupAsync(db, pair), $"Missing permission: {missing}");
            }

            Assert.Contains(Permissions.GrantTypes.RefreshToken, seededPermissions);
            var withoutRefresh = JsonSerializer.Serialize(
                seededPermissions.Where(p => p != Permissions.GrantTypes.RefreshToken).ToArray());
            Assert.Equal(1, await registration.ExecuteUpdateAsync(x => x.SetProperty(a => a.Permissions, withoutRefresh)));
            Assert.True(await ReadPilotSetupAsync(db, single));
            Assert.True(await ReadPilotSetupAsync(db, pair));
        }
        finally
        {
            Assert.Equal(1, await registration.ExecuteUpdateAsync(x => x.SetProperty(a => a.Permissions, savedPermissions)));
        }
    }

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
