using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;

namespace Korat.Persistence.DirectoryImport;

/// <summary>An organization-scoped link established outside the SCIM payload by a trusted identity adapter.</summary>
public sealed record ScimAccountLink(string ObjectId, LinkedIdentity Identity);
public sealed record ScimDepartment(string Value, Guid Id, Guid? Parent)
{
    // A separately approved human-readable name. Value remains the connector's matching key.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DisplayName { get; init; }
}

/// <summary>
/// Approval for a single frozen read. Construct this in a trusted connector independently of the
/// pages. Never bind this type to an HTTP body. Counts or page hashes alone cannot establish
/// identity, authority to remove a member, or the consistency of paged live queries.
/// </summary>
public sealed record ScimExportManifest(
    DirectorySource Source, long Revision, DateTimeOffset ObservedAt,
    ImmutableArray<string> UserPageSha256, ImmutableArray<string> GroupPageSha256,
    ImmutableArray<ScimAccountLink> Accounts, ImmutableArray<ScimDepartment> Departments,
    ImmutableArray<string> GroupIds, ImmutableArray<string> RemovedObjectIds);

/// <summary>Imports complete, pre-approved SCIM exports. Does not register accounts, roles or grants.</summary>
public sealed class ScimDirectoryImporter
{
    private const int MaxPages = 4096;
    private const int MaxPageBytes = 4 * 1024 * 1024;
    private const int MaxExportBytes = 64 * 1024 * 1024;
    private readonly EfOrganizationDirectory _directory;
    private readonly DirectoryConfiguration _configuration;

    public ScimDirectoryImporter(EfOrganizationDirectory directory, DirectoryConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(configuration);
        Require(ValidSource(configuration.Source) && ValidKey(configuration.Issuer) && configuration.MaximumAge > TimeSpan.Zero,
            "Invalid directory configuration.");
        _directory = directory;
        _configuration = configuration;
    }

    internal DirectorySource Source => _configuration.Source;

    public Task<long> ApplyAsync(Guid operationId, ScimExportManifest manifest,
        IReadOnlyList<ReadOnlyMemory<byte>> userPages, IReadOnlyList<ReadOnlyMemory<byte>> groupPages,
        CancellationToken ct = default) =>
        ApplyCoreAsync(operationId, manifest, userPages, groupPages, null, ct);

    internal Task<long> ApplyScheduledAsync(ApprovedDirectoryExport export, DirectoryWriteGuard guard, CancellationToken ct) =>
        ApplyCoreAsync(export.OperationId, export.Manifest, export.UserPages, export.GroupPages, guard, ct);

    private Task<long> ApplyCoreAsync(Guid operationId, ScimExportManifest manifest,
        IReadOnlyList<ReadOnlyMemory<byte>> userPages, IReadOnlyList<ReadOnlyMemory<byte>> groupPages,
        DirectoryWriteGuard? guard, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(manifest);
        Require(manifest.Source == _configuration.Source && manifest.Revision > 0, "Wrong source or revision.");
        Require(manifest.ObservedAt != default, "Missing directory observation time.");
        Require(!manifest.Accounts.IsDefault && manifest.Accounts.Length <= 50_000
            && !manifest.Departments.IsDefault && manifest.Departments.Length <= 10_000
            && !manifest.GroupIds.IsDefault && manifest.GroupIds.Length <= 10_000
            && !manifest.RemovedObjectIds.IsDefault && manifest.RemovedObjectIds.Length <= 50_000
            && (!manifest.Accounts.IsEmpty || !manifest.RemovedObjectIds.IsEmpty),
            "Missing or oversized directory mapping.");

        var budget = MaxExportBytes;
        var users = ScimPageReader.ReadUsers(Snapshot(userPages, manifest.UserPageSha256, ref budget, ct), ct);
        var groups = ScimPageReader.ReadGroups(Snapshot(groupPages, manifest.GroupPageSha256, ref budget, ct), ct);
        var change = Project(manifest, users, groups, ct);
        ct.ThrowIfCancellationRequested();
        return _directory.ApplyImportAsync(operationId, _configuration, change,
            [.. manifest.RemovedObjectIds.Order(StringComparer.Ordinal)], ct, guard);
    }

    /// <summary>Apply an independently authenticated suspension even if a full export cannot be obtained.</summary>
    public Task<long> SuspendAsync(Guid operationId, SuspendDirectoryObject suspension, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(suspension);
        Require(suspension.Source == _configuration.Source && suspension.Revision > 0 && ValidKey(suspension.ObjectId),
            "Invalid suspension.");
        return _directory.ApplyImportAsync(operationId, _configuration, suspension, [], ct);
    }

    private static ReadOnlyMemory<byte>[] Snapshot(IReadOnlyList<ReadOnlyMemory<byte>> input,
        ImmutableArray<string> hashes, ref int remaining, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        Require(!hashes.IsDefaultOrEmpty && hashes.Length <= MaxPages && input.Count == hashes.Length,
            "Incomplete directory export.");
        var pages = new ReadOnlyMemory<byte>[hashes.Length];
        for (var i = 0; i < pages.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var page = input[i];
            Require(page.Length is > 0 and <= MaxPageBytes && page.Length <= remaining, "Invalid directory export size.");
            remaining -= page.Length;
            // The caller may reuse a page buffer. Parse exactly the bytes whose digest matched.
            var copy = page.ToArray();
            Require(string.Equals(Convert.ToHexString(SHA256.HashData(copy)), hashes[i], StringComparison.OrdinalIgnoreCase),
                "Directory page does not match the approved read.");
            pages[i] = copy;
        }
        return pages;
    }

    private ReconcileDirectory Project(ScimExportManifest manifest, ImmutableArray<ScimUser> users,
        ImmutableArray<ScimGroup> groups, CancellationToken ct)
    {
        var source = manifest.Source;
        var organization = source.Organization;
        var accounts = new Dictionary<string, LinkedIdentity>(StringComparer.Ordinal);
        var subjects = new HashSet<string>(StringComparer.Ordinal);
        var accountIds = new HashSet<UserId>();
        foreach (var link in manifest.Accounts)
        {
            ct.ThrowIfCancellationRequested();
            Require(link?.Identity is { } identity && ValidKey(link.ObjectId) &&
                identity.Issuer == _configuration.Issuer && ValidKey(identity.Subject) &&
                identity.User.Value != Guid.Empty && subjects.Add(identity.Subject) &&
                accountIds.Add(identity.User) && accounts.TryAdd(link.ObjectId, identity),
                "Invalid or ambiguous directory link.");
        }

        var removed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in manifest.RemovedObjectIds)
            Require(ValidKey(id) && !accounts.ContainsKey(id) && removed.Add(id), "Invalid removal approval.");

        var departments = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var department in manifest.Departments)
            Require(department is not null && ValidKey(department.Value)
                && OrganizationDirectory.ValidDepartmentDisplayName(department.DisplayName)
                && departments.TryAdd(department.Value, department.Id),
                "Invalid department mapping.");

        var expectedGroups = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in manifest.GroupIds)
            Require(ValidKey(id) && !accounts.ContainsKey(id) && !removed.Contains(id) && expectedGroups.Add(id),
                "Invalid group mapping.");
        var directoryGroups = new List<DirectoryGroup>(groups.Length);
        var memberships = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();
            Require(expectedGroups.Remove(group.Id), "Unapproved directory group.");
            var id = GroupId(source, group.Id);
            directoryGroups.Add(new(organization, id, group.DisplayName));
            foreach (var person in group.Members)
            {
                Require(accounts.ContainsKey(person), "Unresolved directory group member.");
                if (!memberships.TryGetValue(person, out var edges))
                    memberships.Add(person, edges = []);
                edges.Add(id);
            }
        }
        Require(expectedGroups.Count == 0, "Missing directory group.");

        var people = new List<DirectoryPerson>(users.Length);
        foreach (var person in users)
        {
            ct.ThrowIfCancellationRequested();
            if (!accounts.Remove(person.Id, out var identity))
                throw new InvalidDataException("Unlinked directory user.");
            Guid? department = null;
            if (person.Department is { } value)
            {
                Require(departments.TryGetValue(value, out var id), "Unmapped department.");
                department = id;
            }
            var edges = memberships.GetValueOrDefault(person.Id);
            people.Add(new(person.Id, identity, department, edges is null ? [] : [.. edges.Order()], person.Active));
        }
        Require(accounts.Count == 0, "Missing directory user.");

        // The domain compares snapshot digests for replays. A different page boundary or order
        // must not turn identical membership into a conflicting revision.
        return new(source, manifest.Revision, manifest.ObservedAt.ToUniversalTime(),
            [.. manifest.Departments.OrderBy(d => d.Id).Select(d => new Department(organization, d.Id, d.Parent)
                { DisplayName = d.DisplayName })],
            [.. directoryGroups.OrderBy(g => g.Id)],
            [new DirectoryPage(source, manifest.Revision, 1, 1, [.. people.OrderBy(p => p.ObjectId, StringComparer.Ordinal)])]);
    }

    // Group display names are mutable. The connector and object ID identify a group within an organization.
    public static Guid GroupId(DirectorySource source, string objectId)
    {
        Require(ValidSource(source) && ValidKey(objectId), "Invalid group identity.");
        var key = $"scim/group/v1/{source.Organization.Value:N}/{source.Connector:N}/{objectId}";
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16), bigEndian: true);
    }

    private static bool ValidSource(DirectorySource source) =>
        source is not null && source.Organization.Value != Guid.Empty && source.Connector != Guid.Empty;

    private static bool ValidKey(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 256 && !value.Any(char.IsControl) &&
        value.EnumerateRunes().All(r => r != Rune.ReplacementChar);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
