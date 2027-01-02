using Korat.Cloud.Web.Oauth;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;

namespace Korat.Auth.Tests;

public sealed class MemberEntryConfigurationTests
{
    private const string Entry = "Organizations:MemberEntry:";
    private const string Pilot = "Organizations:MemberPilot:";
    private const string ClientId = "synthetic-entry-client";
    private const string Callback = "https://client.example.test/oauth/callback";
    private const string OtherCallback = "https://client.example.test/oauth/other";

    private static readonly Guid Organization = Guid.NewGuid();
    private static readonly Guid Revision = Guid.NewGuid();

    private static SpaceMcpOAuthOptions Client() => new()
    {
        ClientId = ClientId,
        RedirectUris = [Callback, OtherCallback]
    };

    private static WebApplicationBuilder Builder(string environment = "Production")
    {
        var builder = OrganizationSsoHost.CreateProviderBuilder(environment);
        var config = builder.Configuration;
        config[Entry + "ClientId"] = ClientId;
        config[Entry + "RedirectUri"] = Callback;
        config["Organizations:MemberHttpCoverageEnabled"] = "true";
        config["Organizations:MemberExpiryEnabled"] = "true";
        config["Organizations:MemberRecoveryEnabled"] = "true";
        config["Organizations:MemberCompletionEnabled"] = "true";
        return builder;
    }

    private static void EnablePilot(IConfiguration configuration)
    {
        configuration[Pilot + "Enabled"] = "true";
        configuration[Pilot + "OrganizationId"] = Organization.ToString();
        configuration[Pilot + "SpaceId"] = "space";
        configuration[Pilot + "ServerId"] = "source";
        configuration[Pilot + "SourceRevision"] = Revision.ToString();
        configuration[Pilot + "ClientId"] = ClientId;
        configuration[Pilot + "RedirectUri"] = Callback;
    }

    private static MemberServiceRequest Request(Guid organization, Guid revision, string space = "space",
        string server = "source", string client = ClientId, string callback = Callback) => new()
    {
        OrganizationId = organization,
        SpaceId = space,
        ServerId = server,
        SourceRevision = revision,
        ClientId = client,
        RedirectDigest = MemberRequestCallback.Digest(callback),
        ApplicationId = "synthetic-application",
        ApplicationVersion = "synthetic-version",
        Resource = "https://hub.example.test/mcp",
        DefinitionDigest = new string('A', 64),
        Mode = "anonymousHttp"
    };

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public void ServiceEntryIsDisabledByDefault(string? enabled)
    {
        var builder = Builder();
        builder.Configuration[Entry + "Enabled"] = enabled;
        Assert.Null(MemberEntryPilot.Read(builder, Client()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public void DisabledServiceEntryPreservesTheLegacyFixedScope(string? enabled)
    {
        var builder = Builder();
        builder.Configuration[Entry + "Enabled"] = enabled;
        EnablePilot(builder.Configuration);
        var pilot = MemberEntryPilot.Read(builder, Client());

        Assert.NotNull(pilot);
        Assert.True(pilot.Includes(Request(Organization, Revision)));
        Assert.False(pilot.Includes(Request(Guid.NewGuid(), Revision)));
        Assert.False(pilot.Includes(Request(Organization, Guid.NewGuid())));
        Assert.False(pilot.Includes(Request(Organization, Revision, space: "different-space")));
        Assert.False(pilot.Includes(Request(Organization, Revision, server: "different-source")));
        Assert.False(pilot.Includes(Request(Organization, Revision, client: "another-client")));
        Assert.False(pilot.Includes(Request(Organization, Revision, callback: OtherCallback)));
    }

    [Fact]
    public void ServiceEntryAcceptsMultipleServiceTargetsForOnlyTheSelectedClientAndCallback()
    {
        var builder = Builder();
        builder.Configuration[Entry + "Enabled"] = "true";
        var entry = MemberEntryPilot.Read(builder, Client());

        Assert.NotNull(entry);
        Assert.True(entry.Includes(Request(Organization, Revision)));
        Assert.True(entry.Includes(Request(Guid.NewGuid(), Revision)));
        Assert.True(entry.Includes(Request(Organization, Guid.NewGuid())));
        Assert.True(entry.Includes(Request(Organization, Revision, space: "different-space")));
        Assert.True(entry.Includes(Request(Organization, Revision, server: "different-source")));
        Assert.True(entry.Includes(Request(Guid.NewGuid(), Guid.NewGuid(), "another-space", "another-source")));
        Assert.False(entry.Includes(Request(Organization, Revision, client: "another-client")));
        Assert.False(entry.Includes(Request(Organization, Revision, callback: OtherCallback)));
    }

    [Theory]
    [InlineData(Entry + "ClientId", null)]
    [InlineData(Entry + "ClientId", "another-client")]
    [InlineData(Entry + "RedirectUri", " ")]
    [InlineData(Entry + "RedirectUri", "https://CLIENT.example.test/oauth/callback")]
    [InlineData(Entry + "RedirectUri", "https://client.example.test/oauth/unregistered")]
    [InlineData("Organizations:MemberHttpCoverageEnabled", "false")]
    [InlineData("Organizations:MemberExpiryEnabled", "false")]
    [InlineData("Organizations:MemberRecoveryEnabled", null)]
    [InlineData("Organizations:MemberCompletionEnabled", "false")]
    public void ServiceEntryRequiresAnExactRegistrationAndSupportingSettings(string key, string? value)
    {
        var builder = Builder();
        builder.Configuration[Entry + "Enabled"] = "true";
        builder.Configuration[key] = value;

        Assert.Throws<InvalidOperationException>(() => MemberEntryPilot.Read(builder, Client()));
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public void ServiceEntryRequiresTheSameEnvironmentAsLegacyPilot(string environment)
    {
        var builder = Builder(environment);
        builder.Configuration[Entry + "Enabled"] = "true";

        Assert.Throws<InvalidOperationException>(() => MemberEntryPilot.Read(builder, Client()));
    }

    [Fact]
    public void ServiceEntryCannotBeCombinedWithAnEnabledLegacyPilot()
    {
        var builder = Builder();
        builder.Configuration[Entry + "Enabled"] = "true";
        EnablePilot(builder.Configuration);

        Assert.Throws<InvalidOperationException>(() => MemberEntryPilot.Read(builder, Client()));
    }

    [Theory]
    [InlineData(Entry + "OrganizationId")]
    [InlineData(Entry + "SpaceId")]
    [InlineData(Entry + "ServerId")]
    [InlineData(Entry + "SourceRevision")]
    [InlineData(Pilot + "OrganizationId")]
    [InlineData(Pilot + "SpaceId")]
    [InlineData(Pilot + "ServerId")]
    [InlineData(Pilot + "SourceRevision")]
    public void ServiceEntryRejectsLeftoverCustomerScopeSettings(string key)
    {
        var builder = Builder();
        builder.Configuration[Entry + "Enabled"] = "true";
        builder.Configuration[Pilot + "Enabled"] = "false";
        builder.Configuration[key] = "malformed-leftover";

        Assert.Throws<InvalidOperationException>(() => MemberEntryPilot.Read(builder, Client()));
    }

    [Fact]
    public void DisabledLegacyScopeDoesNotEnableServiceEntry()
    {
        var builder = Builder();
        builder.Configuration[Pilot + "Enabled"] = "false";
        builder.Configuration[Pilot + "OrganizationId"] = "malformed-leftover";

        Assert.Null(MemberEntryPilot.Read(builder, Client()));
    }

    [Fact]
    public void DisabledServiceEntryDoesNotBroadenAnInvalidLegacyPilot()
    {
        var builder = Builder();
        builder.Configuration[Entry + "Enabled"] = "false";
        EnablePilot(builder.Configuration);
        builder.Configuration[Pilot + "SourceRevision"] = Guid.Empty.ToString();

        Assert.Throws<InvalidOperationException>(() => MemberEntryPilot.Read(builder, Client()));
    }
}
