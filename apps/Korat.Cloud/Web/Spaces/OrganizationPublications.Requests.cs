using System.Data;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Oauth;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using static Korat.Persistence.SharingFailure;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    // The shared resource and the exact redirect come from the validated OAuth
    // request. Reject fixed-Space addresses, credential-bearing URLs and malformed digests.
    private static bool ValidIntent(MemberRequestIntent intent) =>
        intent.Resource is { Length: > 0 and <= 512 } && !intent.Resource.Any(char.IsControl) &&
        Uri.TryCreate(intent.Resource, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" &&
        uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "" && uri.AbsolutePath == "/mcp" &&
        intent.Resource.EndsWith("/mcp", StringComparison.Ordinal) &&
        intent.RedirectDigest is { Length: 64 } && intent.RedirectDigest.All(char.IsAsciiHexDigitUpper);

    // Project only registration data needed for review. The DCR marker is
    // authoritative even for a client ID without the conventional prefix.
    private sealed record RequestRegistration(string Id, string ClientId, string ConcurrencyToken,
        string? DisplayName, string RedirectUris)
    {
        public bool Matches(MemberServiceRequest request, out int? callbackNumber) =>
            Matches(request.ApplicationId, request.ClientId, request.ApplicationVersion, request.RedirectDigest,
                out callbackNumber);

        public bool Matches(MemberRequestLookup lookup) =>
            Matches(lookup.ApplicationId, lookup.ClientId, lookup.ApplicationVersion, lookup.Intent.RedirectDigest, out _);

        private bool Matches(string id, string clientId, string version, string redirectDigest, out int? callbackNumber)
        {
            callbackNumber = null;
            return Id == id && ClientId == clientId && ConcurrencyToken == version &&
                MemberRequestCallback.TryMatch(RedirectUris, redirectDigest, out callbackNumber);
        }

        public override string ToString() => nameof(RequestRegistration);
    }

    private static Task<Dictionary<string, RequestRegistration>> RegistrationsAsync(
        KoratDbContext db, string[] ids, CancellationToken ct) =>
        db.Database.SqlQuery<RequestRegistration>($"""
            SELECT "Id", "ClientId", "ConcurrencyToken", "DisplayName", "RedirectUris"
            FROM "OpenIddictApplications"
            WHERE "Id" = ANY({ids}) AND "ClientType" = 'public'
              AND "ClientId" IS NOT NULL AND "ConcurrencyToken" IS NOT NULL AND "RedirectUris" IS NOT NULL
              AND ("Properties" IS NULL OR (jsonb_typeof("Properties"::jsonb) = 'object'
                  AND NOT jsonb_exists("Properties"::jsonb, {KoratOAuthConstants.DcrMarkerProperty})))
            """).ToDictionaryAsync(a => a.Id, ct);

    private sealed record RequestCandidates(RequestRegistration Registration, ILookup<Guid, MemberServiceRequest> Requests,
        Dictionary<Guid, DateTimeOffset> Access);

    // The end of each confirmed access which is not yet revoked. This reads dates
    // only. Every use of the access still checks the complete live binding.
    private static async Task<Dictionary<Guid, DateTimeOffset>> AccessDeadlinesAsync(
        KoratDbContext db, Guid[] requestIds, CancellationToken ct)
    {
        if (requestIds.Length == 0) return [];
        var rows = await db.Set<MemberActivation>().AsNoTracking()
            .Where(a => requestIds.Contains(a.RequestId) && a.RevokedAt == null)
            .Select(a => new { a.RequestId, a.ExpiresAt, a.PathExpiresAt }).ToListAsync(ct);
        return rows.ToDictionary(a => a.RequestId, a => a.ExpiresAt < a.PathExpiresAt ? a.ExpiresAt : a.PathExpiresAt);
    }

    // An unanswered request or unused approval ends after 24 hours. Once the
    // employee has confirmed it, the same record lasts as long as the access.
    private static DateTimeOffset HeldUntil(MemberServiceRequest request, DateTimeOffset? access) =>
        access is { } until && until > request.ExpiresAt ? until : request.ExpiresAt;

    private static DateTimeOffset HeldUntil(MemberServiceRequest request, Dictionary<Guid, DateTimeOffset> access) =>
        HeldUntil(request, access.TryGetValue(request.Id, out var until) ? until : null);

    private static async Task<RequestCandidates> ReadRequestCandidatesAsync(KoratDbContext db, SharingActor caller,
        MemberRequestLookup lookup, Guid[] publicationIds, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(lookup.ApplicationId) || string.IsNullOrWhiteSpace(lookup.ClientId) ||
            string.IsNullOrWhiteSpace(lookup.ApplicationVersion) || !ValidIntent(lookup.Intent))
            throw new SharingRejected(Invalid);

        var applications = await RegistrationsAsync(db, [lookup.ApplicationId], ct);
        if (!applications.TryGetValue(lookup.ApplicationId, out var registration) || !registration.Matches(lookup))
            throw new SharingRejected(Unavailable);

        var account = caller.Identity.User.Value;
        var intent = lookup.Intent;
        // The live index bounds this to one row per publication and intent.
        // Evaluate expiry only after the query returns. A clock correction
        // during a wait must not make an active request disappear.
        var requests = await db.Set<MemberServiceRequest>().AsNoTracking().Where(r =>
            r.EmployeeId == account && r.EmployeeLoginId == caller.LoginId && publicationIds.Contains(r.PublicationId) &&
            r.ApplicationId == lookup.ApplicationId && r.ClientId == lookup.ClientId &&
            r.ApplicationVersion == lookup.ApplicationVersion && r.Resource == intent.Resource &&
            r.RedirectDigest == intent.RedirectDigest && r.OfflineAccess == intent.OfflineAccess &&
            r.RegistrationInvalidatedAt == null &&
            (r.Status == "pending" || r.Status == "approved")).ToListAsync(ct);
        var access = await AccessDeadlinesAsync(db,
            [.. requests.Where(r => r.Status == "approved").Select(r => r.Id)], ct);
        return new(registration, requests.ToLookup(r => r.PublicationId), access);
    }

    // The caller resolves the current recipient and authority before comparing
    // these snapshots. A match describes the existing request and conveys no rights.
    private static MemberRequestMatch? MatchRequest(MemberServiceRequest request, RequestRegistration registration,
        MemberRequestIntent intent, PublicationAuthority authority, RecipientPublication recipient, DateTimeOffset now,
        DateTimeOffset? access = null)
    {
        var until = HeldUntil(request, access);
        if (request.Id == Guid.Empty || request.ConsentRevision == Guid.Empty || request.Version == Guid.Empty ||
            request.RegistrationInvalidatedAt != null || request.WithdrawnAt != null ||
            request.Resource != intent.Resource || request.RedirectDigest != intent.RedirectDigest ||
            request.OfflineAccess != intent.OfflineAccess || !registration.Matches(request, out _) ||
            !MatchesPublication(request, authority, recipient) || request.SubmittedAt > now ||
            until <= now || request.ExpiresAt - request.SubmittedAt != TimeSpan.FromHours(24))
            return null;

        return request.Status switch
        {
            "pending" when request.DecidedAt == null && request.DecidedBy == null && request.ReviewedVersion == null =>
                new(request.Id, request.Version, false, until),
            "approved" when request.DecidedBy == authority.Owner.AccountId &&
                request.DecidedAt is { } decidedAt && decidedAt >= request.SubmittedAt && decidedAt <= now &&
                request.ReviewedVersion is { } reviewed && reviewed != Guid.Empty && reviewed != request.Version =>
                new(request.Id, request.Version, true, until),
            _ => null
        };
    }

    private static async Task<RequestRegistration> RequireRegistrationAsync(KoratDbContext db, MemberServiceRequest request, CancellationToken ct)
    {
        var current = await RegistrationsAsync(db, [request.ApplicationId], ct);
        if (!current.TryGetValue(request.ApplicationId, out var registration) || !registration.Matches(request, out _))
            throw new SharingRejected(Unavailable);
        return registration;
    }

    private static async Task<MemberServiceRequest> StageRequestAsync(KoratDbContext db, ITransactionalAuditLog chain,
        List<Action> mirrors, SharingActor caller, MemberConsentDecision decision, string clientId,
        MemberRequestIntent intent, PublicationAuthority authority, RecipientPublication selected, CancellationToken ct)
    {
        var row = authority.Publication;
        if (authority.Owner.AccountId == authority.Recipient.AccountId || !authority.Recipient.Matches(caller))
            throw new SharingRejected(Unavailable);
        var request = new MemberServiceRequest
        {
            ConsentRevision = decision.Revision, SubmittedAt = decision.DecidedAt, ExpiresAt = decision.DecidedAt.AddHours(24),
            EmployeeId = row.RecipientId, EmployeeLoginId = selected.LoginId, MemberGeneration = row.RecipientGeneration,
            OrganizationId = selected.Review.Service.Organization.Value, SpaceId = selected.Review.Service.Space.Value,
            BindingId = row.BindingId, AssignmentId = row.RecipientAssignmentId,
            OwnerId = authority.Owner.AccountId, OwnerLoginId = authority.Owner.LoginId,
            OwnerGeneration = authority.Owner.Session.Generation, AdministrationEpoch = authority.AdministrationEpoch,
            ApplicationId = decision.ApplicationId, ClientId = clientId, ApplicationVersion = decision.ApplicationVersion,
            Resource = intent.Resource, RedirectDigest = intent.RedirectDigest, OfflineAccess = intent.OfflineAccess,
            PublicationId = row.Id, CandidateId = selected.Review.Revision,
            ServerId = row.ServerId, SourceRevision = row.SourceRevision, DefinitionDigest = row.DefinitionDigest,
            ExecutionBinding = row.ExecutionBinding, Mode = row.Mode,
            PublisherId = row.PublisherId, PublisherLoginId = authority.Publisher.LoginId,
            PublisherAssignmentId = row.PublisherAssignmentId, PublisherPermissionId = row.PublisherPermissionId,
            PublisherGeneration = row.PublisherGeneration,
            ReviewerId = row.ReviewerId, ReviewerLoginId = authority.Reviewer.LoginId,
            ReviewerAssignmentId = row.ReviewerAssignmentId, ReviewerPermissionId = row.ReviewerPermissionId,
            ReviewerGeneration = row.ReviewerGeneration
        };
        await RequireRegistrationAsync(db, request, ct);

        // Backed by the filtered unique index. Expiry is checked at submission,
        // not on a timer. Flush the old row before inserting its replacement.
        var previous = await db.Set<MemberServiceRequest>().SingleOrDefaultAsync(r =>
            r.PublicationId == request.PublicationId && r.ClientId == clientId && r.Resource == intent.Resource &&
            r.RedirectDigest == intent.RedirectDigest && r.OfflineAccess == intent.OfflineAccess &&
            r.RegistrationInvalidatedAt == null && (r.Status == "pending" || r.Status == "approved"), ct);
        if (previous != null)
        {
            // A later request from the same app must not end access that is still in use.
            var access = await AccessDeadlinesAsync(db, [previous.Id], ct);
            if (HeldUntil(previous, access) > request.SubmittedAt) throw new SharingRejected(Conflict);
            await RetireForRequestAsync(db, chain, previous, mirrors, caller, request.SubmittedAt, "expired", ct);
            previous.Status = "expired";
            previous.Version = Guid.NewGuid();
            mirrors.Add(await StageRequestAuditAsync(db, chain, previous, caller, "expire", ct));
            await db.SaveChangesAsync(ct);
        }
        db.Add(request);
        mirrors.Add(await StageRequestAuditAsync(db, chain, request, caller, "submit", ct));
        return request;
    }

    private static Task<Action> StageRequestAuditAsync(KoratDbContext db, ITransactionalAuditLog chain,
        MemberServiceRequest request, SharingActor caller, string action, CancellationToken ct, bool restricted = false) =>
        chain.StageAsync(db, new AuditEvent(
            Action: AuditActions.MemberServiceRequest, TargetType: "member_service_request",
            TargetId: request.Id.ToString("N"), ActorType: AuditActorTypes.User,
            ActorId: caller.Identity.User.ToString(), AuthKind: "sso", SpaceId: request.SpaceId,
            Outcome: action == "deny" ? AuditOutcomes.Denied : AuditOutcomes.Success,
            DetailsJson: restricted
                ? AuditDetails.Json(new { action, publicationId = request.PublicationId, candidateId = request.CandidateId,
                    actionEnrollment = "restricted" })
                : AuditDetails.Json(new { action, publicationId = request.PublicationId, candidateId = request.CandidateId })), ct);

    private static bool MatchesPublication(MemberServiceRequest request, PublicationAuthority authority,
        RecipientPublication selected)
    {
        var row = authority.Publication;
        return request.OwnerId != request.EmployeeId &&
            request.EmployeeId == row.RecipientId && request.EmployeeLoginId == selected.LoginId &&
            request.MemberGeneration == row.RecipientGeneration && request.AssignmentId == row.RecipientAssignmentId &&
            request.BindingId == row.BindingId && request.OrganizationId == selected.Review.Service.Organization.Value &&
            request.SpaceId == selected.Review.Service.Space.Value && request.OwnerId == authority.Owner.AccountId &&
            request.OwnerLoginId == authority.Owner.LoginId && request.OwnerGeneration == authority.Owner.Session.Generation &&
            request.AdministrationEpoch == authority.AdministrationEpoch && request.PublicationId == row.Id &&
            request.CandidateId == selected.Review.Revision && request.ServerId == row.ServerId &&
            request.SourceRevision == row.SourceRevision && request.DefinitionDigest == row.DefinitionDigest &&
            request.ExecutionBinding == row.ExecutionBinding && request.Mode == row.Mode &&
            request.PublisherId == row.PublisherId && request.PublisherLoginId == authority.Publisher.LoginId &&
            request.PublisherAssignmentId == row.PublisherAssignmentId && request.PublisherPermissionId == row.PublisherPermissionId &&
            request.PublisherGeneration == row.PublisherGeneration &&
            request.ReviewerId == row.ReviewerId && request.ReviewerLoginId == authority.Reviewer.LoginId &&
            request.ReviewerAssignmentId == row.ReviewerAssignmentId && request.ReviewerPermissionId == row.ReviewerPermissionId &&
            request.ReviewerGeneration == row.ReviewerGeneration;
    }

    private static bool CanRevokeApproval(SharingActor caller, MemberServiceRequest request,
        RequestRegistration registration, PublicationAuthority authority, RecipientPublication selected, DateTimeOffset now,
        DateTimeOffset? access)
    {
        if (request.Status != "approved" || !authority.Owner.Matches(caller) || !authority.IsCurrent(now)) return false;
        var intent = new MemberRequestIntent(request.Resource, request.RedirectDigest, request.OfflineAccess);
        return ValidIntent(intent) && MatchRequest(request, registration, intent, authority, selected, now, access) is { Approved: true };
    }

    internal async Task<MemberRequestSnapshot> LoadRequestAsync(Guid requestId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Set<MemberServiceRequest>().AsNoTracking().Where(r => r.Id == requestId)
            .Select(r => new MemberRequestSnapshot(r.Version, r.ReviewedVersion, r.Status)).SingleOrDefaultAsync(ct)
            ?? MemberRequestSnapshot.Missing;
    }

    internal Task<MemberRequestSnapshot?> ApplyRequestAsync(SharingActor caller, Guid id, Guid version, string action,
        MemberRequestSnapshot expected, (string TraceId, string SourceIp) origin, CancellationToken ct) =>
        DecideRequestCoreAsync(caller, id, version, action, restricted: false, ct, expected, origin);

    internal Task DecideRequestAsync(SharingActor caller, Guid id, Guid version, string action, CancellationToken ct) =>
        DecideRequestCoreAsync(caller, id, version, action, restricted: false, ct);

    // Internal until every serving and rollback path enforces this restriction.
    // No public action string, client field or deployment switch selects it.
    internal Task ApproveRestrictedRequestAsync(SharingActor caller, Guid id, Guid version, CancellationToken ct) =>
        DecideRequestCoreAsync(caller, id, version, "approve", restricted: true, ct);

    private async Task<MemberRequestSnapshot?> DecideRequestCoreAsync(SharingActor caller, Guid id, Guid version,
        string action, bool restricted, CancellationToken ct, MemberRequestSnapshot? expected = null,
        (string TraceId, string SourceIp)? origin = null)
    {
        if (id == Guid.Empty || version == Guid.Empty || action is not ("approve" or "deny" or "withdraw" or "revoke"))
            throw new SharingRejected(Invalid);
        if (audit is not ITransactionalAuditLog chain)
            throw new InvalidOperationException("Member service requests require transactional audit.");
        if (origin is { } source) chain = new MemberRequestAudit(chain, source);
        MemberRequestSnapshot committed;
        var employee = action == "withdraw";
        var account = caller.Identity.User.Value;
        List<Action> mirrors = [];
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                mirrors.Clear();
                await using var db = await factory.CreateDbContextAsync(ct);
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                await sharing.ValidatePublicationCallerAsync(db, caller, true, ct);
                var request = await db.Set<MemberServiceRequest>().SingleOrDefaultAsync(r =>
                    r.Id == id && r.RegistrationInvalidatedAt == null && (employee
                        ? r.EmployeeId == account && r.EmployeeLoginId == caller.LoginId
                        : r.OwnerId == account && r.OwnerLoginId == caller.LoginId), ct)
                    ?? throw new SharingRejected(Unavailable);

                await PinRegistrationAsync(db, request.ApplicationId, request.ClientId, request.ApplicationVersion, ct);
                var registration = await RequireRegistrationAsync(db, request, ct);
                var authority = await PinPublicationAsync(db, caller, request.PublicationId, request.EmployeeId, ct);
                var selected = employee ? await authority.ForRecipientAsync(caller, ct)
                    : await authority.ForOwnerReviewAsync(caller, ct);
                if (selected is null || request.RegistrationInvalidatedAt != null ||
                    !MatchesPublication(request, authority, selected))
                    throw new SharingRejected(Unavailable);

                // Match activation's lock order. A concurrent writer touches the
                // request row even when it preserves the withdrawal version.
                await db.Database.ExecuteSqlAsync($"""
                    SELECT "Id" FROM "MemberServiceRequests" WHERE "Id" = {request.Id} FOR UPDATE
                    """, ct);
                var current = MemberRequestSnapshot.From(request);
                if (expected != null && expected != current) return null;
                if (!(expected ?? current).Allows(action, version)) throw new SharingRejected(Conflict);

                var now = clock.GetUtcNow();
                // Confirmed access can be withdrawn or revoked on any later day.
                // The deadline still refuses a late decision or an unused approval.
                var access = action is "withdraw" or "revoke" && request.Status == "approved"
                    ? await AccessDeadlinesAsync(db, [request.Id], ct) : [];
                var until = HeldUntil(request, access);
                if (now < request.SubmittedAt || now >= until) throw new SharingRejected(Conflict);
                if (action == "revoke")
                {
                    // The owner must have seen this approval. A pending version is
                    // valid only for the employee's own withdrawal racing approval.
                    if (!CanRevokeApproval(caller, request, registration, authority, selected, now, until))
                        throw new SharingRejected(Conflict);
                    await RetireOwnerApprovalAsync(db, chain, request, mirrors, caller, now, ct);
                    request.Status = "withdrawn";
                    request.WithdrawnAt = now;
                }
                else if (employee)
                {
                    if (request.DecidedAt > now) throw new SharingRejected(Conflict);
                    await RetireForRequestAsync(db, chain, request, mirrors, caller, now, "withdrawn", ct);
                    request.Status = "withdrawn";
                    request.WithdrawnAt = now;
                }
                else
                {
                    if (restricted)
                    {
                        if (action != "approve" || !authority.Owner.Matches(caller)) throw new SharingRejected(Unavailable);
                        await RestrictPendingRequestAsync(db, request, ct);
                    }
                    request.ReviewedVersion = version;
                    request.DecidedBy = account;
                    request.DecidedAt = now;
                    request.Status = action == "approve" ? "approved" : "denied";
                }
                request.Version = Guid.NewGuid();
                mirrors.Add(await StageRequestAuditAsync(db, chain, request, caller, action, ct, restricted));
                await db.SaveChangesAsync(ct);
                await sharing.ValidatePublicationCallerAsync(db, caller, false, ct);
                if (caller.ProofExpiresAt <= clock.GetUtcNow()) throw new SharingRejected(Unauthenticated);
                if (!authority.IsCurrent() || until <= clock.GetUtcNow())
                    throw new SharingRejected(Conflict);
                await tx.CommitAsync(ct);
                committed = MemberRequestSnapshot.From(request);
                break;
            }
            catch (Exception ex) when (ex is DbUpdateConcurrencyException || ex.GetBaseException() is PostgresException
                { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected })
            {
                if (attempt >= 3) throw new SharingRejected(Busy);
                await Task.Delay(Random.Shared.Next(5, 30) * (attempt + 1), ct);
            }
        }
        foreach (var mirror in mirrors) mirror();
        return committed;
    }
}
