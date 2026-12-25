using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Korat.Domain.Auth;

namespace Korat.Domain.Organizations;

// Internal control-plane inputs. Only a trusted adapter can establish the link between a
// verified SSO subject and an existing account. Never bind these records from an HTTP body.
public readonly record struct OrganizationId(Guid Value)
{
    public static OrganizationId New() => new(Guid.NewGuid());
}

public sealed record DirectorySource(OrganizationId Organization, Guid Connector);
public sealed record DirectoryConfiguration(DirectorySource Source, string Issuer, TimeSpan MaximumAge);
public sealed record LinkedIdentity(UserId User, string Issuer, string Subject);
public sealed record OrganizationSession(OrganizationId Organization, UserId User, long Generation);

public sealed record Department(OrganizationId Organization, Guid Id, Guid? Parent)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DisplayName { get; init; }
}
public sealed record DirectoryGroup(OrganizationId Organization, Guid Id, string Name);
public sealed record DirectoryPerson(
    string ObjectId, LinkedIdentity Identity, Guid? Department, ImmutableArray<Guid> Groups, bool Active);

// One monotonic, connector-wide watermark per authoritative snapshot. Adapters without
// comparable revisions must re-read the authoritative source before submitting changes.
public sealed record DirectoryPage(
    DirectorySource Source, long Revision, int Number, int TotalPages, ImmutableArray<DirectoryPerson> People);

public abstract record DirectoryChange(OrganizationId Organization);

/// <summary>
/// The adapter must issue a strictly increasing connector-wide revision for every authoritative
/// read, even if the provider's version is unchanged. All pages share that revision and it must
/// be ordered against suspension events. Reusing a revision with a new ObservedAt conflicts.
/// An exact replay is idempotent and never refreshes the freshness interval.
/// </summary>
public sealed record ReconcileDirectory(
    DirectorySource Source, long Revision, DateTimeOffset ObservedAt,
    ImmutableArray<Department> Departments, ImmutableArray<DirectoryGroup> Groups,
    ImmutableArray<DirectoryPage> Pages) : DirectoryChange(Source.Organization);

// Send this independently of a reconciliation, even if a later page cannot be fetched.
public sealed record SuspendDirectoryObject(DirectorySource Source, long Revision, string ObjectId)
    : DirectoryChange(Source.Organization);

public sealed record SetLocalSuspension(OrganizationSession Actor, UserId Target, long TargetGeneration, bool Suspended)
    : DirectoryChange(Actor.Organization);

public sealed record SetAdministrator(OrganizationSession Actor, UserId Target, long TargetGeneration, bool Enabled)
    : DirectoryChange(Actor.Organization);

// The replacement must have its own verified local link. A directory-managed identity
// cannot be relabeled as local to bypass the connector's suspensions or freshness checks.
public sealed record TransferLocalAdministration(OrganizationSession Actor, LinkedIdentity Replacement)
    : DirectoryChange(Actor.Organization);

public enum MembershipStatus { Removed, Suspended, Active }

public sealed record OrganizationMember(
    LinkedIdentity Identity, string? ObjectId, MembershipStatus Status, bool LocallySuspended,
    bool Administrator, long Generation, Guid? Department, long DepartmentGeneration,
    ImmutableDictionary<Guid, long> GroupGenerations)
{
    // Earliest snapshot known to belong to this continuous activation. Persisted in
    // MemberJson. Older records default to zero, conservatively fencing uncertain history.
    public long ActiveSinceRevision { get; init; }

    // An administrator may lose and regain authority without losing ordinary data access.
    public long AdministrationEpoch { get; init; }

    public bool IsActive => Status == MembershipStatus.Active && !LocallySuspended;
}

// This check is necessary for organization access. It never conveys any Space or MCP permission.
public interface IOrganizationMembershipReader
{
    Task<OrganizationMember?> ResolveAsync(OrganizationSession session, CancellationToken ct = default);
}
