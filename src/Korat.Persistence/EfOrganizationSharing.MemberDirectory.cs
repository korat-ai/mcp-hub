using Korat.Domain.Organizations;
using Korat.Persistence.DirectoryImport;
using static Korat.Persistence.SharingFailure;

namespace Korat.Persistence;

public sealed record MemberDirectoryEntry(Guid Id, string? Name);

public sealed record MemberDirectoryPage(DateTimeOffset ObservedAt, DateTimeOffset ValidUntil,
    int DepartmentCount, int GroupCount, int Offset,
    IReadOnlyList<MemberDirectoryEntry> Departments, IReadOnlyList<MemberDirectoryEntry> Groups);

public sealed partial class EfOrganizationSharing
{
    private const int DirectoryPageSize = 32;

    private static MemberDirectoryPage DirectoryPageFor(OrganizationDirectory directory, OrganizationMember member,
        DateTimeOffset now, int offset)
    {
        var state = directory.State;
        // A recent timestamp alone cannot establish an accepted export. A
        // superseding suspension also wins over an inconsistent member copy.
        if (state.SnapshotRevision <= 0 || state.SnapshotDigest is not { Length: 64 } digest ||
            !digest.All(char.IsAsciiHexDigitUpper) || member.ObjectId is null ||
            state.Suspensions.GetValueOrDefault(member.ObjectId) >= state.SnapshotRevision ||
            SharingDirectoryStatus.Read(directory, now, null)?.Snapshot is not { State: "current" } snapshot ||
            directory.Departments.IsDefault || directory.Groups.IsDefault || member.GroupGenerations is null ||
            member.DepartmentGeneration <= 0 || member.DepartmentGeneration > state.PolicyRevision ||
            member.GroupGenerations.Values.Any(g => g <= 0 || g > state.PolicyRevision))
            throw new SharingRejected(Unavailable);

        var source = directory.Configuration.Source;
        // Restore only loads the caller and the target. Reject broken references
        // in the persisted snapshot rather than presenting partial membership.
        var byId = new Dictionary<Guid, Department>();
        foreach (var entry in directory.Departments)
            if (entry is null || entry.Organization != source.Organization || entry.Id == Guid.Empty ||
                !byId.TryAdd(entry.Id, entry))
                throw new SharingRejected(Unavailable);

        var path = new List<Department>();
        for (var cursor = member.Department; cursor is { } id;)
        {
            // Removing visited entries also bounds traversal of a corrupted cycle.
            if (!byId.Remove(id, out var node)) throw new SharingRejected(Unavailable);
            path.Add(node);
            cursor = node.Parent;
        }
        path.Reverse();

        var direct = new Dictionary<Guid, DirectoryGroup>();
        foreach (var group in directory.Groups)
        {
            if (group is null || group.Organization != source.Organization || group.Id == Guid.Empty)
                throw new SharingRejected(Unavailable);
            if (member.GroupGenerations.ContainsKey(group.Id) && !direct.TryAdd(group.Id, group))
                throw new SharingRejected(Unavailable);
        }
        if (direct.Count != member.GroupGenerations.Count) throw new SharingRejected(Unavailable);
        if (offset != 0 && offset >= Math.Max(path.Count, direct.Count)) throw new SharingRejected(Conflict);

        string? Label(string? name, Guid? groupId = null)
        {
            // Only approved labels are display inputs. Never fall back to an
            // identity, external key or distinguished name when a label is absent.
            if (name is null || !OrganizationDirectory.ValidDepartmentDisplayName(name) ||
                DisplayLabel(name, member.Identity.Subject) is not { } text ||
                string.Equals(text, member.ObjectId?.Trim(), StringComparison.OrdinalIgnoreCase) ||
                text.Contains('=') || text.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ||
                Uri.IsWellFormedUriString(text, UriKind.Absolute) ||
                (groupId is { } id && (ScimDirectoryImporter.GroupId(source, text) == id ||
                    (name != text && ScimDirectoryImporter.GroupId(source, name) == id))))
                return null;
            return text;
        }

        return new(snapshot.ObservedAt, snapshot.ValidUntil, path.Count, direct.Count, offset,
            path.Skip(offset).Take(DirectoryPageSize)
                .Select(d => new MemberDirectoryEntry(d.Id, Label(d.DisplayName))).ToArray(),
            direct.Keys.Order().Skip(offset).Take(DirectoryPageSize)
                .Select(id => new MemberDirectoryEntry(id, Label(direct[id].Name, id))).ToArray());
    }
}
