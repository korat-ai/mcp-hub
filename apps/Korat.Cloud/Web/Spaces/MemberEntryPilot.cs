using Korat.Cloud.Web.Oauth;
using Korat.Persistence;

namespace Korat.Cloud.Web.Spaces;

// Only the registered application is fixed for a shared installation. The
// organization, publication and revision come from each verified request.
// An existing single-publication installation keeps its additional restriction.
internal sealed class MemberEntryPilot
{
    internal sealed record Publication(Guid OrganizationId, string SpaceId, string ServerId, Guid SourceRevision)
    {
        public override string ToString() => nameof(Publication);
    }

    private const string FixedPrefix = "Organizations:MemberPilot:";
    private const string SharedPrefix = "Organizations:MemberEntry:";
    internal Publication? FixedPublication { get; }
    internal string ClientId { get; }
    internal string RedirectDigest { get; }
    internal CodexProfileTarget? CodexProfile { get; }

    private MemberEntryPilot(Publication? publication, string clientId, string callback, CodexProfileTarget? profile)
    {
        FixedPublication = publication;
        ClientId = clientId;
        RedirectDigest = MemberRequestCallback.Digest(callback);
        CodexProfile = profile;
    }

    internal static MemberEntryPilot? Read(WebApplicationBuilder builder, SpaceMcpOAuthOptions client)
    {
        var config = builder.Configuration;
        var shared = config.GetValue<bool>(SharedPrefix + "Enabled");
        var scoped = config.GetValue<bool>(FixedPrefix + "Enabled");
        if (!shared && !scoped) return null;
        // Never interpret a partially moved pilot or a missing identifier
        // as permission to accept requests for other publications.
        if (shared && (scoped || new[] { "OrganizationId", "SpaceId", "ServerId", "SourceRevision" }
                .Any(key => config[FixedPrefix + key] != null || config[SharedPrefix + key] != null)))
            throw new InvalidOperationException("Choose either shared or publication-specific employee entry.");
        var prefix = shared ? SharedPrefix : FixedPrefix;
        if (builder.Environment.IsDevelopment() || builder.Environment.IsEnvironment("Testing") ||
            !config.GetValue<bool>("Organizations:MemberHttpCoverageEnabled") ||
            !config.GetValue<bool>("Organizations:MemberExpiryEnabled") ||
            !config.GetValue<bool>("Organizations:MemberRecoveryEnabled") ||
            !config.GetValue<bool>("Organizations:MemberCompletionEnabled"))
            throw new InvalidOperationException(
                "Employee pilot requires HTTPS transport, HTTP coverage, expiry, recovery and completion.");

        string Required(string key, int max)
        {
            var value = config[prefix + key];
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
        var publication = scoped
            ? new Publication(Identifier("OrganizationId"), Required("SpaceId", 64), Required("ServerId", 64),
                Identifier("SourceRevision"))
            : null;
        return new(publication, clientId, callback, CodexProfileTarget.Read(config[prefix + "CodexCliVersion"],
            config["Korat:Cli:PublicOrigin"], clientId, callback));
    }

    // A configuration match alone does not authorize access. Callers must
    // also check current membership, publication, application and consent.
    internal bool Includes(Guid organization, string space, string server, Guid revision) =>
        organization != Guid.Empty && revision != Guid.Empty &&
        !string.IsNullOrWhiteSpace(space) && !string.IsNullOrWhiteSpace(server) &&
        (FixedPublication is not { } fixedTarget ||
            (organization == fixedTarget.OrganizationId && space == fixedTarget.SpaceId &&
             server == fixedTarget.ServerId && revision == fixedTarget.SourceRevision));

    /// <summary>Whether employees can connect with this exact app and return address.</summary>
    internal bool Accepts(string clientId, string redirectDigest) =>
        clientId == ClientId && redirectDigest == RedirectDigest;

    internal bool Includes(MemberServiceRequest request) =>
        Accepts(request.ClientId, request.RedirectDigest) &&
        Includes(request.OrganizationId, request.SpaceId, request.ServerId, request.SourceRevision);

    public override string ToString() => nameof(MemberEntryPilot);
}
