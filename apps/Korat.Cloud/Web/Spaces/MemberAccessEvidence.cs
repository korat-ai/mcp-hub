using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Claims;
using Korat.Cloud.Web.Oauth;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Korat.Cloud.Web.Spaces;

// Only for the principal returned by ValidateAccessTokenAsync. This projection
// neither authenticates the caller nor establishes a live service binding.
internal sealed record MemberAccessEvidence(Guid ActivationId, string AuthorizationId, Guid AccountId,
    string ClientId, string SpaceId, string TokenId, string Resource, bool OfflineAccess,
    DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt)
{
    public override string ToString() => nameof(MemberAccessEvidence);

    internal static MemberAccessEvidence? Parse(ClaimsPrincipal validated, Uri trustedIssuer, string requestedResource)
    {
        if (validated?.Identities.ToArray() is not [{ IsAuthenticated: true, Actor: null }] ||
            trustedIssuer is not { IsAbsoluteUri: true, Scheme: "https" or "http", UserInfo: "",
                AbsolutePath: "/", Query: "", Fragment: "" } ||
            requestedResource != trustedIssuer.AbsoluteUri + "mcp")
            return null;

        // OpenIddict 7.5 access shape. Normalized getters can collapse even
        // identical duplicates. Only the private scope can occur twice.
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var scopes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var claim in validated.Claims)
        {
            if (claim.Type == Claims.Private.Scope)
            {
                if (!scopes.Add(claim.Value)) return null;
            }
            else if (!fields.TryAdd(claim.Type, claim.Value)) return null;
        }

        string? Take(string type) => fields.Remove(type, out var value) ? value : null;

        if (Take(Claims.Issuer) != trustedIssuer.AbsoluteUri ||
            Take(Claims.Audience) != requestedResource || Take(Claims.Private.Audience) != requestedResource ||
            Take(Claims.Private.TokenType) != TokenTypeIdentifiers.AccessToken ||
            Take(OrganizationPublications.MemberKindClaim) != OrganizationPublications.MemberKind)
            return null;

        var client = Take(KoratOAuthConstants.ClientClaim);
        var space = Take(KoratOAuthConstants.SpaceClaim);
        var authorization = Take(Claims.Private.AuthorizationId);
        var token = Take(Claims.Private.TokenId);
        if (string.IsNullOrEmpty(client) || client.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ||
            Take(Claims.ClientId) != client || Take(Claims.Private.Presenter) != client ||
            !CanonicalId(Take(Claims.Subject), "N", out var account) ||
            !CanonicalId(Take(OrganizationPublications.MemberActivationClaim), "N", out var activation) ||
            !CanonicalId(space, "N", out _) || !CanonicalId(authorization, "D", out _) ||
            !CanonicalId(token, "D", out _) || !CanonicalId(Take(Claims.JwtId), "D", out _))
            return null;

        var offline = scopes.Remove(Scopes.OfflineAccess);
        if (!scopes.SetEquals([KoratOAuthConstants.McpScope]) || !MatchesScopes(Take(Claims.Scope), offline) ||
            !Timestamp(Take(Claims.Private.CreationDate), Take(Claims.IssuedAt), out var issuedAt) ||
            !Timestamp(Take(Claims.Private.ExpirationDate), Take(Claims.ExpiresAt), out var expiresAt) ||
            issuedAt >= expiresAt || fields.Count != 0)
            return null;

        return new(activation, authorization, account, client, space, token, requestedResource, offline, issuedAt, expiresAt);
    }

    private static bool MatchesScopes(string? value, bool offline)
    {
        const string mcp = KoratOAuthConstants.McpScope;
        return offline
            ? value == mcp + " " + Scopes.OfflineAccess || value == Scopes.OfflineAccess + " " + mcp
            : value == mcp;
    }

    private static bool CanonicalId([NotNullWhen(true)] string? value, string format, out Guid id) =>
        Guid.TryParseExact(value, format, out id) && id != Guid.Empty && id.ToString(format) == value;

    private static bool Timestamp(string? restored, string? numeric, out DateTimeOffset date) =>
        DateTimeOffset.TryParseExact(restored, "r", CultureInfo.InvariantCulture, DateTimeStyles.None, out date) &&
        date.ToString("r", CultureInfo.InvariantCulture) == restored &&
        date.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) == numeric;
}
