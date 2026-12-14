using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Korat.Cloud.Security.Audit;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using static Korat.Persistence.SharingFailure;

namespace Korat.Cloud.Web.Spaces;

internal sealed record MemberConsentOptions(string? AccountName, IReadOnlyList<RecipientPublication> Publications)
{
    public override string ToString() => nameof(MemberConsentOptions);
}

// Only the validated OAuth handler may construct this command. A null selection
// denies the entire attempt, including options other than the one on screen.
internal sealed record MemberConsentCommand(Guid AttemptId, DateTimeOffset ExpiresAt, string ApplicationId,
    string ClientId, string RequestDigest, string ApplicationVersion, Guid? PublicationId, string? Fingerprint)
{
    public override string ToString() => nameof(MemberConsentCommand);
}

internal sealed partial class OrganizationPublications
{
    internal async Task<MemberConsentOptions> ConsentOptionsAsync(SharingActor caller, CancellationToken ct)
    {
        List<(RecipientPublication Resource, PublicationAuthority Authority)> choices = [];
        await ReadAsync(caller, true, ct, choices);
        if (caller.ProofExpiresAt <= clock.GetUtcNow()) throw new SharingRejected(Unauthenticated);
        var current = choices.Where(c => c.Authority.IsCurrent()).Select(c => c.Resource).ToArray();
        return new(current.FirstOrDefault()?.AccountName, current);
    }

    // Include the exact target, approved definition, execution profile, identity
    // and all displayed labels. The browser sees only the protected form.
    internal static string ConsentFingerprint(RecipientPublication publication) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(publication)));

    internal async Task<Guid> DecideConsentAsync(SharingActor caller, MemberConsentCommand command, CancellationToken ct)
    {
        if (command.AttemptId == Guid.Empty || command.PublicationId == Guid.Empty ||
            command.PublicationId.HasValue != (command.Fingerprint != null) ||
            string.IsNullOrWhiteSpace(command.ApplicationId) || string.IsNullOrWhiteSpace(command.ClientId) ||
            string.IsNullOrWhiteSpace(command.ApplicationVersion) ||
            command.RequestDigest is not { Length: 64 } || !command.RequestDigest.All(char.IsAsciiHexDigit) ||
            command.ExpiresAt > caller.ProofExpiresAt)
            throw new SharingRejected(Invalid);

        if (audit is not ITransactionalAuditLog chain)
            throw new InvalidOperationException("Member consent requires transactional audit.");

        // PostgreSQL stores whole microseconds. A remaining fraction of one
        // cannot be represented by two distinct decision and expiry times.
        var expiresAt = new DateTimeOffset(command.ExpiresAt.UtcTicks / 10 * 10, TimeSpan.Zero);
        Action mirror;
        var revision = Guid.NewGuid();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(ct);
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                await sharing.ValidatePublicationCallerAsync(db, caller, true, ct);
                if (expiresAt <= clock.GetUtcNow() ||
                    await db.Set<MemberConsentDecision>().AnyAsync(d => d.AttemptId == command.AttemptId, ct))
                    throw new SharingRejected(Conflict);

                // A registration can disappear between the OAuth checks and the
                // decision, e.g. during DCR cleanup. Never load client secrets.
                var application = await db.Database.SqlQuery<string>($"""
                    SELECT "Id" AS "Value" FROM "OpenIddictApplications"
                    WHERE "Id" = {command.ApplicationId} AND "ClientId" = {command.ClientId}
                      AND "ConcurrencyToken" = {command.ApplicationVersion} FOR SHARE
                    """).SingleOrDefaultAsync(ct);
                if (application is null) throw new SharingRejected(Unavailable);

                PublicationAuthority? authority = null;
                RecipientPublication? selected = null;
                if (command.PublicationId is { } id)
                {
                    authority = await PinRecipientAsync(db, caller, id, ct);
                    selected = await authority.ForRecipientAsync(caller, ct);
                    if (selected is null || ConsentFingerprint(selected) != command.Fingerprint)
                        throw new SharingRejected(Conflict);
                }

                var now = clock.GetUtcNow();
                if (expiresAt <= now) throw new SharingRejected(Conflict);
                var decision = new MemberConsentDecision
                {
                    AttemptId = command.AttemptId, Revision = revision, AccountId = caller.Identity.User.Value,
                    LoginId = caller.LoginId, ApplicationId = application, ApplicationVersion = command.ApplicationVersion,
                    RequestDigest = command.RequestDigest, DecidedAt = now, ExpiresAt = expiresAt,
                    Approved = selected != null, OrganizationId = selected?.Review.Service.Organization.Value,
                    SpaceId = selected?.Review.Service.Space.Value, BindingId = selected?.Assignment.BindingId,
                    AssignmentId = selected?.Assignment.AssignmentId, MemberGeneration = selected?.Assignment.Member.Generation,
                    PublicationId = selected?.Listing.Id, CandidateId = selected?.Review.Revision,
                    Fingerprint = command.Fingerprint
                };
                db.Add(decision);
                mirror = await chain.StageAsync(db, new AuditEvent(
                    Action: AuditActions.MemberConsentDecision, TargetType: "member_consent",
                    TargetId: revision.ToString("N"), ActorType: AuditActorTypes.User,
                    ActorId: caller.Identity.User.ToString(), AuthKind: "sso", SpaceId: decision.SpaceId,
                    Outcome: decision.Approved ? AuditOutcomes.Success : AuditOutcomes.Denied,
                    DetailsJson: AuditDetails.Json(new { publicationId = decision.PublicationId, candidateId = decision.CandidateId })), ct);
                await db.SaveChangesAsync(ct);
                await sharing.ValidatePublicationCallerAsync(db, caller, false, ct);
                if (expiresAt <= clock.GetUtcNow() || authority?.IsCurrent() == false)
                    throw new SharingRejected(Conflict);
                await tx.CommitAsync(ct);
                break;
            }
            catch (Exception ex) when (ex.GetBaseException() is PostgresException
                { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "PK_MemberConsentDecisions" })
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
        mirror();
        return revision;
    }

    private async Task<PublicationAuthority> PinRecipientAsync(KoratDbContext db, SharingActor caller,
        Guid publicationId, CancellationToken ct)
    {
        var row = await db.Set<OrganizationPublication>().AsNoTracking().SingleOrDefaultAsync(p =>
            p.Id == publicationId && p.RecipientId == caller.Identity.User.Value && p.Approved == true &&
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
