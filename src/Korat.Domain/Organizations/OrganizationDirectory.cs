using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Korat.Domain.Auth;

[assembly: InternalsVisibleTo("Korat.Persistence")]

namespace Korat.Domain.Organizations;

internal sealed record DirectoryState(
    DirectoryConfiguration Configuration, long PolicyRevision, long SnapshotRevision,
    DateTimeOffset? LastSnapshot, string? SnapshotDigest,
    ImmutableDictionary<string, long> Suspensions,
    ImmutableArray<Department> Departments, ImmutableArray<DirectoryGroup> Groups);

/// <summary>
/// Immutable, organization-scoped control plane. All membership and edge generations are
/// allocated from the durable policy revision. Removed accounts remain as identity tombstones.
/// </summary>
public sealed class OrganizationDirectory
{
    internal DirectoryState State { get; }
    public DirectoryConfiguration Configuration => State.Configuration;
    public long PolicyRevision => State.PolicyRevision;
    public ImmutableDictionary<UserId, OrganizationMember> Members { get; }
    public ImmutableArray<Department> Departments => State.Departments;
    public ImmutableArray<DirectoryGroup> Groups => State.Groups;
    private long Next => checked(PolicyRevision + 1);

    internal OrganizationDirectory(DirectoryState state, ImmutableDictionary<UserId, OrganizationMember> members)
        => (State, Members) = (state, members);

    // A local administrator is deliberately independent of connector availability.
    public static OrganizationDirectory Create(DirectoryConfiguration configuration, LinkedIdentity administrator)
    {
        Require(configuration.Source.Organization.Value != Guid.Empty && configuration.Source.Connector != Guid.Empty
            && configuration.MaximumAge > TimeSpan.Zero && ValidId(configuration.Issuer), "Invalid directory configuration.");
        ValidateIdentity(configuration, administrator);
        var state = new DirectoryState(configuration, 1, 0, null, null, ImmutableDictionary<string, long>.Empty, [], []);
        var member = new OrganizationMember(administrator, null, MembershipStatus.Active, false, true, 1,
            null, 1, ImmutableDictionary<Guid, long>.Empty);
        return new(state, ImmutableDictionary<UserId, OrganizationMember>.Empty.Add(administrator.User, member));
    }

    public OrganizationSession? SignIn(LinkedIdentity verifiedIdentity, DateTimeOffset now) =>
        Members.TryGetValue(verifiedIdentity.User, out var member) && member.Identity == verifiedIdentity
        && IsCurrent(member, now)
            ? new(Configuration.Source.Organization, member.Identity.User, member.Generation)
            : null;

    public OrganizationMember? Resolve(OrganizationSession session, DateTimeOffset now) =>
        session.Organization == Configuration.Source.Organization
        && Members.TryGetValue(session.User, out var member) && member.Generation == session.Generation
        && IsCurrent(member, now) ? member : null;

    // Exclusive freshness limit of this snapshot only. A new revision or
    // suspension can still invalidate the session before that instant.
    public DateTimeOffset? CurrentUntil(OrganizationSession session, DateTimeOffset now)
    {
        if (Resolve(session, now) is not { } member) return null;
        if (member.ObjectId is null) return DateTimeOffset.MaxValue;
        return SnapshotValidUntil;
    }

    internal DateTimeOffset? SnapshotValidUntil
    {
        get
        {
            if (State.LastSnapshot is not { } snapshot) return null;
            var observed = snapshot.ToUniversalTime();
            return Configuration.MaximumAge >= DateTimeOffset.MaxValue - observed
                ? DateTimeOffset.MaxValue : observed + Configuration.MaximumAge;
        }
    }

    internal bool HasCurrentSnapshot(DateTimeOffset now) =>
        State.LastSnapshot is { } observed && observed <= now && now - observed < Configuration.MaximumAge;

    private bool IsCurrent(OrganizationMember member, DateTimeOffset now) =>
        member.IsActive && (member.ObjectId is null || HasCurrentSnapshot(now));

    // Returns the same instance on an exact replay or obsolete event. No actor may bypass a
    // newer local suspension by submitting a positive directory update.
    public OrganizationDirectory Apply(DirectoryChange change, DateTimeOffset now)
    {
        Require(change.Organization == Configuration.Source.Organization, "Wrong organization.");
        return change switch
        {
            ReconcileDirectory snapshot => Reconcile(snapshot, now),
            SuspendDirectoryObject suspension => Suspend(suspension),
            TransferLocalAdministration transfer => Transfer(transfer, now),
            SetLocalSuspension local => Manage(local.Actor, local.Target, local.TargetGeneration, now,
                member => member with { LocallySuspended = local.Suspended }),
            SetAdministrator role => Manage(role.Actor, role.Target, role.TargetGeneration, now,
                member => member with { Administrator = role.Enabled }),
            _ => throw new ArgumentException("Unknown directory change.")
        };
    }

    // Only a targeted, accepted Space invitation may add an ordinary local member.
    // A linked SSO identity alone must never enroll anyone. Once the connector has
    // supplied a snapshot, new people must come through that authoritative source.
    internal OrganizationDirectory EnrollLocal(OrganizationSession administrator, LinkedIdentity identity,
        DateTimeOffset now)
    {
        Require(Resolve(administrator, now) is { Administrator: true, ObjectId: null },
            "Current local administrator required.");
        ValidateIdentity(Configuration, identity);
        Require(State.SnapshotRevision == 0 && State.LastSnapshot is null
            && State.Suspensions.IsEmpty && !Members.ContainsKey(identity.User)
            && !Members.Values.Any(m => m.Identity.Subject == identity.Subject),
            "Local enrollment unavailable.");
        var member = new OrganizationMember(identity, null, MembershipStatus.Active, false, false, Next,
            null, Next, ImmutableDictionary<Guid, long>.Empty);
        return new(State with { PolicyRevision = Next }, Members.Add(identity.User, member));
    }

    private OrganizationDirectory Transfer(TransferLocalAdministration change, DateTimeOffset now)
    {
        var current = Resolve(change.Actor, now);
        Require(current is { Administrator: true, ObjectId: null }, "Current local administrator required.");
        var replacement = change.Replacement;
        ValidateIdentity(Configuration, replacement);
        Require(change.Actor.User != replacement.User, "A different administrator is required.");
        var target = Members.GetValueOrDefault(replacement.User);
        if (target is null)
        {
            Require(!Members.Values.Any(m => m.Identity.Subject == replacement.Subject), "Subject already linked.");
            target = new(replacement, null, MembershipStatus.Active, false, true, Next,
                null, Next, ImmutableDictionary<Guid, long>.Empty);
        }
        else
            Require(target.Identity == replacement && target.ObjectId is null && target.IsActive,
                "Replacement must be an active local account.");
        var members = Members.SetItem(change.Actor.User, current! with { Administrator = false, Generation = Next })
            .SetItem(replacement.User, target with { Administrator = true, Generation = Next });
        return new(State with { PolicyRevision = Next }, members);
    }

    private OrganizationDirectory Manage(OrganizationSession actor, UserId user, long generation, DateTimeOffset now,
        Func<OrganizationMember, OrganizationMember> update)
    {
        Require(Resolve(actor, now)?.Administrator == true, "Current administrator required.");
        var member = Members.GetValueOrDefault(user) ?? throw new ArgumentException("Unknown target.");
        Require(member.Generation == generation && member.Status != MembershipStatus.Removed, "Stale target.");
        var next = update(member);
        if (next == member) return this;
        if (next.LocallySuspended != member.LocallySuspended)
            next = next with { Generation = Next };
        else if (next.Administrator)
            Require(IsCurrent(member, now), "Only active members can be appointed.");
        if (next.Administrator != member.Administrator)
            next = next with { AdministrationEpoch = Next };
        var members = Members.SetItem(user, next);
        // A delegated administrator can be deactivated by the connector at any time.
        Require(members.Values.Any(m => m.Administrator && m.ObjectId is null && m.IsActive),
            "Transfer local administration before removing the last local administrator.");
        return new(State with { PolicyRevision = Next }, members);
    }

    private OrganizationDirectory Suspend(SuspendDirectoryObject change)
    {
        Require(change.Source == Configuration.Source && ValidId(change.ObjectId) && change.Revision > 0,
            "Invalid source or suspension.");
        // A later event for B must never cause us to drop an independent suspension for A.
        if (change.Revision <= State.Suspensions.GetValueOrDefault(change.ObjectId)) return this;
        var member = Members.Values.SingleOrDefault(m => m.ObjectId == change.ObjectId);
        if (change.Revision < State.SnapshotRevision)
        {
            // A newer positive snapshot wins on status, but a late suspension can still
            // disprove continuity. Fence every prior path exactly once, including roles.
            if (member?.Status != MembershipStatus.Active || change.Revision < member.ActiveSinceRevision)
                return this;
            var renewed = member with
            {
                ActiveSinceRevision = State.SnapshotRevision, Administrator = false, Generation = Next,
                DepartmentGeneration = Next,
                GroupGenerations = member.GroupGenerations.Keys.ToImmutableDictionary(g => g, _ => Next)
            };
            return new(State with { PolicyRevision = Next }, Members.SetItem(member.Identity.User, renewed));
        }
        var members = Members;
        if (member?.Status == MembershipStatus.Active)
            members = members.SetItem(member.Identity.User, Inactivate(member, MembershipStatus.Suspended));
        return new(State with
        {
            PolicyRevision = Next,
            Suspensions = State.Suspensions.SetItem(change.ObjectId, change.Revision)
        }, members);
    }

    private OrganizationMember Inactivate(OrganizationMember member, MembershipStatus status) => member with
    {
        Status = status, Administrator = false, Generation = Next,
        Department = null, DepartmentGeneration = Next, GroupGenerations = ImmutableDictionary<Guid, long>.Empty
    };

    private OrganizationDirectory Reconcile(ReconcileDirectory snapshot, DateTimeOffset now)
    {
        Require(snapshot.Source == Configuration.Source && snapshot.Revision > 0, "Invalid source or revision.");
        if (snapshot.Revision < State.SnapshotRevision) return this;
        var digest = DirectoryIntent.Digest(snapshot);
        if (snapshot.Revision == State.SnapshotRevision)
        {
            Require(digest == State.SnapshotDigest, "Conflicting revision. Re-read the directory.");
            return this;
        }
        Require(snapshot.ObservedAt <= now && now - snapshot.ObservedAt < Configuration.MaximumAge
            && (State.LastSnapshot is null || snapshot.ObservedAt >= State.LastSnapshot), "Stale snapshot.");
        Require(!snapshot.Pages.IsDefaultOrEmpty && snapshot.Pages.Select((page, i) =>
            page.Source == snapshot.Source && page.Revision == snapshot.Revision
            && page.TotalPages == snapshot.Pages.Length && page.Number == i + 1 && !page.People.IsDefault).All(x => x),
            "Incomplete or inconsistent page sequence.");

        var organization = Configuration.Source.Organization;
        var parents = ValidateTree(organization, snapshot.Departments);
        var previousParents = Departments.ToDictionary(d => d.Id, d => d.Parent);
        var groups = new HashSet<Guid>();
        foreach (var group in snapshot.Groups)
            Require(group.Organization == organization && group.Id != Guid.Empty && ValidId(group.Name)
                && groups.Add(group.Id), "Invalid group.");

        var members = Members.ToBuilder();
        var subjects = Members.Values.ToDictionary(m => m.Identity.Subject, m => m.Identity.User);
        var objects = Members.Values.Where(m => m.ObjectId != null).ToDictionary(m => m.ObjectId!, m => m.Identity.User);
        var seen = new HashSet<UserId>();
        foreach (var person in snapshot.Pages.SelectMany(p => p.People))
        {
            ValidateIdentity(Configuration, person.Identity);
            var user = person.Identity.User;
            Require(ValidId(person.ObjectId) && seen.Add(user)
                && (!subjects.TryGetValue(person.Identity.Subject, out var subjectOwner) || subjectOwner == user)
                && (!objects.TryGetValue(person.ObjectId, out var objectOwner) || objectOwner == user),
                "Duplicate or ambiguous identity.");
            subjects[person.Identity.Subject] = objects[person.ObjectId] = user;
            var prior = Members.GetValueOrDefault(user);
            Require(prior is null || prior.Identity == person.Identity && prior.ObjectId == person.ObjectId,
                "Identity rebinding requires review.");
            Require((person.Department is null || parents.ContainsKey(person.Department.Value))
                && person.Groups.All(groups.Contains) && person.Groups.Distinct().Count() == person.Groups.Length,
                "Invalid directory reference.");

            var active = person.Active && State.Suspensions.GetValueOrDefault(person.ObjectId) < snapshot.Revision;
            var status = active ? MembershipStatus.Active : MembershipStatus.Suspended;
            var continuing = prior?.Status == MembershipStatus.Active && active;
            var generation = prior?.Status == status ? prior.Generation : Next;
            var department = active ? person.Department : null;
            var samePath = continuing && prior!.Department == department
                && SamePath(department, previousParents, parents);
            var edges = active ? person.Groups.ToImmutableDictionary(g => g,
                g => continuing ? prior!.GroupGenerations.GetValueOrDefault(g, Next) : Next)
                : ImmutableDictionary<Guid, long>.Empty;
            members[user] = new(person.Identity, person.ObjectId, status, prior?.LocallySuspended == true,
                continuing && prior!.Administrator, generation, department,
                samePath ? prior!.DepartmentGeneration : Next, edges)
            {
                ActiveSinceRevision = continuing ? prior!.ActiveSinceRevision : snapshot.Revision,
                AdministrationEpoch = continuing ? prior!.AdministrationEpoch : 0
            };
        }
        foreach (var member in Members.Values)
            if (member.ObjectId != null && !seen.Contains(member.Identity.User) && member.Status != MembershipStatus.Removed)
                members[member.Identity.User] = Inactivate(member, MembershipStatus.Removed);
        return new(State with
        {
            PolicyRevision = Next, SnapshotRevision = snapshot.Revision, LastSnapshot = snapshot.ObservedAt,
            SnapshotDigest = digest, Departments = snapshot.Departments, Groups = snapshot.Groups,
            Suspensions = State.Suspensions.Where(x => x.Value >= snapshot.Revision).ToImmutableDictionary()
        }, members.ToImmutable());
    }

    private static Dictionary<Guid, Guid?> ValidateTree(OrganizationId organization, ImmutableArray<Department> departments)
    {
        var parents = new Dictionary<Guid, Guid?>();
        foreach (var dept in departments)
            Require(dept.Organization == organization && dept.Id != Guid.Empty && ValidDepartmentDisplayName(dept.DisplayName)
                && parents.TryAdd(dept.Id, dept.Parent),
                "Invalid department.");
        var done = new HashSet<Guid>();
        foreach (var id in parents.Keys)
        {
            var path = new HashSet<Guid>();
            for (Guid? cursor = id; cursor is { } node && !done.Contains(node); cursor = parents[node])
                Require(parents.ContainsKey(node) && path.Add(node), "Missing parent or department cycle.");
            done.UnionWith(path);
        }
        return parents;
    }

    private static bool SamePath(Guid? cursor, Dictionary<Guid, Guid?> before, Dictionary<Guid, Guid?> after)
    {
        while (cursor is { } id)
        {
            if (before[id] != after[id]) return false;
            cursor = after[id];
        }
        return true;
    }

    internal static bool ValidDepartmentDisplayName(string? value) =>
        value is null || (!string.IsNullOrWhiteSpace(value) && value.Length <= 80
            && value.EnumerateRunes().All(r => r != Rune.ReplacementChar && Rune.GetUnicodeCategory(r)
                is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
                    or UnicodeCategory.ParagraphSeparator)));

    private static bool ValidId(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 256 && !value.Any(char.IsControl);

    private static void ValidateIdentity(DirectoryConfiguration config, LinkedIdentity identity) =>
        Require(identity.User.Value != Guid.Empty && config.Issuer == identity.Issuer && ValidId(identity.Subject),
            "Invalid linked identity.");

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new ArgumentException(message);
    }
}
