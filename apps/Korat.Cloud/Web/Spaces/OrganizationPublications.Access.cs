using System.Security.Claims;
using System.Text.RegularExpressions;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore.Models;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    // Call only after access-token validation. The returned binding describes the
    // original approval, including OfflineAccess. It never authorizes a refresh.
    internal async Task<LiveMemberBinding?> ResolveMemberAccessAsync(ClaimsPrincipal validated, Uri trustedIssuer,
        string requestedResource, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var access = MemberAccessEvidence.Parse(validated, trustedIssuer, requestedResource);
        return access is null ? null : (await ResolveServiceAsync(null, access, ct))?.Binding;
    }

    private static async Task<MemberBindingKey?> ReadAccessKeyAsync(KoratDbContext db, MemberAccessEvidence access,
        DateTimeOffset started, CancellationToken ct)
    {
        if (access.IssuedAt > started || started >= access.ExpiresAt) return null;

        // Validation restores the authorization ID from the token entry. Also
        // require the independent activation marker. The request supplies both
        // unknown IDs, which ReadBindingAsync checks against the authorization,
        // registration, publication and grant in this same snapshot.
        // OpenIddict 7.5 stores a standard Base64 SHA-256 digest. For 32 bytes
        // the last sextet has two zero bits and one '=' follows. Check the shape
        // in SQL only. Provider whitespace tests differ from .NET for Unicode.
        const string referenceDigest = "^[A-Za-z0-9+/]{42}[AEIMQUYcgkosw048]=$";
        var subject = access.AccountId.ToString("N");
        var query = from token in db.Set<OpenIddictEntityFrameworkCoreToken>()
                    join a in db.Set<MemberActivation>() on EF.Property<string>(token, "AuthorizationId") equals a.AuthorizationId
                    join r in db.Set<MemberServiceRequest>() on a.RequestId equals r.Id
                    where token.Id == access.TokenId && token.Subject == subject &&
                        token.Type == TokenTypeIdentifiers.AccessToken && token.Status == Statuses.Valid &&
                        token.CreationDate == access.IssuedAt.UtcDateTime &&
                        token.ExpirationDate == access.ExpiresAt.UtcDateTime &&
                        token.RedemptionDate == null && token.ReferenceId != null &&
                        Regex.IsMatch(EF.Functions.Collate(token.ReferenceId, "C"), referenceDigest) &&
                        EF.Property<string>(token, "ApplicationId") == r.ApplicationId &&
                        a.Id == access.ActivationId && a.AuthorizationId == access.AuthorizationId &&
                        a.AccountId == access.AccountId && r.EmployeeId == a.AccountId &&
                        r.SpaceId == access.SpaceId &&
                        r.Resource == access.Resource && (!access.OfflineAccess || r.OfflineAccess)
                    select new { r.ApplicationId, r.ServerId, r.ClientId, a.IssuedAt };
        var row = await query.AsNoTracking().SingleOrDefaultAsync(ct);
        // Compare the opaque client ID before using it as a database parameter.
        // OpenIddict issues at whole seconds. Only the activation can have finer precision.
        if (row is null || row.ClientId != access.ClientId ||
            string.IsNullOrWhiteSpace(row.ApplicationId) || string.IsNullOrWhiteSpace(row.ServerId) ||
            access.IssuedAt.ToUnixTimeSeconds() < row.IssuedAt.ToUnixTimeSeconds())
            return null;

        return new(access.ActivationId, access.AuthorizationId, access.AccountId,
            row.ApplicationId, access.ClientId, access.SpaceId, row.ServerId);
    }
}
