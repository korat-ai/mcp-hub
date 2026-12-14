using System.Text.Json;
using Korat.Cloud.Web.Spaces;
using Korat.Domain.Auth;
using Korat.Persistence;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using static Korat.Cloud.Web.Oauth.KoratAuthorizeEndpoints;

namespace Korat.Cloud.Web.Oauth;

internal sealed partial class MemberConsentWorkflow
{
    private const string Activate = "member_activate";
    private const string ActivationKey = "korat_activation";

    private sealed record ActivationOption(Guid AttemptId, Guid PublicationId, string Fingerprint,
        Guid RequestId, Guid ApprovedVersion);
    private sealed record ActivationOptions(HashSet<Guid> Consumed, HashSet<Guid> Ready);

    private readonly IDataProtector activationAttempts =
        protection.CreateProtector("Korat.MemberConsent.ActivationAttempt.v1");
    private readonly IDataProtector activationOptions =
        protection.CreateProtector("Korat.MemberConsent.ActivationOption.v1");

    // OpenIddict has already validated the request. Limit this flow further to
    // an explicit registered return address and a single code in the query.
    internal static bool CanActivate(OpenIddictRequest? request)
    {
        if (request is not { ResponseType: "code", ResponseMode: null or "query",
                CodeChallengeMethod: "S256", CodeChallenge: { Length: 43 } challenge } ||
            string.IsNullOrWhiteSpace(request.State) || string.IsNullOrWhiteSpace(request.RedirectUri))
            return false;

        return CanonicalChallenge(challenge);
    }

    internal static bool CanonicalChallenge(string challenge)
    {
        try
        {
            var hash = WebEncoders.Base64UrlDecode(challenge);
            return hash.Length == 32 && WebEncoders.Base64UrlEncode(hash) == challenge;
        }
        catch (FormatException) { return false; }
    }

    internal static MemberRequestProof? ProofFor(OpenIddictRequest? request, Guid account, string applicationId) =>
        request is { CodeChallengeMethod: "S256", CodeChallenge: { Length: > 0 } challenge } &&
            !string.IsNullOrWhiteSpace(request.State)
            ? new(Digest(new { account, applicationId, state = request.State }),
                ChallengeDigest(account, applicationId, challenge))
            : null;

    internal static string ChallengeDigest(Guid account, string applicationId, string challenge) =>
        Digest(new { account, applicationId, challenge });

    // These reads only decide which buttons to render. Recheck consumption,
    // registration and authority under the write transaction even on a fresh GET.
    private async Task<ActivationOptions?> ActivationOptionsAsync(HttpContext ctx, MemberConsentOptions available,
        UserId user, Registration registration, string digest, CancellationToken ct)
    {
        var request = ctx.GetOpenIddictServerRequest();
        if (ctx.RequestServices.GetService<MemberAuthorizationIssuer>() is null || !CanActivate(request) ||
            ProofFor(request, user.Value, registration.Id) is not { } proof) return null;
        var approvals = available.Matches.Values.Where(m => m.Approved).Select(m => m.Id).ToArray();
        if (approvals.Length == 0) return new([], []);
        await using var db = await factory.CreateDbContextAsync(ct);
        var consumed = await db.Set<MemberActivation>().Where(a => approvals.Contains(a.RequestId))
            .Select(a => a.RequestId).ToHashSetAsync(ct);
        if (await proof.SpentAsync(db, ct) ||
            await db.Set<MemberConsentDecision>().AnyAsync(d => d.AccountId == user.Value &&
                d.ApplicationId == registration.Id && d.RequestDigest == digest, ct))
            return new(consumed, []);

        // An older request with no evidence of the original state and
        // challenge can still be withdrawn. Never upgrade it in place.
        var ready = await (from row in db.Set<MemberServiceRequest>()
                           join receipt in db.Set<MemberConsentDecision>() on row.ConsentRevision equals receipt.Revision
                           join original in db.Set<MemberConsentProof>() on receipt.AttemptId equals original.AttemptId
                           where approvals.Contains(row.Id) && row.EmployeeId == user.Value
                           select row.Id).ToHashSetAsync(ct);
        return new(consumed, ready);
    }

    private ExistingMemberRequest ExistingRequest(ActivationOptions? offer, MemberRequestMatch match,
        RecipientPublication resource, Attempt attempt)
    {
        var consumed = offer?.Consumed.Contains(match.Id) == true;
        var key = match.Approved && !consumed && offer?.Ready.Contains(match.Id) == true
            ? activationOptions.Protect(JsonSerializer.Serialize(new ActivationOption(
                attempt.Id, resource.Listing.Id, OrganizationPublications.ConsentFingerprint(resource),
                match.Id, match.Version)))
            : null;
        return new(match.Approved, match.ExpiresAt, key, consumed);
    }

    private IResult ConfirmActivation(HttpContext ctx, IFormCollection form, SharingActor caller,
        ConsentRequestContext consent, Registration registration, string digest, Attempt attempt)
    {
        if (ctx.RequestServices.GetService<MemberAuthorizationIssuer>() is not { } issuer ||
            !CanActivate(ctx.GetOpenIddictServerRequest()) ||
            ServiceIntent(consent, form["redirect_uri"]) is not { } intent ||
            Read<ActivationOption>(activationOptions, form[ActivationKey][0]) is not { } selected ||
            selected.AttemptId != attempt.Id)
            return Unavailable(ctx);

        var decision = new MemberConsentCommand(attempt.Id, attempt.ExpiresAt, registration.Id, consent.ClientId,
            digest, registration.Version, selected.PublicationId, selected.Fingerprint, intent,
            ProofFor(ctx.GetOpenIddictServerRequest(), caller.Identity.User.Value, registration.Id));
        return issuer.Issue(caller, new MemberActivationCommand(selected.RequestId, selected.ApprovedVersion, decision));
    }
}
