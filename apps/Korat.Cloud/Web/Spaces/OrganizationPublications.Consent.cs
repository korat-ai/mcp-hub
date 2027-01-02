using System.Collections.Immutable;
using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Korat.Cloud.Security.Audit;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using static Korat.Persistence.SharingFailure;

namespace Korat.Cloud.Web.Spaces;

internal sealed class MemberConsentOptions(DateTimeOffset observedAt,
    IReadOnlyList<(RecipientPublication Resource, PublicationAuthority Authority)> current,
    IReadOnlyDictionary<Guid, MemberRequestMatch> matches)
{
    public IReadOnlyList<RecipientPublication> Publications { get; } = current.Select(c => c.Resource).ToArray();
    public string? AccountName => Publications.FirstOrDefault()?.AccountName;
    public IReadOnlyDictionary<Guid, MemberRequestMatch> Matches { get; } = matches;

    // Only the in-memory snapshot is retained. The clock can cross either
    // boundary while the final registration read or page rendering runs.
    public bool IsCurrent(DateTimeOffset now) => now >= observedAt &&
        current.All(c => c.Authority.IsCurrent(now)) && Matches.Values.All(m => m.ExpiresAt > now);

    public override string ToString() => nameof(MemberConsentOptions);
}

[GenerateSerializer]
internal sealed record MemberRequestIntent(
    [property: Id(0)] string Resource,
    [property: Id(1)] string RedirectDigest,
    [property: Id(2)] bool OfflineAccess)
{
    public override string ToString() => nameof(MemberRequestIntent);
}

internal sealed record MemberRequestLookup(string ApplicationId, string ClientId, string ApplicationVersion,
    MemberRequestIntent Intent)
{
    public override string ToString() => nameof(MemberRequestLookup);
}

internal sealed record MemberRequestMatch(Guid Id, Guid Version, bool Approved, DateTimeOffset ExpiresAt)
{
    public override string ToString() => nameof(MemberRequestMatch);
}

// Separate, account- and application-scoped hashes let a new authorization
// reject either reused value even when other OAuth parameters have changed.
[GenerateSerializer]
internal sealed record MemberRequestProof(
    [property: Id(0)] string StateDigest,
    [property: Id(1)] string ChallengeDigest)
{
    public override string ToString() => nameof(MemberRequestProof);

    public MemberConsentProof ForDecision(Guid attempt) => new()
    {
        AttemptId = attempt, StateDigest = StateDigest, ChallengeDigest = ChallengeDigest
    };

    public Task<bool> SpentAsync(KoratDbContext db, CancellationToken ct) =>
        db.Set<MemberConsentProof>().AnyAsync(p =>
            p.StateDigest == StateDigest || p.ChallengeDigest == ChallengeDigest, ct);
}

// Only the validated OAuth handler may construct this command. A null selection
// denies the entire attempt, including options other than the one on screen.
[GenerateSerializer]
internal sealed record MemberConsentCommand(
    [property: Id(0)] Guid AttemptId,
    [property: Id(1)] DateTimeOffset ExpiresAt,
    [property: Id(2)] string ApplicationId,
    [property: Id(3)] string ClientId,
    [property: Id(4)] string RequestDigest,
    [property: Id(5)] string ApplicationVersion,
    [property: Id(6)] Guid? PublicationId,
    [property: Id(7)] string? Fingerprint,
    [property: Id(8)] MemberRequestIntent? Request = null,
    [property: Id(9)] MemberRequestProof? Proof = null)
{
    public override string ToString() => nameof(MemberConsentCommand);
}

internal sealed partial class OrganizationPublications
{
    internal async Task<MemberConsentOptions> ConsentOptionsAsync(SharingActor caller, CancellationToken ct,
        MemberRequestLookup? lookup = null)
    {
        List<(RecipientPublication Resource, PublicationAuthority Authority)> choices = [];
        var (_, candidates) = await ReadAsync(caller, true, ct, choices, lookup);
        var now = clock.GetUtcNow();
        if (caller.ProofExpiresAt <= now) throw new SharingRejected(Unauthenticated);
        var current = choices.Where(c => c.Authority.IsCurrent(now)).ToArray();
        if (lookup is null || candidates is null)
            return new(now, current, ImmutableDictionary<Guid, MemberRequestMatch>.Empty);
        var matches = ImmutableDictionary.CreateBuilder<Guid, MemberRequestMatch>();
        foreach (var (resource, authority) in current)
        {
            var publicationId = resource.Listing.Id;
            var requests = candidates.Requests[publicationId];
            if (!requests.Any()) continue;
            if (requests.Count() > 1) throw new SharingRejected(Conflict);
            var request = requests.Single();
            var until = HeldUntil(request, candidates.Access);
            if (until <= now) continue;
            // A live row still holds the unique slot. A clock mismatch or an
            // inconsistent decision must not offer a duplicate send.
            var match = MatchRequest(request, candidates.Registration, lookup.Intent, authority, resource, now, until)
                ?? throw new SharingRejected(Conflict);
            matches.Add(publicationId, match);
        }

        return new(now, current, matches.ToImmutable());
    }

    // Include the exact target, approved definition, execution profile, identity
    // and all displayed labels. The browser sees only the protected form.
    internal static string ConsentFingerprint(RecipientPublication publication) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(publication)));

    internal async Task<Guid> DecideConsentAsync(SharingActor caller, MemberConsentCommand command, CancellationToken ct) =>
        (await SaveConsentAsync(caller, command, ct)).Revision;

    // Every event in this transaction, including retirement of a previous
    // request, must carry the origin captured by the HTTP host.
    private sealed class ConsentAudit(ITransactionalAuditLog log, (string TraceId, string SourceIp) source)
        : ITransactionalAuditLog
    {
        public (string TraceId, string SourceIp) CaptureRequest(HttpContext ctx) => source;

        public Task<Action> StageAsync(KoratDbContext db, AuditEvent auditEvent, CancellationToken ct,
            (string TraceId, string SourceIp)? origin = null) => log.StageAsync(db, auditEvent, ct, source);
    }

    internal async Task<(Guid Revision, bool CanReturn)> SaveConsentAsync(
        SharingActor caller, MemberConsentCommand command, CancellationToken ct,
        MemberConsentAttempt? state = null, (string TraceId, string SourceIp)? origin = null)
    {
        if (command.AttemptId == Guid.Empty || command.PublicationId == Guid.Empty ||
            command.PublicationId.HasValue != (command.Fingerprint != null) ||
            string.IsNullOrWhiteSpace(command.ApplicationId) || string.IsNullOrWhiteSpace(command.ClientId) ||
            string.IsNullOrWhiteSpace(command.ApplicationVersion) ||
            command.RequestDigest is not { Length: 64 } || !command.RequestDigest.All(char.IsAsciiHexDigit) ||
            command.Request is { } intent && (command.PublicationId is null || !ValidIntent(intent)) ||
            command.ExpiresAt > caller.ProofExpiresAt)
            throw new SharingRejected(Invalid);

        if (audit is not ITransactionalAuditLog chain)
            throw new InvalidOperationException("Member consent requires transactional audit.");
        if (origin is { } source) chain = new ConsentAudit(chain, source);
        state ??= new MemberConsentAttempt();

        // PostgreSQL stores whole microseconds. A remaining fraction of one
        // cannot be represented by two distinct decision and expiry times.
        var expiresAt = new DateTimeOffset(command.ExpiresAt.UtcTicks / 10 * 10, TimeSpan.Zero);
        List<Action> mirrors = [];
        var revision = Guid.NewGuid();
        MemberServiceRequest? submitted = null;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                mirrors.Clear();
                await using var db = await factory.CreateDbContextAsync(ct);
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                await sharing.ValidatePublicationCallerAsync(db, caller, true, ct);
                if (expiresAt <= clock.GetUtcNow() || await state.IsDecidedAsync(db, command.AttemptId, ct))
                    throw new SharingRejected(Conflict);

                // A registration can disappear between the OAuth checks and the
                // decision, e.g. during DCR cleanup. Never load client secrets.
                await PinRegistrationAsync(db, command.ApplicationId, command.ClientId, command.ApplicationVersion, ct);

                PublicationAuthority? authority = null;
                RecipientPublication? selected = null;
                if (command.PublicationId is { } id)
                {
                    authority = await PinPublicationAsync(db, caller, id, caller.Identity.User.Value, ct);
                    selected = await authority.ForRecipientAsync(caller, ct);
                    if (selected is null || ConsentFingerprint(selected) != command.Fingerprint)
                        throw new SharingRejected(Conflict);
                }

                var now = clock.GetUtcNow();
                if (expiresAt <= now) throw new SharingRejected(Conflict);
                var decision = new MemberConsentDecision
                {
                    AttemptId = command.AttemptId, Revision = revision, AccountId = caller.Identity.User.Value,
                    LoginId = caller.LoginId, ApplicationId = command.ApplicationId, ApplicationVersion = command.ApplicationVersion,
                    RequestDigest = command.RequestDigest, DecidedAt = now, ExpiresAt = expiresAt,
                    Approved = selected != null, OrganizationId = selected?.Review.Service.Organization.Value,
                    SpaceId = selected?.Review.Service.Space.Value, BindingId = selected?.Assignment.BindingId,
                    AssignmentId = selected?.Assignment.AssignmentId, MemberGeneration = selected?.Assignment.Member.Generation,
                    PublicationId = selected?.Listing.Id, CandidateId = selected?.Review.Revision,
                    Fingerprint = command.Fingerprint
                };
                if (command.Request is { } request)
                    submitted = await StageRequestAsync(db, chain, mirrors, caller, decision, command.ClientId,
                        request, authority!, selected!, ct);
                db.Add(decision);
                if (command.Proof != null) db.Add(command.Proof.ForDecision(decision.AttemptId));
                mirrors.Add(await chain.StageAsync(db, new AuditEvent(
                    Action: AuditActions.MemberConsentDecision, TargetType: "member_consent",
                    TargetId: revision.ToString("N"), ActorType: AuditActorTypes.User,
                    ActorId: caller.Identity.User.ToString(), AuthKind: "sso", SpaceId: decision.SpaceId,
                    Outcome: decision.Approved ? AuditOutcomes.Success : AuditOutcomes.Denied,
                    DetailsJson: AuditDetails.Json(new { publicationId = decision.PublicationId, candidateId = decision.CandidateId })), ct));
                await db.SaveChangesAsync(ct);
                await sharing.ValidatePublicationCallerAsync(db, caller, false, ct);
                if (expiresAt <= clock.GetUtcNow() || authority?.IsCurrent() == false)
                    throw new SharingRejected(Conflict);
                await tx.CommitAsync(ct);
                break;
            }
            catch (Exception ex) when (ex.GetBaseException() is PostgresException
                { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "PK_MemberConsentDecisions" or "UX_MemberServiceRequests_Live" })
            {
                throw new SharingRejected(Conflict);
            }
            catch (Exception ex) when (ex is DbUpdateConcurrencyException || ex.GetBaseException() is PostgresException
                { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.UniqueViolation })
            {
                if (attempt >= 3) throw new SharingRejected(Busy);
                await Task.Delay(Random.Shared.Next(5, 30) * (attempt + 1), ct);
            }
        }
        foreach (var mirror in mirrors) mirror();
        return (revision, submitted != null && command.Proof != null && (pilot == null || pilot.Includes(submitted)));
    }

    private static async Task PinRegistrationAsync(KoratDbContext db, string applicationId, string clientId,
        string version, CancellationToken ct)
    {
        var application = await db.Database.SqlQuery<string>($"""
            SELECT "Id" AS "Value" FROM "OpenIddictApplications"
            WHERE "Id" = {applicationId} AND "ClientId" = {clientId}
              AND "ConcurrencyToken" = {version} FOR SHARE
            """).SingleOrDefaultAsync(ct);
        if (application is null) throw new SharingRejected(Unavailable);
    }

    private async Task<PublicationAuthority> PinPublicationAsync(KoratDbContext db, SharingActor caller,
        Guid publicationId, Guid recipientId, CancellationToken ct)
    {
        var row = await db.Set<OrganizationPublication>().AsNoTracking().SingleOrDefaultAsync(p =>
            p.Id == publicationId && p.RecipientId == recipientId && p.Approved == true &&
            p.WithdrawnAt == null && p.InvalidatedAt == null, ct) ?? throw new SharingRejected(Unavailable);
        var scope = await sharing.PublicationScopeAsync(db, caller, row.BindingId, true, ct)
            ?? throw new SharingRejected(Unavailable);
        // Match withdrawal's lock order: Space and membership before publication.
        // A change since the serializable read forces a fresh transaction.
        await db.Database.ExecuteSqlAsync($"""
            SELECT "Id" FROM "OrganizationPublications" WHERE "Id" = {row.Id} FOR SHARE
            """, ct);
        var source = await PinSourceAsync(db, scope, row.ServerId, row.SourceRevision, ct);
        return PublicationAuthority.TryCreate(scope, row, source, clock) ?? throw new SharingRejected(Unavailable);
    }
}
