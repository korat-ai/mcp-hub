using System.Data;
using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OpenIddict.EntityFrameworkCore.Models;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Korat.Cloud.Web.Spaces;

// Server-side expectations narrow the lookup. They do not authenticate a caller.
internal sealed record MemberBindingKey(Guid ActivationId, string AuthorizationId, Guid AccountId,
    string ApplicationId, string ClientId, string SpaceId, string ServerId)
{
    public override string ToString() => nameof(MemberBindingKey);
}

// Safe to compare across fresh reads. Include the exact assignment and
// activation, which are absent from the delivery approval alone.
internal sealed record LiveMemberBinding(MemberBindingKey Key, Guid ActivationVersion,
    string ApplicationVersion, string Resource, string RedirectDigest, bool OfflineAccess, Guid BindingId,
    Guid PublicationId, Guid SourceRevision, Guid ExecutionBinding, string Mode, DeliveryApproval Approval,
    AssignmentPath Path, DateTimeOffset ExpiresAt)
{
    public override string ToString() => nameof(LiveMemberBinding);
}

internal sealed record MemberServiceSnapshot(LiveMemberBinding Binding, MemberServiceTarget Target,
    DateTimeOffset CheckedAt, DateTimeOffset DirectoryUntil)
{
    public override string ToString() => nameof(MemberServiceSnapshot);
}

internal sealed partial class OrganizationPublications
{
    internal async Task<LiveMemberBinding?> ResolveLiveBindingAsync(MemberBindingKey expected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (expected is null || expected.ActivationId == Guid.Empty || expected.AccountId == Guid.Empty ||
            string.IsNullOrWhiteSpace(expected.AuthorizationId) || string.IsNullOrWhiteSpace(expected.ApplicationId) ||
            string.IsNullOrWhiteSpace(expected.ClientId) || string.IsNullOrWhiteSpace(expected.SpaceId) ||
            string.IsNullOrWhiteSpace(expected.ServerId)) return null;

        return (await ResolveServiceAsync(expected, null, ct))?.Binding;
    }

    internal async Task<MemberServiceSnapshot?> ResolveServiceAsync(MemberBindingKey? expected, MemberAccessEvidence? access,
        CancellationToken ct)
    {
        // Only validated access evidence or a server pin may select the active grant.
        if ((expected is null) == (access is null)) return null;
        var started = clock.GetUtcNow();
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
            if (access is not null)
                expected = await ReadAccessKeyAsync(db, access, started, ct);
            if (expected is null) return null;
            var current = await ReadBindingAsync(db, expected, started, ct);
            if (current is null) return null;
            await tx.CommitAsync(ct);

            // A clock boundary can pass even during the last round trip.
            // Revocations committed after this snapshot require a new read.
            ct.ThrowIfCancellationRequested();
            var binding = current.Binding;
            var now = clock.GetUtcNow();
            return now >= current.CheckedAt && now < current.DirectoryUntil &&
                now < binding.ExpiresAt && now < binding.Path.ExpiresAt &&
                (access is null || now < access.ExpiresAt) ? current : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            // Stored directory or registration data cannot be interpreted.
            // Infrastructure errors and cancellation still reach the caller.
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    private async Task<MemberServiceSnapshot?> ReadBindingAsync(
        KoratDbContext db, MemberBindingKey expected, DateTimeOffset started, CancellationToken ct) =>
        (await ReadVerifiedMemberAsync(db, expected, started, ct))?.Service;

    // Keep display data out of the binding, session and delivery proofs. The owner
    // projection needs labels from the very same verification as the service.
    private readonly record struct VerifiedMember(MemberServiceSnapshot Service, PublicationParticipant Owner,
        RecipientPublication Recipient, string? ClientName)
    {
        public override string ToString() => nameof(VerifiedMember);
    }

    private async Task<VerifiedMember?> ReadVerifiedMemberAsync(
        KoratDbContext db, MemberBindingKey expected, DateTimeOffset started, CancellationToken ct)
    {
        // Join by the immutable references, never by the first active grant
        // or a subject-wide authorization. Do not select any token payload.
        var query = from a in db.Set<MemberActivation>()
                    join r in db.Set<MemberServiceRequest>() on a.RequestId equals r.Id
                    join original in db.Set<MemberConsentDecision>() on r.ConsentRevision equals original.Revision
                    join fresh in db.Set<MemberConsentDecision>() on a.ConsentRevision equals fresh.Revision
                    join grant in db.Grants on a.GrantId equals grant.Id
                    join auth in db.Set<OpenIddictEntityFrameworkCoreAuthorization>() on a.AuthorizationId equals auth.Id
                    where a.Id == expected.ActivationId && a.AuthorizationId == expected.AuthorizationId &&
                        a.AccountId == expected.AccountId && a.RevokedAt == null &&
                        r.EmployeeId == a.AccountId && r.ApplicationId == expected.ApplicationId &&
                        r.ClientId == expected.ClientId && r.SpaceId == expected.SpaceId && r.ServerId == expected.ServerId &&
                        r.Status == "approved" && r.RegistrationInvalidatedAt == null && r.WithdrawnAt == null &&
                        // The two unique indexes cover one role each. A receipt
                        // cannot be both an original and an activation decision,
                        // even for a retired grant or a different scope set.
                        !db.Set<MemberServiceRequest>().Any(x => x.ConsentRevision == a.ConsentRevision) &&
                        !db.Set<MemberActivation>().Any(x => x.ConsentRevision == r.ConsentRevision) &&
                        // Check the stored spelling before EF's permissive enum conversion.
                        grant.MemberActivationId == a.Id && grant.Status == GrantStatus.Active &&
                        auth.Status == Statuses.Valid &&
                        auth.Type == AuthorizationTypes.Permanent &&
                        EF.Property<string>(auth, "ApplicationId") == r.ApplicationId
                    select new { Activation = a, Request = r, Original = original, Fresh = fresh, Grant = grant,
                        auth.CreationDate, auth.Subject, auth.Properties, auth.Scopes };
        var saved = await query.AsNoTracking().SingleOrDefaultAsync(ct);
        if (saved is null) return null;
        var activation = saved.Activation;
        var request = saved.Request;
        if (pilot != null && !pilot.Includes(request)) return null;
        if (activation.Version == Guid.Empty || activation.ApprovedVersion != request.Version ||
            activation.AssignmentId != request.AssignmentId || activation.MemberGeneration != request.MemberGeneration ||
            activation.RevocationReason != null || activation.InvalidationCompletedAt != null ||
            !activation.LastsAsIssued(request) || activation.IssuedAt > started ||
            activation.IssuedAt < request.DecidedAt || started >= activation.ExpiresAt || started >= activation.PathExpiresAt ||
            saved.CreationDate != activation.IssuedAt.UtcDateTime || saved.Subject != request.EmployeeId.ToString("N") ||
            saved.Properties != MemberProperties(activation.Id) || saved.Scopes != JsonSerializer.Serialize(MemberScopes(request)) ||
            !ValidReceipt(saved.Original, request, request.SubmittedAt) ||
            !ValidReceipt(saved.Fresh, request, activation.IssuedAt) ||
            saved.Original.AttemptId == saved.Fresh.AttemptId || saved.Original.Revision == saved.Fresh.Revision ||
            !saved.Fresh.RequestDigest.All(char.IsAsciiHexDigitUpper) ||
            string.Equals(saved.Original.RequestDigest, saved.Fresh.RequestDigest, StringComparison.OrdinalIgnoreCase))
            return null;

        var intent = new MemberRequestIntent(request.Resource, request.RedirectDigest, request.OfflineAccess);
        if (!ValidIntent(intent) || string.IsNullOrWhiteSpace(request.ApplicationVersion)) return null;
        Dictionary<string, RequestRegistration> registrations;
        try
        {
            registrations = await RegistrationsAsync(db, [request.ApplicationId], ct);
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.InvalidTextRepresentation or
            PostgresErrorCodes.UntranslatableCharacter or PostgresErrorCodes.NumericValueOutOfRange)
        {
            // The registry stores text. PostgreSQL rejects invalid JSON, escapes
            // or numbers outside jsonb's range. Dispose the aborted snapshot.
            ct.ThrowIfCancellationRequested();
            return null;
        }
        if (!registrations.TryGetValue(request.ApplicationId, out var registration)) return null;

        var published = await db.Set<OrganizationPublication>().AsNoTracking().SingleOrDefaultAsync(p =>
            p.Id == request.PublicationId && p.BindingId == request.BindingId && p.ServerId == request.ServerId &&
            p.Approved == true && p.WithdrawnAt == null && p.InvalidatedAt == null, ct);
        // An approval cannot cover a service assigned, published or reviewed
        // after the employee asked for it. Precision ties are normal.
        if (published is not { SubmittedAt: { } submitted, DecidedAt: { } reviewed } ||
            published.AssignedAt > submitted || submitted > reviewed || reviewed > request.SubmittedAt) return null;
        var scope = await sharing.BoundPublicationScopeAsync(db, request, published, ct);
        if (scope is null) return null;
        var sources = await CatalogSourcesAsync(db, scope, [request.ServerId], ct);
        var authority = PublicationAuthority.TryCreate(scope, published, sources.GetValueOrDefault(request.ServerId), clock);
        if (authority is null) return null;
        var recipient = await authority.ForBoundRecipientAsync(request, ct);
        var now = clock.GetUtcNow();
        if (recipient is null || now < started || authority.CurrentUntil(now) is not { } directoryUntil ||
            MatchRequest(request, registration, intent, authority, recipient, now, activation.ExpiresAt) is not { Approved: true })
            return null;

        var service = await EvaluateBindingAsync(expected, request, activation, saved.Grant, authority, recipient,
            now, directoryUntil, ct);
        return service is null ? null : new(service, authority.Owner, recipient, registration.DisplayName);
    }

    // The five-minute receipt deadline limits the submission, not subsequent
    // use. Display labels contribute to the fingerprint and need not stay fixed.
    private static bool ValidReceipt(MemberConsentDecision decision, MemberServiceRequest request, DateTimeOffset at) =>
        decision.Approved && decision.AttemptId != Guid.Empty && decision.Revision != Guid.Empty &&
        decision.DecidedAt == at && decision.ExpiresAt > at && decision.ExpiresAt - at <= TimeSpan.FromMinutes(5) &&
        decision.RequestDigest is { Length: 64 } && decision.RequestDigest.All(char.IsAsciiHexDigit) &&
        decision.Fingerprint is { Length: 64 } && decision.Fingerprint.All(char.IsAsciiHexDigitUpper) &&
        decision.AccountId == request.EmployeeId && decision.LoginId == request.EmployeeLoginId &&
        decision.ApplicationId == request.ApplicationId && decision.ApplicationVersion == request.ApplicationVersion &&
        decision.OrganizationId == request.OrganizationId && decision.SpaceId == request.SpaceId &&
        decision.BindingId == request.BindingId && decision.AssignmentId == request.AssignmentId &&
        decision.MemberGeneration == request.MemberGeneration && decision.PublicationId == request.PublicationId &&
        decision.CandidateId == request.CandidateId;

    private async Task<MemberServiceSnapshot?> EvaluateBindingAsync(MemberBindingKey key, MemberServiceRequest request,
        MemberActivation activation, GrantRecord row, PublicationAuthority authority, RecipientPublication recipient,
        DateTimeOffset checkedAt, DateTimeOffset directoryUntil, CancellationToken ct)
    {
        var session = authority.Recipient.Session;
        var client = new MemberClient(session, recipient.Review.Service.Space, request.ClientId);
        if (row.RevokedAt != null || row.RevokedByUserId != null ||
            row.CreatedFromAccessRequestId != null || row.ApprovedByUserId != request.OwnerId.ToString("N") ||
            row.ApprovedAt != request.DecidedAt || row.SpaceId != request.SpaceId || row.McpServerId != request.ServerId ||
            row.ConsumerId != client.Consumer.Value || row.ApprovedDefinitionDigest != request.DefinitionDigest) return null;

        var grant = new Grant
        {
            Id = new(row.Id), SpaceId = new(row.SpaceId), McpServerId = new(row.McpServerId),
            ConsumerId = new(row.ConsumerId), Status = row.Status, ApprovedAt = row.ApprovedAt,
            ApprovedByUserId = authority.Owner.Session.User, ApprovedDefinitionDigest = row.ApprovedDefinitionDigest
        };
        // Rebuild only the path captured on issuance. Never enroll today's
        // audience or create a new grant as part of a read.
        var path = new AssignmentPath(activation.AssignmentId,
            new AssignedAccount(session.User, activation.MemberGeneration), activation.MemberGeneration, activation.PathExpiresAt);
        var binding = new MemberGrantBinding(grant.Id, client, activation.ConsentRevision, recipient.Review, [path]);
        var view = await authority.ReconcileAsync(ct);
        if (view.Assignments is not [var assigned] || assigned.Id != path.Id || assigned.Audience != path.Audience ||
            assigned.ExpiresAt != path.ExpiresAt || view.Review != binding.Publication) return null;

        var decision = await new SharedServiceAccess(authority, clock).EvaluateAsync(client, view with
        {
            Consent = new(client, activation.ConsentRevision, activation.ExpiresAt), Grant = grant, Binding = binding
        }, ct);
        // Reachability and tool policy are separate admission checks.
        return decision is { Visibility: ServiceVisibility.Granted, Approval: { } approval }
            ? new(new(key, activation.Version, request.ApplicationVersion, request.Resource, request.RedirectDigest,
                request.OfflineAccess, request.BindingId, request.PublicationId, request.SourceRevision,
                request.ExecutionBinding, request.Mode, approval, path, activation.ExpiresAt), new(view.Server, grant),
                checkedAt, directoryUntil)
            : null;
    }
}
