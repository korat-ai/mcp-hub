using System.Net.Http.Json;
using System.Security.Cryptography;
using Korat.Cloud.Web;
using Korat.Cloud.Web.Oauth;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string PilotPrefix = "Organizations:MemberPilot:";

    private static void SetPilot(IConfiguration configuration, Guid organization, string space,
        string server, Guid revision)
    {
        configuration[PilotPrefix + "Enabled"] = "true";
        configuration[PilotPrefix + "OrganizationId"] = organization.ToString();
        configuration[PilotPrefix + "SpaceId"] = space;
        configuration[PilotPrefix + "ServerId"] = server;
        configuration[PilotPrefix + "SourceRevision"] = revision.ToString();
        configuration[PilotPrefix + "ClientId"] = ConsentClientId;
        configuration[PilotPrefix + "RedirectUri"] = ConsentCallback;
        configuration["Organizations:MemberExpiryEnabled"] = "true";
        configuration["Organizations:MemberRecoveryEnabled"] = "true";
        configuration["Organizations:MemberCompletionEnabled"] = "true";
        configuration["Organizations:MemberHttpCoverageEnabled"] = "true";
    }

    [Theory]
    [InlineData(PilotPrefix + "OrganizationId", null)]
    [InlineData(PilotPrefix + "SpaceId", " ")]
    [InlineData(PilotPrefix + "ServerId", null)]
    [InlineData(PilotPrefix + "SourceRevision", "00000000-0000-0000-0000-000000000000")]
    [InlineData(PilotPrefix + "ClientId", "another-application")]
    [InlineData(PilotPrefix + "RedirectUri", "https://client.example.test/other")]
    [InlineData("Organizations:MemberExpiryEnabled", "false")]
    [InlineData("Organizations:MemberRecoveryEnabled", null)]
    [InlineData("Organizations:MemberCompletionEnabled", "false")]
    [InlineData("Organizations:MemberHttpCoverageEnabled", null)]
    [InlineData(MemberConsentWorkflow.EnabledKey, "false")]
    [InlineData(MemberConsentWorkflow.RequestsEnabledKey, "false")]
    [InlineData("Korat:Cli:PublicOrigin", null)]
    [InlineData("Sso:ClientId", null)]
    public void MemberPilotRequiresCompleteStartupSettings(string key, string? replacement)
    {
        using var rsa = RSA.Create(2048);
        using var certificate = EntryCertificate(rsa, DateTimeOffset.UtcNow);
        var builder = EntryBuilder();
        SetPilot(builder.Configuration, Guid.NewGuid(), "space", "source", Guid.NewGuid());
        builder.Configuration[key] = replacement;
        Assert.Throws<InvalidOperationException>(() => SpaceWebEntry.Register(builder, false, certificate));
        Assert.DoesNotContain(builder.Services, s => s.ServiceType == typeof(MemberAuthorizationIssuer));
    }

    [Fact]
    public void MemberPilotIsOffByDefaultEvenWithAllSupportingServices()
    {
        using var rsa = RSA.Create(2048);
        using var certificate = EntryCertificate(rsa, DateTimeOffset.UtcNow);
        var builder = EntryBuilder();
        SetPilot(builder.Configuration, Guid.NewGuid(), "space", "source", Guid.NewGuid());
        builder.Configuration[PilotPrefix + "Enabled"] = null;
        SpaceWebEntry.Register(builder, false, certificate);
        builder.Configuration[PilotPrefix + "Enabled"] = "true";
        Assert.DoesNotContain(builder.Services, s => s.ServiceType == typeof(MemberEntryPilot) ||
            s.ServiceType == typeof(MemberAuthorizationIssuer));
    }

    [Fact]
    public Task MemberPilotWaitsForTheWholeMigrationHistoryBeforeSeeding() =>
        WithFreshDatabaseAsync(async connection =>
        {
            using var rsa = RSA.Create(2048);
            using var certificate = EntryCertificate(rsa, DateTimeOffset.UtcNow);
            var builder = EntryBuilder();
            builder.Services.AddDbContextFactory<KoratDbContext>(options => options.UseNpgsql(connection));
            SetPilot(builder.Configuration, Guid.NewGuid(), "space", "server", Guid.NewGuid());
            SpaceWebEntry.Register(builder, false, certificate);
            await using var app = builder.Build();
            await using var db = Database(app);
            await db.GetService<IMigrator>().MigrateAsync(OpeningCoverageMigration);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SpaceWebEntry.CheckPilotAsync(app.Services, persistentKeys: true, CancellationToken.None));
            Assert.DoesNotContain(RemovalHistoryMigration, await db.Database.GetAppliedMigrationsAsync());
            await db.Database.MigrateAsync();
            await SpaceWebEntry.CheckPilotAsync(app.Services, persistentKeys: true, CancellationToken.None);
            Assert.Empty(await db.Set<MemberActivation>().ToListAsync());
        });

    [Fact]
    public Task MemberPilotKeepsOneConnectionWhenTwoScopeSetsAreApproved() =>
        WithRegisteredDeploymentAsync(async (start, _) =>
        {
            await using var setup = await start();
            using var owner = await SignInAsync(setup, "owner");
            using var employee = await SignInAsync(setup, "employee");
            using var initial = ConsentBrowser(setup, employee);
            var online = await ApproveConfirmationAsync(setup, owner, employee, initial);
            Assert.False(online.OfflineAccess);
            await using var db = Database(setup);
            var request = await db.Set<MemberServiceRequest>().SingleAsync();
            await using var pilot = await start(pilot: settings => SetPilot(settings, request.OrganizationId,
                request.SpaceId, request.ServerId, request.SourceRevision));
            using var member = await SignInAsync(pilot, "employee");
            using var manager = await SignInAsync(pilot, "owner");
            using var browser = ConsentBrowser(pilot, member);
            var offline = await RequestRenewalApprovalAsync(browser, manager, member, online.PublicationId, offline: true);
            Assert.Equal("returnToApp", offline.Confirmation);
            await ConfirmRenewalAsync(browser, online);

            var sent = (await ReadRequestsAsync(member)).Sent;
            Assert.Equal("confirmed", Assert.Single(sent, row => row.Id == online.Id).Confirmation);
            Assert.Equal("otherConfirmed", Assert.Single(sent, row => row.Id == offline.Id).Confirmation);
            Assert.Equal("otherConfirmed", Assert.Single((await ReadRequestsAsync(manager)).Received,
                row => row.Id == offline.Id).Confirmation);
            var next = BeginRenewalAuthorization(AdmissionResource, offline: true);
            Assert.DoesNotContain("member_activate", await ReadReturnPageAsync(browser, next.Url));
            Assert.Equal(1, await db.Set<MemberActivation>().CountAsync());
            Assert.Equal(NoContent, await ActOnRequestAsync(member, online, "withdraw"));
            Assert.Equal("returnToApp", Assert.Single((await ReadRequestsAsync(member)).Sent,
                row => row.Id == offline.Id).Confirmation);
            await ConfirmRenewalAsync(browser, offline);
            Assert.Equal(offline.Id, (await db.Set<MemberActivation>().SingleAsync(a => a.RevokedAt == null)).RequestId);
        });

    [Theory]
    [InlineData("OrganizationId")]
    [InlineData("SpaceId")]
    [InlineData("ServerId")]
    [InlineData("SourceRevision")]
    [InlineData("RedirectUri")]
    [InlineData("ClientId")]
    public Task MemberPilotScopeFollowsTheSelectedSourceAndApplication(string changed)
        => WithRegisteredDeploymentAsync(async (start, _) =>
        {
            await using var setup = await start();
            using var owner = await SignInAsync(setup, "owner");
            using var employee = await SignInAsync(setup, "employee");
            using var reviewer = await SignInAsync(setup, "reviewer");
            var publication = await ShareForConsentAsync(setup, owner, reviewer, employee, "Support");
            await using var db = Database(setup);
            var selected = await db.Set<OrganizationPublication>().SingleAsync(p => p.Id == publication);
            var organization = (await owner.Client.GetFromJsonAsync<SharingOverview>(Sharing))!.OwnedSpaces
                .Single(s => s.SpaceId == owner.PrivateSpaceId).OrganizationId!.Value;
            const string otherAddress = "https://client.example.test/second";
            void Configure(IConfiguration settings)
            {
                settings["Korat:Cloud:SpaceMcpOAuth:RedirectUris:1"] = otherAddress;
                SetPilot(settings, organization, owner.PrivateSpaceId, selected.ServerId, selected.SourceRevision);
            }

            await using var pilot = await start(pilot: Configure);
            await using var next = await start(pilot: settings =>
            {
                Configure(settings);
                settings[PilotPrefix + changed] = changed == "RedirectUri" ? otherAddress : Guid.NewGuid().ToString("N");
                if (changed == "ClientId")
                    settings["Korat:Cloud:SpaceMcpOAuth:ClientId"] = settings[PilotPrefix + changed];
            });
            using var first = await SignInAsync(pilot, "employee");
            using var second = await SignInAsync(next, "employee");
            using var browser = ConsentBrowser(pilot, first);
            using var otherBrowser = ConsentBrowser(next, first);
            var page = await ReadReturnPageAsync(otherBrowser, ConsentUrl());
            Assert.Contains("Check the catalog for the owner", page);
            Assert.DoesNotContain("Start the connection again from the same app", page);
            var approval = await RequestRenewalApprovalAsync(browser, owner, first, publication, offline: true);
            Assert.Equal("returnToApp", approval.Confirmation);
            Assert.Equal(approval with { Confirmation = "unavailable" }, Assert.Single((await ReadRequestsAsync(second)).Sent));
            var initial = BeginRenewalAuthorization(AdmissionResource, offline: true);
            Assert.DoesNotContain("member_activate", await ReadReturnPageAsync(otherBrowser, initial.Url));

            // A normal confirmation tab can still be open during a scope change.
            var oldForm = await ConfirmationFormAsync(browser, initial.Url);
            using var response = await PostConsentAsync(otherBrowser, oldForm.Submit("member_activate", null));
            Assert.Equal(Conflict, response.StatusCode);
            Assert.Null(response.Headers.Location);
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            using var client = CreateRenewalClient(pilot);
            var tokens = await ExchangeRenewalCodeAsync(client, await ConfirmRenewalAsync(browser, approval));
            AssertRenewalSuccess(tokens, offline: true);
            await AssertEntryStatusAsync(pilot, tokens.Access, BadRequest);
            await AssertEntryStatusAsync(next, tokens.Access, NotFound);
            using var nextClient = CreateRenewalClient(next);
            AssertRenewalDenied(await RotateRenewalAsync(nextClient, tokens.Refresh!));
            Assert.Equal(NoContent, await ActOnRequestAsync(second, approval, "withdraw"));
            Assert.NotNull((await db.Set<MemberActivation>().AsNoTracking().SingleAsync()).RevokedAt);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MemberPilotTurnedOffKeepsOwnerAndStopsPendingEmployeeExchange(bool previouslyConnected)
        => WithRegisteredDeploymentAsync(async (start, _) =>
        {
            await using var setup = await start();
            using var owner = await SignInAsync(setup, "owner");
            using var employee = await SignInAsync(setup, "employee");
            using var browser = ConsentBrowser(setup, employee);
            var authorization = BeginRenewalAuthorization(AdmissionResource, offline: true);
            var approval = await ApproveConfirmationAsync(setup, owner, employee, browser, authorization.Url);
            Assert.Null(approval.Confirmation);
            await using var db = Database(setup);
            var request = await db.Set<MemberServiceRequest>().SingleAsync();
            await using var pilot = await start(pilot: settings => SetPilot(settings, request.OrganizationId,
                request.SpaceId, request.ServerId, request.SourceRevision));
            using var returning = ConsentBrowser(pilot, employee);
            using var client = CreateRenewalClient(pilot);
            var ownerCode = await ConfirmRenewalOwnerAsync(pilot, owner, AdmissionResource, fixedUrl: false);
            var code = await ConfirmRenewalAsync(returning, approval);

            await using var off = await start();
            using var stopped = CreateRenewalClient(off);
            if (previouslyConnected)
            {
                var tokens = await ExchangeRenewalCodeAsync(client, code);
                AssertRenewalSuccess(tokens, offline: true);
                await AssertEntryStatusAsync(off, tokens.Access, NotFound);
                AssertRenewalDenied(await RotateRenewalAsync(stopped, tokens.Refresh!));
            }
            else
                AssertRenewalDenied(await ExchangeRenewalCodeAsync(stopped, code));

            var ownerTokens = await ExchangeRenewalCodeAsync(stopped, ownerCode);
            AssertRenewalSuccess(ownerTokens, offline: true);
            await AssertEntryStatusAsync(off, ownerTokens.Access, BadRequest);
            Assert.Equal(NoContent, await ActOnRequestAsync(employee, approval, "withdraw"));
            Assert.NotNull((await db.Set<MemberActivation>().AsNoTracking().SingleAsync()).RevokedAt);
        });
}
