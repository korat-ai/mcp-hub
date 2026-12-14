using System.Globalization;
using System.Security.Claims;
using Korat.Cloud.Web.Oauth;
using Korat.Cloud.Web.Spaces;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string AccessResource = ConsentOrigin + "/mcp";
    private static readonly DateTimeOffset AccessIssued = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private static ClaimsPrincipal AccessSample(bool offline = false, string resource = AccessResource) =>
        AccessPrincipal(new(Guid.NewGuid(), Guid.NewGuid().ToString(), Guid.NewGuid(), "application", ConsentClientId,
            Guid.NewGuid().ToString("N"), "service"), Guid.NewGuid().ToString(), resource, offline,
            AccessIssued, AccessIssued.AddMinutes(5));

    private static MemberAccessEvidence? ParseSample(ClaimsPrincipal principal) =>
        MemberAccessEvidence.Parse(principal, new Uri(ConsentOrigin), AccessResource);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AccessClaimsRequireEveryFieldExactlyOnceEvenWhenGettersCollapseDuplicates(bool offline)
    {
        var principal = AccessSample(offline);
        var evidence = Assert.IsType<MemberAccessEvidence>(ParseSample(principal));
        Assert.Equal(offline, evidence.OfflineAccess);
        Assert.Equal(AccessIssued, evidence.IssuedAt);
        Assert.Equal(AccessIssued.AddMinutes(5), evidence.ExpiresAt);
        Assert.Equal(principal.GetTokenId(), evidence.TokenId);
        Assert.NotEqual(principal.GetClaim(Claims.JwtId), evidence.TokenId);
        Assert.Equal(nameof(MemberAccessEvidence), evidence.ToString());

        var claims = principal.Claims.ToArray();
        foreach (var claim in claims)
        {
            var missing = new ClaimsPrincipal(new ClaimsIdentity(claims.Where(c => c != claim), "synthetic"));
            Assert.Null(ParseSample(missing));
            var repeated = new ClaimsPrincipal(new ClaimsIdentity(claims.Append(claim), "synthetic"));
            if (claim.Type == Claims.Private.Presenter) Assert.Single(repeated.GetPresenters());
            Assert.Null(ParseSample(repeated));
        }
    }

    [Fact]
    public void AccessClaimsAllowBothScopeOrdersWithoutAllowingDuplicatesOrExpansion()
    {
        var principal = AccessSample(offline: true);
        var identity = Assert.Single(principal.Identities);
        identity.SetClaim(Claims.Scope, "offline_access korat:mcp");
        Assert.True(Assert.IsType<MemberAccessEvidence>(ParseSample(principal)).OfflineAccess);
        foreach (var scope in new[] { "korat:mcp", "korat:mcp  offline_access", "korat:mcp offline_access ",
                     "korat:mcp offline_access offline_access", "korat:mcp offline_access openid" })
        {
            identity.SetClaim(Claims.Scope, scope);
            Assert.Null(ParseSample(principal));
        }
        identity.AddClaim(new(Claims.Private.Scope, "openid"));
        Assert.Null(ParseSample(principal));
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("app ")]
    [InlineData("ap p")]
    [InlineData("app\r\n")]
    public void AccessClaimsRejectMalformedClientsEvenWhenAllThreeFieldsAgree(string client)
    {
        var principal = AccessSample();
        foreach (var type in new[] { Claims.ClientId, Claims.Private.Presenter, KoratOAuthConstants.ClientClaim })
            principal.SetClaim(type, client);
        Assert.Null(ParseSample(principal));
    }

    [Fact]
    public void AccessClaimsRejectNoncanonicalTimesAndEmptyLifetimes()
    {
        var principal = AccessSample();
        var date = principal.GetClaim(Claims.Private.CreationDate)!;
        principal.SetClaim(Claims.Private.CreationDate, date.ToLowerInvariant());
        Assert.Null(ParseSample(principal));
        principal.SetCreationDate(AccessIssued);
        principal.SetExpirationDate(AccessIssued);
        principal.SetClaim(Claims.ExpiresAt, principal.GetClaim(Claims.IssuedAt)!);
        Assert.Null(ParseSample(principal));
    }

    [Theory]
    [InlineData("iss", ConsentOrigin)]
    [InlineData("aud", AccessResource + "/fixed")]
    [InlineData("oi_aud", "https://other.example.test/mcp")]
    [InlineData("client_id", "different")]
    [InlineData("oi_prst", "different")]
    [InlineData("korat:client", "different")]
    [InlineData("korat:kind", "owner")]
    [InlineData("sub", "00000000000000000000000000000000")]
    [InlineData("korat:space", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("korat:activation", "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa")]
    [InlineData("oi_au_id", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("oi_au_id", " aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa")]
    [InlineData("oi_tkn_id", "00000000-0000-0000-0000-000000000000")]
    [InlineData("oi_tkn_typ", "refresh_token")]
    [InlineData("oi_scp", "offline_access")]
    [InlineData("scope", "korat:mcp offline_access")]
    [InlineData("scope", "korat:mcp korat:mcp")]
    [InlineData("iat", "1800000001")]
    [InlineData("iat", "01800000000")]
    [InlineData("exp", "1800000299")]
    [InlineData("oi_crt_dt", "invalid")]
    [InlineData("oi_exp_dt", "invalid")]
    public void AccessClaimsRejectMalformedAndConflictingFields(string type, string value)
    {
        var principal = AccessSample();
        var identity = Assert.Single(principal.Identities);
        var original = Assert.Single(identity.FindAll(type));
        identity.RemoveClaim(original);
        identity.AddClaim(new(type, value, original.ValueType, original.Issuer));
        Assert.Null(ParseSample(principal));
    }

    [Theory]
    [InlineData("SUB", "other")]
    [InlineData("oi_rsrc", AccessResource)]
    [InlineData("azp", "other")]
    [InlineData("oi_scp", "openid")]
    [InlineData("korat:kind", "owner")]
    public void AccessClaimsRejectExtraAliasesAndScopes(string type, string value)
    {
        var principal = AccessSample();
        Assert.Single(principal.Identities).AddClaim(new(type, value));
        Assert.Null(ParseSample(principal));
    }

    [Fact]
    public void AccessClaimsRequireOneAuthenticatedMemberIdentity()
    {
        var principal = AccessSample();
        Assert.Null(ParseSample(new ClaimsPrincipal(new ClaimsIdentity(principal.Claims))));
        Assert.Null(ParseSample(new ClaimsPrincipal()));
        Assert.Null(ParseSample(new ClaimsPrincipal(new ClaimsIdentity(
            principal.Claims.Where(c => c.Type is not ("korat:activation" or "korat:kind")), "owner"))));
        principal.AddIdentity(new ClaimsIdentity());
        Assert.Null(ParseSample(principal));
    }

    [Fact]
    public void AccessClaimsRequireTheTrustedSharedEndpointEvenWhenBothAudiencesMatch()
    {
        foreach (var resource in new[] { AccessResource + "/fixed", AccessResource + "/", AccessResource + "?query",
                     "https://other.example.test/mcp" })
            Assert.Null(MemberAccessEvidence.Parse(AccessSample(resource: resource), new Uri(ConsentOrigin), resource));

        var principal = AccessSample();
        Assert.Null(MemberAccessEvidence.Parse(principal, new Uri(ConsentOrigin + "/path"), AccessResource));
        Assert.Null(MemberAccessEvidence.Parse(principal, new Uri("/", UriKind.Relative), AccessResource));
        Assert.Null(MemberAccessEvidence.Parse(principal, new Uri("https://other.example.test"), AccessResource));
    }

    private static ClaimsPrincipal AccessPrincipal(MemberBindingKey key, string tokenId, string resource, bool offline,
        DateTimeOffset issuedAt, DateTimeOffset expiresAt)
    {
        var issuer = new Uri(resource).GetLeftPart(UriPartial.Authority) + "/";
        var identity = new ClaimsIdentity("synthetic");
        void Signed(string type, string value, string valueType = ClaimValueTypes.String) =>
            identity.AddClaim(new(type, value, valueType, issuer));

        Signed(Claims.Issuer, issuer);
        Signed(Claims.Audience, resource);
        Signed(Claims.Subject, key.AccountId.ToString("N"));
        Signed(Claims.JwtId, Guid.NewGuid().ToString());
        Signed(Claims.ClientId, key.ClientId);
        Signed(Claims.Private.Presenter, key.ClientId);
        Signed(KoratOAuthConstants.ClientClaim, key.ClientId);
        Signed(KoratOAuthConstants.SpaceClaim, key.SpaceId);
        Signed(OrganizationPublications.MemberKindClaim, OrganizationPublications.MemberKind);
        Signed(OrganizationPublications.MemberActivationClaim, key.ActivationId.ToString("N"));
        Signed(Claims.IssuedAt, issuedAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), ClaimValueTypes.Integer64);
        Signed(Claims.ExpiresAt, expiresAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), ClaimValueTypes.Integer64);
        Signed(Claims.Scope, offline ? "korat:mcp offline_access" : "korat:mcp");

        identity.SetTokenType(TokenTypeIdentifiers.AccessToken);
        identity.SetTokenId(tokenId);
        identity.SetAuthorizationId(key.AuthorizationId);
        identity.SetAudiences(resource);
        if (offline) identity.SetScopes("korat:mcp", "offline_access");
        else identity.SetScopes("korat:mcp");
        identity.SetCreationDate(issuedAt);
        identity.SetExpirationDate(expiresAt);
        return new(identity);
    }
}
