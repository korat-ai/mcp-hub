using System.Collections.Immutable;
using System.Text.Json;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Persistence;

public sealed record DirectoryInvalidation(OrganizationId Organization, Guid OperationId, long PolicyRevision);

// One instance per scheduled operation. A confirmed rollback ends that submission.
// A later validation failure must not be reported as an uncertain database write.
internal sealed class DirectoryWriteGuard(Action check)
{
    internal bool Submitted { get; private set; }

    internal void BeforeWrite()
    {
        check();
        Submitted = true;
    }

    internal void RolledBack() => Submitted = false;
}

// Internal control-plane repository. Sign-in and connector authentication belong upstream.
// A new DbContext on every read avoids trusting a cached decision after suspension.
public sealed class EfOrganizationDirectory(IDbContextFactory<KoratDbContext> factory, TimeProvider clock)
    : IOrganizationMembershipReader
{
    public Task<long> CreateAsync(Guid operationId, DirectoryConfiguration configuration,
        LinkedIdentity administrator, CancellationToken ct = default) =>
        CommitAsync(operationId, configuration.Source.Organization, "CreateOrganization",
            DirectoryIntent.Digest(new { configuration, administrator }), administrator.User.Value,
            administrator.User.Value, null, () => OrganizationDirectory.Create(configuration, administrator), ct);

    public Task<long> ApplyAsync(Guid operationId, DirectoryChange change, CancellationToken ct = default)
    {
        var (actor, target) = change switch
        {
            TransferLocalAdministration transfer => (transfer.Actor.User.Value, transfer.Replacement.User.Value),
            SetAdministrator role => (role.Actor.User.Value, role.Target.Value),
            SetLocalSuspension local => (local.Actor.User.Value, local.Target.Value),
            _ => ((Guid?)null, (Guid?)null)
        };
        return CommitAsync(operationId, change.Organization, change.GetType().Name,
            DirectoryIntent.Digest(change), actor, target, change, null, ct);
    }

    // A connector import is checked against the same revision we are about to write.
    // A separate pre-read cannot cover a concurrent enrollment followed by a CAS retry.
    internal Task<long> ApplyImportAsync(Guid operationId, DirectoryConfiguration configuration,
        DirectoryChange change, ImmutableArray<string> approvedRemovals, CancellationToken ct,
        DirectoryWriteGuard? guard = null)
    {
        var action = change switch
        {
            ReconcileDirectory => "ScimReconcile",
            SuspendDirectoryObject => "ScimSuspend",
            _ => throw new ArgumentException("Unsupported connector operation.")
        };
        var digest = DirectoryIntent.Digest(new { configuration, change = (object)change, approvedRemovals });
        return CommitAsync(operationId, configuration.Source.Organization, action, digest, null, null,
            change, null, ct, current =>
            {
                if (current.Configuration != configuration)
                    throw new InvalidDataException("Directory configuration changed.");
                if (change is not ReconcileDirectory snapshot || snapshot.Revision <= current.State.SnapshotRevision)
                    return;

                var present = snapshot.Pages.SelectMany(p => p.People).Select(p => p.ObjectId)
                    .ToHashSet(StringComparer.Ordinal);
                var missing = current.Members.Values
                    .Where(m => m.Status != MembershipStatus.Removed && m.ObjectId != null && !present.Contains(m.ObjectId))
                    .Select(m => m.ObjectId!).ToHashSet(StringComparer.Ordinal);
                if (!missing.SetEquals(approvedRemovals))
                    throw new InvalidDataException("Directory removals do not match the approved export.");
            }, guard);
    }

    public async Task<OrganizationSession?> SignInAsync(OrganizationId organization, LinkedIdentity identity,
        CancellationToken ct = default) =>
        (await ReadPrincipalAsync(organization, identity.User, ct))?.SignIn(identity, clock.GetUtcNow());

    public async Task<OrganizationMember?> ResolveAsync(OrganizationSession session, CancellationToken ct = default) =>
        (await ReadPrincipalAsync(session.Organization, session.User, ct))?.Resolve(session, clock.GetUtcNow());

    private async Task<OrganizationDirectory?> ReadPrincipalAsync(OrganizationId organization, UserId user, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await db.Set<OrganizationRecord>().AsNoTracking()
            .Include(o => o.Members.Where(m => m.UserId == user))
            .AsSingleQuery()
            .SingleOrDefaultAsync(o => o.Id == organization.Value
                && db.Users.Any(u => u.Id == user && u.Status == UserStatus.Active), ct);
        return row is null ? null : Restore(row);
    }

    // The writer persists every constructor argument, including false and null.
    // A missing suspension flag must not silently deserialize to false. Later
    // init-only additions (e.g. ActiveSinceRevision) retain their legacy defaults.
    private static readonly JsonSerializerOptions StoredDirectoryJson = new()
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    private static bool ValidDirectoryId(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 256 && !value.Any(char.IsControl);

    internal static OrganizationDirectory Restore(OrganizationRecord row)
    {
        var state = JsonSerializer.Deserialize<DirectoryState>(row.StateJson, StoredDirectoryJson);
        if (state is null || row.Id == Guid.Empty || state.Configuration.Source.Organization.Value != row.Id ||
            state.Configuration.Source.Connector == Guid.Empty || state.Configuration.MaximumAge <= TimeSpan.Zero ||
            !ValidDirectoryId(state.Configuration.Issuer) || row.PolicyRevision <= 0 || row.PolicyRevision != state.PolicyRevision)
            throw new InvalidDataException("Directory policy mismatch.");
        var members = row.Members.ToImmutableDictionary(m => m.UserId, m =>
        {
            var member = JsonSerializer.Deserialize<OrganizationMember>(m.MemberJson, StoredDirectoryJson);
            if (member is null || m.UserId.Value == Guid.Empty || member.Identity.User != m.UserId ||
                !ValidDirectoryId(m.Subject) || member.Identity.Subject != m.Subject ||
                member.Identity.Issuer != state.Configuration.Issuer || member.ObjectId != m.ObjectId ||
                (m.ObjectId is not null && !ValidDirectoryId(m.ObjectId)) || !Enum.IsDefined(member.Status) ||
                member.Generation <= 0 || member.Generation > state.PolicyRevision)
                throw new InvalidDataException("Directory identity mismatch.");
            return member;
        });
        return new OrganizationDirectory(state, members);
    }

    private async Task<long> CommitAsync(Guid operationId, OrganizationId organization, string action,
        string digest, Guid? actor, Guid? target, DirectoryChange? change,
        Func<OrganizationDirectory>? create, CancellationToken ct, Action<OrganizationDirectory>? validate = null,
        DirectoryWriteGuard? guard = null)
    {
        if (operationId == Guid.Empty) throw new ArgumentException("Missing operation ID.");
        for (var attempt = 0; ; attempt++)
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var row = await db.Set<OrganizationRecord>().Include(o => o.Members).AsSingleQuery()
                .SingleOrDefaultAsync(o => o.Id == organization.Value, ct);
            var previous = await db.Set<DirectoryReceipt>().FindAsync([organization.Value, operationId], ct);
            if (previous != null)
            {
                if (previous.Action != action || previous.IntentDigest != digest)
                    throw new ArgumentException("Operation ID reused for a different intent.");
                return previous.PolicyRevision;
            }
            var now = clock.GetUtcNow();
            OrganizationDirectory next;
            if (row is null)
            {
                if (create is null) throw new ArgumentException("Unknown organization.");
                next = create();
                row = new OrganizationRecord { Id = organization.Value, StateJson = "" };
                db.Add(row);
            }
            else
            {
                if (change is null) throw new ArgumentException("Organization already exists.");
                var current = Restore(row);
                validate?.Invoke(current);
                next = current.Apply(change, now);
                // Compare-and-swap even on a no-op. A concurrent writer could change the
                // meaning of a no-op before its durable receipt is committed.
                db.Entry(row).Property(o => o.PolicyRevision).IsModified = true;
            }

            // Keep the actor, any appointee and the remaining local admins available
            // through commit. Connector suspensions must work even without a live admin.
            await using var transaction = actor != null && db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(ct) : null;
            if (actor is { } actorId)
            {
                var appointee = change is TransferLocalAdministration or SetAdministrator { Enabled: true }
                    ? target : null;
                await ValidateAccountsAsync(db, next, actorId, appointee, ct);
            }

            var changed = next.PolicyRevision != row.PolicyRevision;
            if (changed)
            {
                row.PolicyRevision = next.PolicyRevision;
                row.StateJson = JsonSerializer.Serialize(next.State);
                var existing = row.Members.ToDictionary(m => m.UserId);
                foreach (var (user, member) in next.Members)
                {
                    var json = JsonSerializer.Serialize(member);
                    if (existing.TryGetValue(user, out var record))
                        record.MemberJson = json;
                    else
                        row.Members.Add(new OrganizationMemberRecord
                        {
                            OrganizationId = row.Id, UserId = user, Subject = member.Identity.Subject,
                            ObjectId = member.ObjectId, MemberJson = json
                        });
                }
            }
            db.Add(new DirectoryReceipt
            {
                OrganizationId = row.Id, OperationId = operationId, PolicyRevision = next.PolicyRevision,
                Action = action, IntentDigest = digest, ActorUserId = actor, TargetUserId = target,
                RecordedAt = now, InvalidationPending = changed && change != null
            });

            // Check scheduled work at the boundary of every attempt, including a new receipt
            // for a no-op. A previous receipt returned above involves no new write.
            guard?.BeforeWrite();
            try
            {
                // One transaction for policy, memberships, receipt and invalidation.
                await db.SaveChangesAsync(ct);
                if (transaction != null) await transaction.CommitAsync(ct);
                return next.PolicyRevision;
            }
            catch (DbUpdateException ex) when (attempt < 2 && (ex is DbUpdateConcurrencyException
                || ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }))
            {
                // Retry from a fresh transaction and re-authorize against the winner.
                guard?.RolledBack();
            }
        }
    }

    private static async Task ValidateAccountsAsync(KoratDbContext db, OrganizationDirectory next,
        Guid actor, Guid? appointee, CancellationToken ct)
    {
        var admins = next.Members.Values.Where(m => m.Administrator && m.IsActive && m.ObjectId == null)
            .Select(m => m.Identity.User).ToHashSet();
        var required = new HashSet<UserId>(admins) { new(actor) };
        if (appointee is { } id) required.Add(new(id));

        IQueryable<User> accounts;
        if (db.Database.IsRelational())
        {
            // A policy revision alone cannot detect a concurrent change to User.Status.
            // FOR SHARE conflicts with updates to non-key columns and locks in a stable order.
            var ids = required.Select(u => u.Value).ToArray();
            accounts = db.Users.FromSql(
                $"""SELECT * FROM "User" WHERE "Id" = ANY({ids}) ORDER BY "Id" FOR SHARE""");
        }
        else
            accounts = db.Users.Where(u => required.Contains(u.Id));

        var active = await accounts.Where(u => u.Status == UserStatus.Active).Select(u => u.Id).ToListAsync(ct);
        if (!active.Contains(new UserId(actor)) || appointee is { } target && !active.Contains(new UserId(target)))
            throw new ArgumentException("Active account required.");
        if (!admins.Overlaps(active))
            throw new ArgumentException("Transfer local administration to an active account first.");
    }

    public async Task<IReadOnlyList<DirectoryInvalidation>> PendingAsync(OrganizationId organization,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Set<DirectoryReceipt>().AsNoTracking()
            .Where(r => r.OrganizationId == organization.Value && r.InvalidationPending)
            .OrderBy(r => r.PolicyRevision).Take(100)
            .Select(r => new DirectoryInvalidation(organization, r.OperationId, r.PolicyRevision))
            .ToListAsync(ct);
    }

    public async Task AcknowledgeAsync(DirectoryInvalidation work, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var receipt = await db.Set<DirectoryReceipt>().FindAsync([work.Organization.Value, work.OperationId], ct);
        if (receipt == null || receipt.PolicyRevision != work.PolicyRevision)
            throw new ArgumentException("Unknown invalidation.");
        receipt.InvalidationPending = false;
        await db.SaveChangesAsync(ct);
    }
}
