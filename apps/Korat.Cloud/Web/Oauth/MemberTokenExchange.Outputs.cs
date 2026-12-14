using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;
using Token = OpenIddict.EntityFrameworkCore.Models.OpenIddictEntityFrameworkCoreToken;

namespace Korat.Cloud.Web.Oauth;

internal sealed partial class MemberTokenExchange
{
    private sealed record Output(string Id, string Type, DateTime Created, DateTime Expires, string Reference, string Payload)
    {
        public override string ToString() => nameof(Output);
    }

    private static string Digest(string value) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private Output[] StageOutputs(Pending work, ProcessSignInContext context)
    {
        var response = context.Response;
        var input = work.Input;
        if (work.Added.Count != (input.OfflineAccess ? 2 : 1) ||
            !context.GenerateAccessToken || !context.IncludeAccessToken ||
            context.GenerateRefreshToken != input.OfflineAccess || context.IncludeRefreshToken != input.OfflineAccess ||
            response.AccessToken != context.AccessToken || response.RefreshToken != context.RefreshToken ||
            response.TokenType != TokenTypes.Bearer || response.ExpiresIn is not > 0 ||
            response.GetParameters().Keys.Any(k => k is not (Parameters.AccessToken or Parameters.RefreshToken or
                Parameters.Scope or Parameters.ExpiresIn or Parameters.TokenType)) ||
            (response.Scope != null || !input.Refresh) && !ValidatedTokenFields.MatchesScopes(response.Scope, input.AccessOffline))
            throw new InvalidOperationException();

        var access = CaptureToken(context.AccessTokenPrincipal, context.AccessToken, false);
        if (response.ExpiresIn > (access.Expires - access.Created).TotalSeconds) throw new InvalidOperationException();
        if (input.OfflineAccess) return [access, CaptureToken(context.RefreshTokenPrincipal, context.RefreshToken, true)];
        if (context.RefreshTokenPrincipal != null || context.RefreshToken != null) throw new InvalidOperationException();
        return [access];

        Output CaptureToken(ClaimsPrincipal? p, string? raw, bool refresh)
        {
            // These are OpenIddict's generation principals, before serialization.
            // In 7.5 refresh can carry the old private type. Use the new row's
            // type and ID, and require the exact effective claims on each.
            var type = refresh ? TokenTypeIdentifiers.RefreshToken : TokenTypeIdentifiers.AccessToken;
            if (p?.Identities.ToArray() is not [{ IsAuthenticated: true, Actor: null }] || !AllowedClaims(p, refresh) ||
                !ValidatedTokenFields.MatchesScopes(string.Join(" ", p.FindAll(Claims.Private.Scope).Select(c => c.Value)),
                    refresh || input.AccessOffline) ||
                p.GetAuthorizationId() != input.AuthorizationId || p.GetClaim(Claims.Subject) != input.AccountId.ToString("N") ||
                p.GetClaim(Claims.Private.Issuer) != context.Options.Issuer!.AbsoluteUri ||
                p.GetClaim(Claims.Private.Presenter) != input.ClientId || p.GetClaim(KoratOAuthConstants.ClientClaim) != input.ClientId ||
                p.GetClaim(KoratOAuthConstants.SpaceClaim) != input.SpaceId ||
                p.GetClaim(OrganizationPublications.MemberActivationClaim) != input.ActivationId?.ToString("N") ||
                p.GetClaim(OrganizationPublications.MemberKindClaim) != (input.ActivationId == null ? null : OrganizationPublications.MemberKind) ||
                p.GetClaim(refresh ? Claims.Private.Resource : Claims.Private.Audience) != input.Resource ||
                (refresh ? p.GetClaim(Claims.Private.RedirectUri) != input.RedirectUri ||
                           p.GetClaim(ExchangeInput.OwnerCallbackClaim) != input.OwnerCallbackDigest ||
                           p.GetClaim(Claims.Private.CodeChallenge) != input.Challenge ||
                           p.GetClaim(Claims.Private.CodeChallengeMethod) != "S256"
                         : p.GetClaim(Claims.ClientId) != input.ClientId) ||
                string.IsNullOrEmpty(raw) || p.GetTokenId() is not { Length: > 0 } id || id == input.TokenId ||
                work.Added.Single(t => t.Id == id) is not { Payload.Length: > 0, CreationDate: { } created,
                    ExpirationDate: { } expires } token || db.Entry(token).State != EntityState.Unchanged ||
                token.Type != type || token.ReferenceId != Digest(raw) || created < input.IssuedAt.UtcDateTime ||
                created != p.GetCreationDate()?.UtcDateTime || expires != p.GetExpirationDate()?.UtcDateTime)
                throw new InvalidOperationException();
            return new(id, type, created, expires, token.ReferenceId, Digest(token.Payload));
        }
    }

    private static bool AllowedClaims(ClaimsPrincipal principal, bool refresh)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var claim in principal.Claims)
        {
            if (claim.Type == Claims.Private.Scope) continue;
            if (!seen.Add(claim.Type)) return false;
            if (claim.Type is Claims.Subject or Claims.Private.AuthorizationId or Claims.Private.TokenId or
                Claims.Private.Issuer or Claims.Private.CreationDate or Claims.Private.ExpirationDate or
                Claims.Private.Presenter or KoratOAuthConstants.ClientClaim or KoratOAuthConstants.SpaceClaim or
                OrganizationPublications.MemberActivationClaim or OrganizationPublications.MemberKindClaim) continue;
            if (refresh ? claim.Type is not (Claims.Private.Resource or Claims.Issuer or Claims.Private.TokenType or
                    Claims.Private.ClaimDestinationsMap or Claims.Private.CodeChallenge or Claims.Private.CodeChallengeMethod or
                    Claims.Private.RedirectUri or ExchangeInput.OwnerCallbackClaim) : claim.Type is not (Claims.Private.Audience or Claims.ClientId))
                return false;
        }
        return true;
    }

    private static async Task<bool> OutputsMatchAsync(KoratDbContext read, Pending work, CancellationToken ct)
    {
        var ids = work.Outputs.Select(t => t.Id).ToArray();
        var subject = work.Input.AccountId.ToString("N");
        var rows = await read.Set<Token>().AsNoTracking().Where(t => ids.Contains(t.Id!) &&
            t.Status == Statuses.Valid && t.Subject == subject && t.RedemptionDate == null &&
            EF.Property<string>(t, "ApplicationId") == work.Authority!.ApplicationId &&
            EF.Property<string>(t, "AuthorizationId") == work.Input.AuthorizationId)
            .Select(t => new { t.Id, t.Type, t.CreationDate, t.ExpirationDate, t.ReferenceId, t.Payload })
            .ToListAsync(ct);
        return rows.Count == ids.Length && work.Outputs.All(output => rows.Any(t =>
            t.Id == output.Id && t.Type == output.Type && t.CreationDate == output.Created &&
            t.ExpirationDate == output.Expires && t.ReferenceId == output.Reference &&
            t.Payload != null && Digest(t.Payload) == output.Payload));
    }

    private async Task RetireAsync(Pending work)
    {
        // A failed commit acknowledgement is not evidence of rollback.
        // Cleanup has its own cancellation budget and never retries issuance.
        var outcome = "unknown";
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var ct = budget.Token;
            var ids = work.Outputs.Select(t => t.Id).ToArray();
            await using (var cleanup = await factory.CreateDbContextAsync(ct))
            {
                var revision = Guid.NewGuid().ToString();
                await cleanup.Set<Token>().Where(t => ids.Contains(t.Id!) && t.Status == Statuses.Valid &&
                    EF.Property<string>(t, "AuthorizationId") == work.Input.AuthorizationId)
                    .ExecuteUpdateAsync(set => set.SetProperty(t => t.Status, Statuses.Revoked)
                        .SetProperty(t => t.ConcurrencyToken, revision), ct);
            }
            await using var read = await factory.CreateDbContextAsync(ct);
            if (await read.Set<Token>().CountAsync(t => ids.Contains(t.Id!) && t.Status == Statuses.Revoked, ct) == ids.Length)
                outcome = "retired";
        }
        catch (Exception) { }
        logger.LogWarning("Token delivery withheld. Commit acknowledged: {Committed}. Output cleanup: {Outcome}.",
            work.Committed, outcome);
    }
}
