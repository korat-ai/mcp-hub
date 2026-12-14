using System.Security.Claims;
using Korat.Cloud.Web.Oauth;
using static Korat.Cloud.Web.Spaces.ValidatedTokenFields;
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
        if (Read(validated, trustedIssuer) is not { } fields || requestedResource != trustedIssuer.AbsoluteUri + "mcp")
            return null;

        if (fields.Take(Claims.Audience) != requestedResource || fields.Take(Claims.Private.Audience) != requestedResource ||
            fields.Take(Claims.Private.TokenType) != TokenTypeIdentifiers.AccessToken ||
            fields.Take(OrganizationPublications.MemberKindClaim) != OrganizationPublications.MemberKind)
            return null;

        var client = fields.Take(KoratOAuthConstants.ClientClaim);
        var space = fields.Take(KoratOAuthConstants.SpaceClaim);
        var authorization = fields.Take(Claims.Private.AuthorizationId);
        var token = fields.Take(Claims.Private.TokenId);
        if (string.IsNullOrEmpty(client) || client.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ||
            fields.Take(Claims.ClientId) != client || fields.Take(Claims.Private.Presenter) != client ||
            !CanonicalId(fields.Take(Claims.Subject), "N", out var account) ||
            !CanonicalId(fields.Take(OrganizationPublications.MemberActivationClaim), "N", out var activation) ||
            !CanonicalId(space, "N", out _) || !CanonicalId(authorization, "D", out _) ||
            !CanonicalId(token, "D", out _) || !CanonicalId(fields.Take(Claims.JwtId), "D", out _))
            return null;

        if (!fields.ReadScopes(out var offline) || !MatchesScopes(fields.Take(Claims.Scope), offline) ||
            !fields.Dates(out var issuedAt, out var expiresAt) || !fields.Empty)
            return null;

        return new(activation, authorization, account, client, space, token, requestedResource, offline, issuedAt, expiresAt);
    }
}
