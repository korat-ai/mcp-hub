using System.Security.Claims;
using System.Text.Json;
using Korat.Cloud.Web.Oauth;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    internal const string MemberKindClaim = "korat:kind";
    internal const string MemberKind = "member";
    internal const string MemberActivationClaim = "korat:activation";

    private static string[] MemberScopes(MemberServiceRequest request) => request.OfflineAccess
        ? [KoratOAuthConstants.McpScope, Scopes.OfflineAccess] : [KoratOAuthConstants.McpScope];

    private static string MemberProperties(Guid activationId) =>
        JsonSerializer.Serialize(new Dictionary<string, string>
        {
            [MemberKindClaim] = MemberKind, [MemberActivationClaim] = activationId.ToString("N")
        });

    private static ClaimsPrincipal StageAuthorization(KoratDbContext db, MemberActivation activation,
        MemberServiceRequest request)
    {
        var subject = request.EmployeeId.ToString("N");
        var scopes = MemberScopes(request);

        // Stage the EF store entity directly on the caller's connection. An
        // independently resolved manager could save in another transaction.
        // Set just the pinned shadow FK without loading a client secret. Keep
        // the Space on the principal only: the owner lookup matches it on the
        // authorization, and must never reuse this member authorization.
        var authorization = new OpenIddictEntityFrameworkCoreAuthorization
        {
            Id = activation.AuthorizationId, CreationDate = activation.IssuedAt.UtcDateTime,
            Subject = subject, Status = Statuses.Valid, Type = AuthorizationTypes.Permanent,
            Scopes = JsonSerializer.Serialize(scopes),
            Properties = MemberProperties(activation.Id)
        };
        db.Add(authorization).Property<string>("ApplicationId").CurrentValue = request.ApplicationId;

        var identity = new ClaimsIdentity(TokenValidationParameters.DefaultAuthenticationType, Claims.Name, Claims.Role);
        identity.SetClaim(Claims.Subject, subject);
        identity.SetClaim(KoratOAuthConstants.SpaceClaim, request.SpaceId);
        identity.SetClaim(KoratOAuthConstants.ClientClaim, request.ClientId);
        identity.SetClaim(MemberKindClaim, MemberKind);
        identity.SetClaim(MemberActivationClaim, activation.Id.ToString("N"));
        identity.SetScopes(scopes);
        identity.SetResources(request.Resource);
        identity.SetAuthorizationId(activation.AuthorizationId);
        identity.SetDestinations(static _ => [Destinations.AccessToken]);
        return new ClaimsPrincipal(identity);
    }

    // Read back the actual rows after the caller's save. A tracked entity
    // survives, for example, a database rollback to a savepoint or a bulk
    // update of the authorization. Neither is evidence of durable linkage.
    private static async Task<MemberServiceRequest> RequireSavedActivationAsync(KoratDbContext db,
        MemberActivation activation, MemberServiceRequest request, MemberConsentDecision decision, Grant grant,
        CancellationToken ct)
    {
        var properties = MemberProperties(activation.Id);
        var scopes = JsonSerializer.Serialize(MemberScopes(request));
        var subject = request.EmployeeId.ToString("N");
        var owner = request.OwnerId.ToString("N");
        var saved = from a in db.Set<MemberActivation>()
                    join r in db.Set<MemberServiceRequest>() on a.RequestId equals r.Id
                    join d in db.Set<MemberConsentDecision>() on a.ConsentRevision equals d.Revision
                    join g in db.Grants on a.GrantId equals g.Id
                    join auth in db.Set<OpenIddictEntityFrameworkCoreAuthorization>() on a.AuthorizationId equals auth.Id
                    where a.Id == activation.Id && a.RevokedAt == null && a.ApprovedVersion == request.Version &&
                        r.Version == a.ApprovedVersion &&
                        a.AccountId == request.EmployeeId && a.AssignmentId == request.AssignmentId &&
                        a.MemberGeneration == request.MemberGeneration && a.ExpiresAt == activation.ExpiresAt &&
                        a.PathExpiresAt == activation.PathExpiresAt && a.IssuedAt == activation.IssuedAt &&
                        d.Approved && d.Revision == decision.Revision && d.AttemptId == decision.AttemptId &&
                        d.AccountId == request.EmployeeId && d.LoginId == request.EmployeeLoginId &&
                        d.ApplicationId == request.ApplicationId && d.ApplicationVersion == request.ApplicationVersion &&
                        d.AssignmentId == request.AssignmentId && d.MemberGeneration == request.MemberGeneration &&
                        d.OrganizationId == request.OrganizationId && d.SpaceId == request.SpaceId &&
                        d.BindingId == request.BindingId && d.PublicationId == request.PublicationId &&
                        d.CandidateId == request.CandidateId && d.Fingerprint == decision.Fingerprint &&
                        d.RequestDigest == decision.RequestDigest && d.DecidedAt == activation.IssuedAt &&
                        d.ExpiresAt == decision.ExpiresAt &&
                        g.Id == grant.Id.Value && g.MemberActivationId == activation.Id && g.RevokedAt == null &&
                        g.Status == GrantStatus.Active && g.ConsumerId == grant.ConsumerId.Value &&
                        g.SpaceId == request.SpaceId && g.McpServerId == request.ServerId &&
                        g.ApprovedDefinitionDigest == request.DefinitionDigest && g.ApprovedByUserId == owner &&
                        g.ApprovedAt == request.DecidedAt &&
                        auth.Id == activation.AuthorizationId && auth.Subject == subject &&
                        EF.Property<string>(auth, "ApplicationId") == request.ApplicationId &&
                        auth.Type == AuthorizationTypes.Permanent && auth.Status == Statuses.Valid &&
                        auth.Properties == properties && auth.Scopes == scopes
                    select r;
        return await saved.AsNoTracking().SingleOrDefaultAsync(ct) ?? throw new SharingRejected(SharingFailure.Conflict);
    }
}
