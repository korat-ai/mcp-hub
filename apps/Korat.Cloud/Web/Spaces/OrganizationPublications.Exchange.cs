using System.Data;
using System.Text.Json;
using Korat.Cloud.Web.Oauth;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OpenIddict.EntityFrameworkCore.Models;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    // The coordinator owns the transaction. The first read pins every mutable
    // dependency; a concurrent change since the snapshot aborts serialization.
    // The last read uses a fresh snapshot and must see the committed redemption.
    internal async Task<ExchangeAuthority?> ReadExchangeAuthorityAsync(KoratDbContext db, ExchangeInput input,
        bool redeemed, bool lockRows, DateTimeOffset observed, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!db.Database.IsNpgsql() || db.Database.CurrentTransaction is not { } tx ||
            tx.GetDbTransaction().IsolationLevel is not (IsolationLevel.Serializable or IsolationLevel.RepeatableRead) ||
            lockRows && tx.GetDbTransaction().IsolationLevel != IsolationLevel.Serializable ||
            lockRows == redeemed || input.IssuedAt > observed || observed >= input.ExpiresAt ||
            (input.Refresh || input.AccessOffline) && !input.OfflineAccess) return null;

        var subject = input.AccountId.ToString("N");
        var type = input.Refresh ? TokenTypeIdentifiers.RefreshToken : TokenTypeIdentifiers.Private.AuthorizationCode;
        var status = redeemed ? Statuses.Redeemed : Statuses.Valid;
        var query = from token in db.Set<OpenIddictEntityFrameworkCoreToken>()
                    join auth in db.Set<OpenIddictEntityFrameworkCoreAuthorization>()
                        on EF.Property<string>(token, "AuthorizationId") equals auth.Id
                    join app in db.Set<OpenIddictEntityFrameworkCoreApplication>()
                        on EF.Property<string>(auth, "ApplicationId") equals app.Id
                    where token.Id == input.TokenId && token.ReferenceId == input.ReferenceDigest &&
                        token.Subject == subject && token.Type == type && token.Status == status &&
                        token.CreationDate == input.IssuedAt.UtcDateTime && token.ExpirationDate == input.ExpiresAt.UtcDateTime &&
                        EF.Property<string>(token, "ApplicationId") == app.Id &&
                        auth.Id == input.AuthorizationId && auth.Subject == subject &&
                        auth.Type == AuthorizationTypes.Permanent && auth.Status == Statuses.Valid &&
                        app.ClientId == input.ClientId && app.ClientType == ClientTypes.Public
                    select new { app.Id, app.ConcurrencyToken, app.RedirectUris, app.Permissions, auth.Properties,
                        auth.Scopes, auth.CreationDate, token.RedemptionDate };
        var saved = await query.AsNoTracking().SingleOrDefaultAsync(ct);
        var redirect = input.RedirectUri == null ? input.OwnerCallbackDigest : MemberRequestCallback.Digest(input.RedirectUri);
        if (saved is null || string.IsNullOrWhiteSpace(saved.Id) || string.IsNullOrWhiteSpace(saved.ConcurrencyToken) ||
            saved.RedirectUris is null || redirect == null ||
            !MemberRequestCallback.TryMatch(saved.RedirectUris, redirect, out var position) ||
            (input.RedirectUri == null && (input.ActivationId != null || position != null)) ||
            (input.RedirectUri != null && input.OwnerCallbackDigest != null) ||
            !PermitsExchange(saved.Permissions, input.OfflineAccess) ||
            // The owner descriptor omits CreationDate. ReadBindingAsync requires
            // an exact match to the activation instant for member grants.
            saved.CreationDate is { } created && new DateTimeOffset(created).ToUnixTimeSeconds() > input.IssuedAt.ToUnixTimeSeconds() ||
            redeemed != saved.RedemptionDate.HasValue || saved.RedemptionDate < input.IssuedAt.UtcDateTime ||
            saved.RedemptionDate > clock.GetUtcNow().UtcDateTime) return null;

        if (lockRows)
        {
            await PinRegistrationAsync(db, saved.Id, input.ClientId, saved.ConcurrencyToken, ct);
            await db.Database.ExecuteSqlAsync($"""
                SELECT "Id" FROM "Spaces" WHERE "Id" = {input.SpaceId} FOR SHARE;
                SELECT "UserId" FROM "SpaceMembers" WHERE "SpaceId" = {input.SpaceId} AND "Role" = 'Owner'
                ORDER BY "UserId" FOR SHARE
                """, ct);
        }

        LiveMemberBinding? binding = null;
        var until = input.ExpiresAt;
        if (input.ActivationId is { } id)
        {
            var challenge = MemberConsentWorkflow.ChallengeDigest(input.AccountId, saved.Id, input.Challenge);
            var selection = from a in db.Set<MemberActivation>()
                            join r in db.Set<MemberServiceRequest>() on a.RequestId equals r.Id
                            join original in db.Set<MemberConsentDecision>() on r.ConsentRevision equals original.Revision
                            join fresh in db.Set<MemberConsentDecision>() on a.ConsentRevision equals fresh.Revision
                            join prior in db.Set<MemberConsentProof>() on original.AttemptId equals prior.AttemptId
                            join proof in db.Set<MemberConsentProof>() on fresh.AttemptId equals proof.AttemptId
                            where a.Id == id && a.AuthorizationId == input.AuthorizationId && a.AccountId == input.AccountId &&
                                r.ApplicationId == saved.Id && r.SpaceId == input.SpaceId && r.ClientId == input.ClientId &&
                                r.Resource == input.Resource && r.RedirectDigest == redirect && r.OfflineAccess == input.OfflineAccess &&
                                prior.StateDigest != proof.StateDigest && prior.ChallengeDigest != proof.ChallengeDigest &&
                                proof.ChallengeDigest == challenge
                            select r;
            var request = await selection.AsNoTracking().SingleOrDefaultAsync(ct);
            if (request is null || string.IsNullOrWhiteSpace(request.ServerId)) return null;
            if (lockRows) await PinExchangeMemberAsync(db, request, id, ct);
            var key = new MemberBindingKey(id, input.AuthorizationId, input.AccountId, saved.Id,
                input.ClientId, input.SpaceId, request.ServerId);
            var current = await ReadBindingAsync(db, key, observed, ct);
            if (current is null) return null;
            var (live, publication, checkedAt) = current.Value;
            if (publication.CurrentUntil(checkedAt) is not { } directoryLimit) return null;
            binding = live;
            until = new[] { until, directoryLimit, live.ExpiresAt, live.Path.ExpiresAt }.Min();
            observed = checkedAt;
        }
        else if (!input.OfflineAccess || !OwnerAuthorization(saved.Properties, saved.Scopes, input.SpaceId) ||
            !await OwnsResourceAsync(db, input, subject, ct))
            return null;

        if (lockRows)
            await db.Database.ExecuteSqlAsync($"""
                SELECT "Id" FROM "OpenIddictAuthorizations" WHERE "Id" = {input.AuthorizationId} FOR SHARE;
                SELECT "Id" FROM "OpenIddictTokens" WHERE "Id" = {input.TokenId} FOR UPDATE
                """, ct);
        ct.ThrowIfCancellationRequested();
        var now = clock.GetUtcNow();
        return now >= observed && now < until ? new(saved.Id, saved.ConcurrencyToken, binding, until) : null;
    }

    private static bool PermitsExchange(string? permissions, bool offline)
    {
        if (permissions is null || JsonSerializer.Deserialize<string[]>(permissions) is not { } allowed) return false;
        return allowed.Contains(Permissions.Endpoints.Authorization) && allowed.Contains(Permissions.Endpoints.Token) &&
            allowed.Contains(Permissions.GrantTypes.AuthorizationCode) && allowed.Contains(Permissions.ResponseTypes.Code) &&
            allowed.Contains(Permissions.Prefixes.Scope + KoratOAuthConstants.McpScope) &&
            (!offline || allowed.Contains(Permissions.GrantTypes.RefreshToken));
    }

    private static bool OwnerAuthorization(string? properties, string? scopes, string spaceId) =>
        properties == JsonSerializer.Serialize(new Dictionary<string, string>
            { [KoratOAuthConstants.AuthorizationSpaceProperty] = spaceId }) &&
        scopes is not null && JsonSerializer.Deserialize<string[]>(scopes) is
            [KoratOAuthConstants.McpScope, Scopes.OfflineAccess] or [Scopes.OfflineAccess, KoratOAuthConstants.McpScope];

    private static async Task<bool> OwnsResourceAsync(KoratDbContext db, ExchangeInput input, string subject,
        CancellationToken ct)
    {
        var space = await db.Spaces.AsNoTracking().Where(s => s.Id == input.SpaceId && s.OwnerUserId == subject &&
            !db.Set<MemberActivation>().Any(a => a.AuthorizationId == input.AuthorizationId))
            .Select(s => new { s.Id, s.Slug }).SingleOrDefaultAsync(ct);
        if (space is null) return false;
        // Parse already checked the exact origin. Match SpaceSlugService's raw
        // ID precedence without using its positive cache in an authority read.
        var shared = new Uri(input.Resource).GetLeftPart(UriPartial.Authority) + "/mcp";
        if (input.Resource == shared) return true;
        if (!input.Resource.StartsWith(shared + "/", StringComparison.Ordinal)) return false;
        var segment = input.Resource[(shared.Length + 1)..];
        return segment.Length == 32 && segment.All(char.IsAsciiHexDigit)
            ? segment == space.Id : segment.Length > 0 && segment.ToLowerInvariant() == space.Slug;
    }
}
