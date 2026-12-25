using Korat.Cloud.Web.Oauth;
using Korat.Persistence;

namespace Korat.Cloud.Web.Spaces;

// Startup scope for an isolated installation. Publication review, current
// membership, client registration and fresh consent are still mandatory.
internal sealed record MemberEntryPilot(Guid OrganizationId, string SpaceId, string ServerId,
    Guid SourceRevision, string ClientId, string RedirectDigest)
{
    private const string Prefix = "Organizations:MemberPilot:";
    internal CodexProfileTarget? CodexProfile { get; init; }

    internal static MemberEntryPilot? Read(WebApplicationBuilder builder, SpaceMcpOAuthOptions client)
    {
        var config = builder.Configuration;
        if (!config.GetValue<bool>(Prefix + "Enabled")) return null;
        if (builder.Environment.IsDevelopment() || builder.Environment.IsEnvironment("Testing") ||
            !config.GetValue<bool>("Organizations:MemberHttpCoverageEnabled") ||
            !config.GetValue<bool>("Organizations:MemberExpiryEnabled") ||
            !config.GetValue<bool>("Organizations:MemberRecoveryEnabled") ||
            !config.GetValue<bool>("Organizations:MemberCompletionEnabled"))
            throw new InvalidOperationException(
                "Employee pilot requires HTTPS transport, HTTP coverage, expiry, recovery and completion.");

        string Required(string key, int max)
        {
            var value = config[Prefix + key];
            if (string.IsNullOrWhiteSpace(value) || value.Length > max ||
                value.Trim() != value || value.Any(char.IsControl))
                throw new InvalidOperationException($"Invalid employee pilot setting {key}.");
            return value;
        }

        Guid Identifier(string key) =>
            Guid.TryParse(Required(key, 36), out var id) && id != Guid.Empty
                ? id : throw new InvalidOperationException($"Invalid employee pilot identifier {key}.");

        var clientId = Required("ClientId", 100);
        var callback = Required("RedirectUri", 2048);
        if (clientId != client.ClientId ||
            !Uri.TryCreate(callback, UriKind.Absolute, out var uri) || uri.Fragment.Length != 0 ||
            uri.UserInfo.Length != 0 || !client.RedirectUris.Contains(callback, StringComparer.Ordinal) ||
            !SpaceMcpOAuthClientSeeder.BuildDescriptor(client).RedirectUris.Any(u => u.OriginalString == callback))
            throw new InvalidOperationException("The employee pilot requires an exact pre-registered client and callback.");
        return new(Identifier("OrganizationId"), Required("SpaceId", 64), Required("ServerId", 64),
            Identifier("SourceRevision"), clientId, MemberRequestCallback.Digest(callback))
        {
            CodexProfile = CodexProfileTarget.Read(config[Prefix + "CodexCliVersion"],
                config["Korat:Cli:PublicOrigin"], clientId, callback)
        };
    }

    internal bool Includes(MemberServiceRequest request) =>
        request.OrganizationId == OrganizationId && request.SpaceId == SpaceId &&
        request.ServerId == ServerId && request.SourceRevision == SourceRevision &&
        request.ClientId == ClientId && request.RedirectDigest == RedirectDigest;

    public override string ToString() => nameof(MemberEntryPilot);
}
