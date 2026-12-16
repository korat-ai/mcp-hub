using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal sealed record EligibleSource(PublicationSourceSnapshot Snapshot, PublicationIdentity Identity)
{
    public string Mode => Identity.Mode == PublicationIdentityMode.LocalProfile ? "localProfile" : "anonymousHttp";
    public Guid? ProfileRevision => Identity.Mode == PublicationIdentityMode.LocalProfile ? Identity.Binding : null;
    public string? PublisherNode => Identity.Mode == PublicationIdentityMode.LocalProfile
        ? Snapshot.Server.PublisherNodeId.Value : null;

    public bool MatchesDefinition(PublicationScope scope, OrganizationPublication row) =>
        Snapshot.Server.Id.Value == row.ServerId && Snapshot.Server.SpaceId.Value == scope.SpaceId &&
        Snapshot.Revision == row.SourceRevision && Identity.Binding == row.ExecutionBinding &&
        Mode == row.Mode && PublisherNode == row.PublisherNode &&
        McpServerDefinition.Digest(Snapshot.Server) == row.DefinitionDigest;

    public override string ToString() => nameof(EligibleSource);
}

internal sealed partial class OrganizationPublications
{
    private static async Task<Dictionary<string, EligibleSource>> CatalogSourcesAsync(KoratDbContext db,
        PublicationScope scope, string[]? permitted, CancellationToken ct)
    {
        var sources = new Dictionary<string, EligibleSource>(StringComparer.Ordinal);
        var candidates = await PublicationSourceReader.ReadForCatalogAsync(db, new(scope.SpaceId), permitted, ct);
        var profiles = candidates.Any(c => c.Server.Transport == "Stdio")
            ? await ProfilesAsync(db, scope, permitted, null, ct) : null;
        foreach (var candidate in candidates)
        {
            var source = Identify(scope, candidate, profiles);
            if (source != null) sources.Add(candidate.Server.Id.Value, source);
        }
        return sources;
    }

    // Load only opaque activation revisions. Both the authority registry and the
    // node must agree on identity and placement. The SQL locks both on writes.
    private sealed record LocalActivation(string NodeId, Guid SourceRevision, Guid Revision);
    private static async Task<Dictionary<string, LocalActivation>> ProfilesAsync(KoratDbContext db,
        PublicationScope scope, string[]? permitted, string? lockServerId, CancellationToken ct)
    {
        var registry = lockServerId != null
            ? db.Set<OrganizationPublisherProfile>().FromSql($"""
                SELECT p.* FROM "OrganizationPublisherProfiles" p
                JOIN "Nodes" n ON p."NodeId" = n."Id"
                WHERE p."BindingId" = {scope.BindingId} AND p."ServerId" = {lockServerId}
                  AND n."SpaceId" = {scope.SpaceId} AND n."Kind" = 'Publisher'
                FOR SHARE OF p, n
                """)
            : db.Set<OrganizationPublisherProfile>().Where(p => p.BindingId == scope.BindingId &&
                db.Nodes.Any(n => n.Id == p.NodeId && n.SpaceId == scope.SpaceId && n.Kind == NodeKind.Publisher));
        if (permitted != null) registry = registry.Where(p => permitted.Contains(p.ServerId));
        return await registry.AsNoTracking()
            .Where(p => p.ProfileId != Guid.Empty && p.Revision != Guid.Empty)
            .Select(p => new { p.ServerId, p.NodeId, p.SourceRevision, p.Revision })
            .ToDictionaryAsync(p => p.ServerId, p => new LocalActivation(p.NodeId, p.SourceRevision, p.Revision), ct);
    }

    private static EligibleSource? Identify(PublicationScope scope, PublicationSourceSnapshot? input,
        IReadOnlyDictionary<string, LocalActivation>? profiles)
    {
        if (input is null || input.HasStoredCredential) return null;
        var server = input.Server;
        if (server.SpaceId.Value != scope.SpaceId || string.IsNullOrWhiteSpace(server.DisplayName) ||
            server.DisplayName.Length > 128 || server.DisplayName.Any(char.IsControl) ||
            server.DisplayName.Contains("://", StringComparison.Ordinal) ||
            server.LaunchCommand.Contains('\u001f') || server.LaunchArguments.Contains('\u001f') ||
            server.RemoteUrl?.Contains('\u001f') == true) return null;

        // Resolve the execution identity from trusted installation state only.
        // OAuth documents and other authenticated HTTP profiles need a separate
        // principal continuity proof. A server ID or a masked hint is insufficient.
        if (server.Transport == McpServerTransports.HttpCloud && server.AuthMode == McpServerAuthModes.None &&
            string.IsNullOrEmpty(server.LaunchCommand) && string.IsNullOrEmpty(server.LaunchArguments) &&
            string.IsNullOrEmpty(server.AuthHeaderName) &&
            Uri.TryCreate(server.RemoteUrl, UriKind.Absolute, out var remote) &&
            remote.Scheme == Uri.UriSchemeHttps && remote.UserInfo == "" && remote.Host.Length > 0 &&
            remote.Query == "" && remote.Fragment == "")
            return new(input, new(PublicationIdentityMode.HttpAnonymous, input.Revision));

        if (server.Transport != "Stdio" || !NodeId.IsWellFormed(server.PublisherNodeId.Value) ||
            string.IsNullOrWhiteSpace(server.LaunchCommand) || !string.IsNullOrEmpty(server.RemoteUrl) ||
            !string.IsNullOrEmpty(server.AuthMode) || !string.IsNullOrEmpty(server.AuthHeaderName)) return null;

        // One operator-confirmed execution profile for this exact Space binding,
        // node and definition. Do not infer OS identity from the connected node.
        if (profiles is null || !profiles.TryGetValue(server.Id.Value, out var activation) ||
            activation.NodeId != server.PublisherNodeId.Value || activation.SourceRevision != input.Revision)
            return null;
        return new(input, new(PublicationIdentityMode.LocalProfile, activation.Revision));
    }

    private static async Task<EligibleSource?> PinSourceAsync(KoratDbContext db, PublicationScope scope, string serverId,
        Guid revision, CancellationToken ct)
    {
        var snapshot = await PublicationSourceReader.ReadForDecisionAsync(
            db, new(scope.SpaceId), new(serverId), revision, ct);
        var profiles = snapshot?.Server.Transport == "Stdio"
            ? await ProfilesAsync(db, scope, null, serverId, ct) : null;
        return Identify(scope, snapshot, profiles);
    }
}
