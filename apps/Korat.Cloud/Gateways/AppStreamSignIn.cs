using System.Security.Cryptography;
using System.Text;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Oauth;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using OpenIddict.Validation;

namespace Korat.Cloud.Gateways;

/// <summary>
/// An app on a relay stream of its own. Everything here comes from the token and the database:
/// what the app says about itself in Hello decides nothing.
/// </summary>
/// <param name="ConsumerId">
/// The identity that <c>/mcp</c> derives for the same app, so one permission covers both.
/// </param>
public sealed record AppStream(UserId Owner, SpaceId SpaceId, ConsumerId ConsumerId, string AuthorizationId)
{
    /// <summary>
    /// The node of this stream. An app that could choose it could take the node of a publisher in
    /// the same Space, and with it that publisher's side of other sessions.
    /// </summary>
    public NodeId NodeId { get; } = new(Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes("korat-app-node:" + ConsumerId.Value)))[..32]);
}

/// <summary>
/// Sign-in of an app at the relay gateway with the access token of its OAuth consent. The app
/// then encrypts its sessions up to the publisher, which <c>/mcp</c> cannot offer: there the hub
/// itself is the MCP server.
/// </summary>
public sealed class AppStreamSignIn(
    OpenIddictValidationService tokens,
    IOpenIddictAuthorizationManager authorizations,
    IMetadataRepository repository,
    KoratDbContext db)
{
    /// <summary>The same conditions as at the shared <c>/mcp</c> address, or null.</summary>
    public async Task<AppStream?> SignInAsync(string token, CancellationToken ct)
    {
        System.Security.Claims.ClaimsPrincipal principal;
        try
        {
            principal = await tokens.ValidateAccessTokenAsync(token, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null; // not a token of this hub, expired or revoked
        }

        // The gateway can listen on another host than the console, so the origin of the audience
        // cannot be compared with this request. It needs no comparison: the hub issues tokens for
        // its own origin only, and this token was issued here.
        if (!principal.HasScope(KoratOAuthConstants.McpScope)
            || principal.GetAudiences() is not [var audience]
            || !Uri.TryCreate(audience, UriKind.Absolute, out var resource) || resource.AbsolutePath != "/mcp"
            // An employee's token is good for one approved service at /mcp and for nothing else.
            || principal.Claims.Any(c => c.Type is OrganizationPublications.MemberKindClaim
                or OrganizationPublications.MemberActivationClaim)
            || !Guid.TryParse(principal.GetClaim(OpenIddictConstants.Claims.Subject), out var subject)
            || !Guid.TryParseExact(principal.GetClaim(KoratOAuthConstants.SpaceClaim), "N", out var space)
            || principal.GetClaim(KoratOAuthConstants.ClientClaim) is not { Length: > 0 } client
            || principal.GetAuthorizationId() is not { Length: > 0 } authorization)
            return null;

        var owner = new UserId(subject);
        var spaceId = new SpaceId(space.ToString("N"));
        var app = new AppStream(owner, spaceId,
            SpaceMcpConsumerIdentity.DeriveOAuth(client, owner, spaceId), authorization);
        return await IsStillValidAsync(app, ct) ? app : null;
    }

    /// <summary>
    /// Whether a stream may stay open: the consent stands, the account is active and still owns the
    /// Space. The access token expires after an hour, but the consent behind it does not.
    /// </summary>
    public async Task<bool> IsStillValidAsync(AppStream app, CancellationToken ct) =>
        await authorizations.FindByIdAsync(app.AuthorizationId, ct) is { } authorization
        && await authorizations.HasStatusAsync(authorization, OpenIddictConstants.Statuses.Valid, ct)
        && await db.Users.AnyAsync(u => u.Id == app.Owner && u.Status == UserStatus.Active, ct)
        && (await repository.GetSpaceAsync(app.SpaceId, ct))?.OwnerUserId == app.Owner;
}
