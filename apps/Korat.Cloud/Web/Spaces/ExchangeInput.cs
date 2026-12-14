using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Korat.Cloud.Web.Oauth;
using Microsoft.Extensions.Primitives;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static Korat.Cloud.Web.Spaces.ValidatedTokenFields;

namespace Korat.Cloud.Web.Spaces;

// Read only after the server has authenticated the code or refresh token.
// A projection is not authority. Check the exact stored grant on each use.
internal sealed record ExchangeInput(Guid? ActivationId, string AuthorizationId, Guid AccountId,
    string ClientId, string SpaceId, string TokenId, string ReferenceDigest, string Resource,
    bool OfflineAccess, bool AccessOffline, bool Refresh, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt,
    string? RedirectUri, string Challenge, string? OwnerCallbackDigest = null)
{
    internal const string OwnerCallbackClaim = "korat:owner_callback";
    public override string ToString() => nameof(ExchangeInput);

    internal static ExchangeInput? Parse(ClaimsPrincipal principal, Uri issuer, OpenIddictRequest request)
    {
        if (Read(principal, issuer) is not { } fields ||
            request.GrantType is not (GrantTypes.AuthorizationCode or GrantTypes.RefreshToken))
            return null;

        var refresh = request.GrantType == GrantTypes.RefreshToken;
        var raw = refresh ? request.RefreshToken : request.Code;
        var type = refresh ? TokenTypeIdentifiers.RefreshToken : TokenTypeIdentifiers.Private.AuthorizationCode;
        var client = fields.Take(KoratOAuthConstants.ClientClaim);
        var space = fields.Take(KoratOAuthConstants.SpaceClaim);
        var authorization = fields.Take(Claims.Private.AuthorizationId);
        var token = fields.Take(Claims.Private.TokenId);
        var resource = fields.Take(Claims.Private.Resource);
        if (string.IsNullOrWhiteSpace(raw) || fields.Take(Claims.Private.TokenType) != type ||
            string.IsNullOrEmpty(client) || client.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ||
            request.ClientId != client || fields.Take(Claims.Private.Presenter) != client ||
            !CanonicalId(fields.Take(Claims.Subject), "N", out var account) ||
            !CanonicalId(space, "N", out _) || !CanonicalId(authorization, "D", out _) ||
            !CanonicalId(token, "D", out _) || resource is null ||
            !fields.Dates(out var issuedAt, out var expiresAt) ||
            !fields.ReadScopes(out var offline) || (refresh && !offline))
            return null;

        var kind = fields.Take(OrganizationPublications.MemberKindClaim);
        var marker = fields.Take(OrganizationPublications.MemberActivationClaim);
        Guid? activation = null;
        if (kind != null || marker != null)
        {
            if (kind != OrganizationPublications.MemberKind || !CanonicalId(marker, "N", out var id)) return null;
            activation = id;
        }
        else if (!offline) return null; // the existing owner flow always grants offline access

        // Omission inherits the one original resource. A normalizing getter
        // could silently collapse a list of identical values.
        var shared = issuer.AbsoluteUri + "mcp";
        if ((resource != shared && (activation != null || !FixedSpace(resource, shared))) ||
            request.HasParameter(Parameters.Audience) ||
            (request.TryGetParameter(Parameters.Resource, out var target) &&
                ((StringValues)target is not [var single] || single != resource)))
            return null;

        var accessOffline = offline;
        if (request.HasParameter(Parameters.Scope))
        {
            if (request.Scope == KoratOAuthConstants.McpScope && refresh) accessOffline = false;
            else if (!MatchesScopes(request.Scope, offline)) return null;
        }

        // Both private principals retain the approved callback and S256
        // challenge. Only the code exchange supplies a verifier to OpenIddict.
        var redirect = fields.Take(Claims.Private.RedirectUri);
        var challenge = fields.Take(Claims.Private.CodeChallenge);
        var implicitCallback = fields.Take(OwnerCallbackClaim);
        if (redirect == null)
        {
            if (activation != null || implicitCallback is not { Length: 64 } ||
                !implicitCallback.All(char.IsAsciiHexDigitUpper) ||
                (request.RedirectUri != null && MemberRequestCallback.Digest(request.RedirectUri) != implicitCallback))
                return null;
        }
        else if (string.IsNullOrWhiteSpace(redirect) || implicitCallback != null ||
            (!refresh && request.RedirectUri != redirect)) return null;

        if (fields.Take(Claims.Private.CodeChallengeMethod) != "S256" ||
            challenge is not { Length: 43 } || !MemberConsentWorkflow.CanonicalChallenge(challenge) ||
            string.IsNullOrEmpty(fields.Take(Claims.Private.ClaimDestinationsMap)) || !fields.Empty ||
            (refresh ? request.RedirectUri != null || request.Code != null || request.CodeVerifier != null
                     : request.RefreshToken != null ||
                       string.IsNullOrEmpty(request.CodeVerifier)))
            return null;

        var digest = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
        return new(activation, authorization, account, client, space, token, digest, resource,
            offline, accessOffline, refresh, issuedAt, expiresAt, redirect, challenge, implicitCallback);
    }

    private static bool FixedSpace(string resource, string shared) =>
        resource.StartsWith(shared + "/", StringComparison.Ordinal) &&
        resource.Length > shared.Length + 1 &&
        resource[(shared.Length + 1)..].All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
}

internal sealed record ExchangeAuthority(string ApplicationId, string ApplicationVersion,
    LiveMemberBinding? Member, DateTimeOffset NotAfter)
{
    public override string ToString() => nameof(ExchangeAuthority);
}
