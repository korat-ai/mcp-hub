using System.Collections.Immutable;
using System.Security.Cryptography;
using Korat.Domain.Organizations;

namespace Korat.Persistence.DirectoryImport;

public sealed record AdLdifAccount(Guid ObjectGuid, LinkedIdentity Identity, bool HasDepartment);
public sealed record AdLdifGroup(Guid ObjectGuid, int DirectMemberCount);

/// <summary>
/// Approval for one frozen AD export. A trusted producer attests to the complete projection,
/// including omitted optional values. Obtain this separately from the LDIF and preserve it on retry.
/// </summary>
public sealed record AdLdifApproval(Guid OperationId, DirectorySource Source, long Revision,
    DateTimeOffset ObservedAt, string ContentSha256, ImmutableArray<AdLdifAccount> Accounts,
    ImmutableArray<ScimDepartment> Departments, ImmutableArray<AdLdifGroup> Groups,
    ImmutableArray<Guid> RemovedObjectGuids);

/// <summary>
/// Converts one approved LDIF content export to the same input for manual and scheduled SCIM imports.
/// The host authenticates the producer, binds the export to this source and supplies a fresh stream
/// at its beginning. This adapter owns the returned stream and never opens a path from directory data.
/// </summary>
public sealed class AdLdifExportSource : IApprovedDirectoryExportSource
{
    private const int MaxBytes = 64 * 1024 * 1024;
    private readonly DirectorySource _source;
    private readonly Func<CancellationToken, Task<AdLdifApproval?>> _next;
    private readonly Func<AdLdifApproval, CancellationToken, Task<Stream>> _open;

    public AdLdifExportSource(DirectorySource source, Func<CancellationToken, Task<AdLdifApproval?>> next,
        Func<AdLdifApproval, CancellationToken, Task<Stream>> open)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(open);
        if (source.Organization.Value == Guid.Empty || source.Connector == Guid.Empty)
            throw new ArgumentException("Invalid directory source.", nameof(source));
        _source = source;
        _next = next;
        _open = open;
    }

    public async Task<ApprovedDirectoryExport?> ReadAsync(DirectorySource source, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Require(source == _source, "Unexpected directory source.");
        var approval = await FromProducerAsync(() => _next(ct), ct);
        ct.ThrowIfCancellationRequested();
        if (approval is null) return null;

        Require(approval.Source == _source && approval.OperationId != Guid.Empty && approval.Revision > 0
            && approval.ObservedAt != default && approval.ContentSha256 is { Length: 64 }
            && approval.ContentSha256.All(char.IsAsciiHexDigit), "Invalid LDIF approval.");
        Require(!approval.Accounts.IsDefault && approval.Accounts.Length <= 50_000
            && !approval.Departments.IsDefault && approval.Departments.Length <= 10_000
            && !approval.Groups.IsDefault && approval.Groups.Length <= 10_000
            && !approval.RemovedObjectGuids.IsDefault && approval.RemovedObjectGuids.Length <= 50_000
            && (!approval.Accounts.IsEmpty || !approval.RemovedObjectGuids.IsEmpty), "Invalid AD inventory.");

        var frozen = await FromProducerAsync(() => ReadFrozenAsync(approval, ct), ct);
        ct.ThrowIfCancellationRequested();
        Require(Convert.ToHexString(SHA256.HashData(frozen.Span)).Equals(
            approval.ContentSha256, StringComparison.OrdinalIgnoreCase), "LDIF does not match the approved export.");
        var entries = AdLdifReader.Read(frozen, ct);
        return Project(approval, entries, ct);
    }

    // A producer exception (including stream disposal) can contain directory data or local paths.
    // The manual import path must be safe to report even outside the automation job.
    private static async Task<T> FromProducerAsync<T>(Func<Task<T>> receive, CancellationToken ct)
    {
        try
        {
            return await receive();
        }
        catch (Exception error)
        {
            ct.ThrowIfCancellationRequested();
            if (error is InvalidDataException)
                throw new InvalidDataException("Invalid AD export stream.");
            throw new IOException("AD export source unavailable.");
        }
    }

    private async Task<ReadOnlyMemory<byte>> ReadFrozenAsync(AdLdifApproval approval, CancellationToken ct)
    {
        await using var stream = await _open(approval, ct);
        if (stream is null || !stream.CanRead) throw new InvalidDataException("Missing LDIF stream.");
        using var copy = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            // Read at most one extra byte, including when the stream cannot report Length.
            var size = Math.Min(buffer.Length, MaxBytes - (int)copy.Length + 1);
            var read = await stream.ReadAsync(buffer.AsMemory(0, size), ct);
            if (read == 0) break;
            Require(read > 0 && read <= size && copy.Length + read <= MaxBytes, "Invalid LDIF size.");
            copy.Write(buffer, 0, read);
        }
        Require(copy.Length > 0, "Empty LDIF stream.");
        return copy.GetBuffer().AsMemory(0, (int)copy.Length);
    }

    private static ApprovedDirectoryExport Project(AdLdifApproval approval, IReadOnlyList<AdLdifEntry> entries,
        CancellationToken ct)
    {
        Require(entries.Count == approval.Accounts.Length + approval.Groups.Length, "Incomplete AD inventory.");
        var objects = new Dictionary<Guid, AdLdifEntry>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            Require(entry.ObjectGuid != Guid.Empty && objects.TryAdd(entry.ObjectGuid, entry)
                && names.Add(entry.DistinguishedName), "Ambiguous directory object.");
        }

        var removed = new HashSet<Guid>();
        foreach (var id in approval.RemovedObjectGuids)
            Require(id != Guid.Empty && !objects.ContainsKey(id) && removed.Add(id), "Invalid removal approval.");

        var accounts = ImmutableArray.CreateBuilder<ScimAccountLink>(approval.Accounts.Length);
        var users = new List<ScimUser>(approval.Accounts.Length);
        // Use the exact DN only for direct memberships within this read. A rename never changes the key.
        var userKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var link in approval.Accounts)
        {
            ct.ThrowIfCancellationRequested();
            if (link?.Identity is null || !objects.Remove(link.ObjectGuid, out var entry)
                || entry.Active is not bool active || link.HasDepartment != (entry.Department is not null))
                throw new InvalidDataException("Missing, ambiguous or incomplete AD account.");
            var id = Key(entry.ObjectGuid);
            userKeys.Add(entry.DistinguishedName, id);
            accounts.Add(new(id, link.Identity));
            users.Add(new(id, active, entry.Department));
        }

        var groups = new List<ScimGroup>(approval.Groups.Length);
        foreach (var group in approval.Groups)
        {
            ct.ThrowIfCancellationRequested();
            if (group is null || !objects.Remove(group.ObjectGuid, out var entry)
                || entry.GroupName is null || group.DirectMemberCount != entry.Members.Length)
                throw new InvalidDataException("Missing, ambiguous or incomplete AD group.");
            var members = new HashSet<string>(StringComparer.Ordinal);
            foreach (var dn in entry.Members)
            {
                ct.ThrowIfCancellationRequested();
                Require(userKeys.TryGetValue(dn, out var user) && members.Add(user),
                    "AD groups require unique direct members from this export.");
            }
            groups.Add(new(Key(entry.ObjectGuid), entry.GroupName, [.. members.Order(StringComparer.Ordinal)]));
        }
        Require(objects.Count == 0, "Unexpected directory entries.");
        users.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        groups.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        return AdScimPages.Create(approval, accounts.MoveToImmutable(), users, groups, ct);
    }

    private static string Key(Guid id) => id.ToString("D");

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }
}
