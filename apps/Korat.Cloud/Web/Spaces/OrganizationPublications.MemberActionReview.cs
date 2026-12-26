using System.Data;
using System.Security.Cryptography;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using static Korat.Persistence.SharingFailure;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    private sealed record LockedActionReview(KoratDbContext Database, string SessionId, MemberServiceSnapshot Service);

    // The context owns the transaction. Every unsuccessful exit disposes it
    // without committing the staged audit, operation receipt or decision.
    private sealed record ActionReviewTransaction(KoratDbContext Db, EmployeeGrantPage Page, EmployeeListCheck Check,
        MemberServiceSnapshot Service, MemberActionPolicyRecord Row, MemberActionReview Result, long StartedTick)
        : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Db.DisposeAsync();
        public override string ToString() => nameof(ActionReviewTransaction);
    }

    private async Task<ActionReviewTransaction> OpenActionReviewAsync(SharingActor caller, IClusterClient cluster,
        Guid activationId, string grantId, CancellationToken ct)
    {
        if (activationId == Guid.Empty || string.IsNullOrWhiteSpace(grantId)) throw new SharingRejected(Invalid);
        var tick = clock.GetTimestamp();
        var (page, pending) = await ReadEmployeeGrantPageAsync(caller, null, activationId, grantId, null, ct,
            canCheck: true, check: null, actions: null, requireCandidate: true);
        if (pending?.Window is null) throw new SharingRejected(Unavailable);

        // Neither context nor a database lock spans a call to another silo.
        var check = await CheckEmployeeListAsync(cluster, pending, page, ct);
        if (check.VerifiedAt is null || check.ChangeVersion is not { } changeVersion)
            throw new SharingRejected(Unavailable);

        var db = await factory.CreateDbContextAsync(ct);
        try
        {
            await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct);
            var key = pending.Key;
            var service = await PinActionOwnerAsync(db, caller, key.Pin, ct);
            await PinActionEvidenceAsync(db, key, ct);
            var locked = new LockedActionReview(db, key.SessionId, service);
            var (_, candidate) = await ReadEmployeeListEvidenceAsync(db, service, page.Grants.Single().IssuedAt,
                clock.GetUtcNow(), ct, locked);
            if (candidate is null) throw new SharingRejected(Unavailable);
            if (candidate != pending) throw new SharingRejected(Conflict);

            var bytes = await db.Set<MemberToolObservation>().AsNoTracking()
                .Where(o => o.ActivationId == activationId && o.GrantId == grantId &&
                    o.Revision == key.Revision && o.SnapshotId == key.SnapshotId && o.Status == "current")
                .Select(o => o.Snapshot).SingleOrDefaultAsync(ct) ?? throw new SharingRejected(Unavailable);
            MemberToolSnapshot snapshot;
            try { snapshot = MemberToolSnapshot.Decode(bytes); }
            catch (InvalidOperationException) { throw new SharingRejected(Unavailable); }
            var row = await db.Set<MemberActionPolicyRecord>().FromSql($"""
                SELECT * FROM "MemberActionPolicies"
                WHERE "ActivationId" = {activationId} AND "GrantId" = {grantId} FOR UPDATE
                """).SingleOrDefaultAsync(ct) ?? throw new SharingRejected(Unavailable);
            var scope = ActionScope(service);
            var enrollment = await ReadActionEnrollmentAsync(db, activationId, grantId, scope.ActivationVersion, ct);
            RequireEnrolledMode(enrollment, row);
            var policy = CompileStoredChoices(scope, row);
            var basis = new MemberActionBasis(scope, row.Revision, key, pending.Execution, changeVersion,
                Convert.ToHexString(SHA256.HashData(bytes)));
            var reading = new MemberToolReading(MemberToolStatus.Current, key.Revision, key.SnapshotId, snapshot);
            var result = new MemberActionReview(basis, new(scope, reading), policy, enrollment);
            var transaction = new ActionReviewTransaction(db, page, check, service, row, result, tick);
            await CheckActionDeadlineAsync(transaction, ct);
            return transaction;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    private static MemberActionScope ActionScope(MemberServiceSnapshot service)
    {
        var binding = service.Binding;
        var client = binding.Approval.Client;
        var pin = MemberServicePolicy.Pin(service) ?? throw new SharingRejected(Unavailable);
        return new(pin, client.Consumer, client.Session.Organization, binding.ActivationVersion, binding.PublicationId,
            binding.SourceRevision, binding.ExecutionBinding);
    }

    private async Task<MemberServiceSnapshot> PinActionOwnerAsync(KoratDbContext db, SharingActor caller,
        MemberServicePin pin, CancellationToken ct)
    {
        await sharing.ValidatePublicationCallerAsync(db, caller, true, ct);
        var binding = new MemberBindingKey(pin.ActivationId, pin.AuthorizationId, pin.AccountId,
            pin.ApplicationId, pin.ClientId, pin.SpaceId, pin.ServerId);
        var verified = await PinVerifiedMemberAsync(db, binding, clock.GetUtcNow(), ct, editingActions: true);
        if (verified is not { } member || !member.Owner.Matches(caller) ||
            MemberServicePolicy.Pin(member.Service) != pin)
            throw new SharingRejected(Unavailable);
        // ReadVerifiedMemberAsync also checks the complete configured pilot scope.
        return member.Service;
    }

    private static async Task PinActionEvidenceAsync(KoratDbContext db, MemberToolWitnessKey key, CancellationToken ct)
    {
        // Session closure, reader reservations and stream gaps must serialize
        // with the edit. The activation and receipt are both FK parents. With
        // their update locks held, a fresh statement sees a committed insert
        // even if the child row was absent before we waited.
        // EndSessionAsync seals the receipt before updating Sessions. Use
        // that same order here so a closing session can finish first.
        await db.Database.ExecuteSqlAsync($"""
            SELECT "Handle" FROM "MemberConsumerRegistrations" WHERE "Handle" = {key.Handle} FOR SHARE;
            SELECT "Handle" FROM "MemberReceiverStops" WHERE "Handle" = {key.Handle} FOR SHARE;
            SELECT "SessionId" FROM "MemberSessionReceipts" WHERE "SessionId" = {key.SessionId} FOR UPDATE;
            SELECT "Id" FROM "Sessions" WHERE "Id" = {key.SessionId} FOR SHARE;
            SELECT "ExecutionId" FROM "MemberHttpExecutions"
                WHERE "SessionId" = {key.SessionId} AND "ConfirmedAt" IS NULL FOR SHARE;
            SELECT "ActivationId" FROM "MemberToolReadHeads" WHERE "ActivationId" = {key.Pin.ActivationId} FOR SHARE;
            SELECT "SessionId" FROM "MemberToolStreams" WHERE "SessionId" = {key.SessionId} FOR SHARE;
            SELECT "ActivationId" FROM "MemberToolObservations" WHERE "ActivationId" = {key.Pin.ActivationId} FOR SHARE
            """, ct);
    }

    private async Task ValidateActionCommitAsync(ActionReviewTransaction review, SharingActor caller, CancellationToken ct)
    {
        var db = review.Db;
        await sharing.ValidatePublicationCallerAsync(db, caller, false, ct);
        // A conflicting owner or consent reference has no pre-existing row to
        // pin. Repeat the complete binding check after any audit wait.
        var expected = review.Result.Basis.Scope;
        var current = await ReadVerifiedMemberAsync(db, review.Service.Binding.Key, clock.GetUtcNow(), ct);
        if (current is not { } verified || !verified.Owner.Matches(caller) ||
            ActionScope(verified.Service) != expected)
            throw new SharingRejected(Unavailable);
        await CheckActionDeadlineAsync(review, ct);
    }

    private static void CheckActionAuthorityTime(MemberServiceSnapshot service, DateTimeOffset now)
    {
        var binding = service.Binding;
        if (now < service.CheckedAt || now >= binding.ExpiresAt || now >= binding.Path.ExpiresAt ||
            now >= service.DirectoryUntil) throw new SharingRejected(Unavailable);
    }

    private async Task CheckActionDeadlineAsync(ActionReviewTransaction review, CancellationToken ct)
    {
        var now = await ReviewNowAsync(review.Db, ct);
        var check = review.Check;
        CheckActionAuthorityTime(review.Service, now);
        if (check.VerifiedAt is not { } verified || clock.GetUtcNow() < verified ||
            check.Candidate.Window is not { } window || now >= window.Current ||
            now >= check.RecheckAt || clock.GetElapsedTime(review.StartedTick) >= check.RecheckAt - check.StartedAt)
            throw new SharingRejected(Unavailable);
    }
}
