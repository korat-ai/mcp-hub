using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace Korat.Persistence.DirectoryImport;

/// <summary>Use the same bounded SCIM input and transaction for AD, including the subscription write guard.</summary>
internal static class AdScimPages
{
    private const string ListSchema = "urn:ietf:params:scim:api:messages:2.0:ListResponse";
    private const string UserSchema = "urn:ietf:params:scim:schemas:core:2.0:User";
    private const string EnterpriseSchema = "urn:ietf:params:scim:schemas:extension:enterprise:2.0:User";
    private const string GroupSchema = "urn:ietf:params:scim:schemas:core:2.0:Group";

    internal static ApprovedDirectoryExport Create(AdLdifApproval approval, ImmutableArray<ScimAccountLink> accounts,
        List<ScimUser> users, List<ScimGroup> groups, CancellationToken ct)
    {
        var remaining = 64 * 1024 * 1024;
        var userPages = new List<ReadOnlyMemory<byte>>();
        var groupPages = new List<ReadOnlyMemory<byte>>();
        // Emit one explicit empty list when there are no resources. Never split one group's membership.
        for (var offset = 0; offset < Math.Max(1, users.Count); offset += 500)
        {
            int count = Math.Min(500, users.Count - offset);
            userPages.Add(Page(users, offset, count, WriteUser, ref remaining, ct));
        }

        for (var offset = 0; offset < Math.Max(1, groups.Count);)
        {
            int count = 0, edges = 0;
            while (offset + count < groups.Count && count < 128)
            {
                var next = groups[offset + count].Members.Length;
                if (edges + next > 50_000) break;
                edges += next;
                count++;
            }
            if (count == 0 && groups.Count != 0) throw new InvalidDataException("Oversized AD group.");
            groupPages.Add(Page(groups, offset, count, WriteGroup, ref remaining, ct));
            offset += Math.Max(1, count);
        }

        var manifest = new ScimExportManifest(approval.Source, approval.Revision, approval.ObservedAt,
            Hashes(userPages), Hashes(groupPages), accounts, approval.Departments,
            [.. groups.Select(g => g.Id)], [.. approval.RemovedObjectGuids.Select(id => id.ToString("D"))]);
        ct.ThrowIfCancellationRequested();
        return new(approval.OperationId, manifest, userPages, groupPages);
    }

    private static ImmutableArray<string> Hashes(IEnumerable<ReadOnlyMemory<byte>> pages) =>
        [.. pages.Select(page => Convert.ToHexString(SHA256.HashData(page.Span)))];

    private static ReadOnlyMemory<byte> Page<T>(List<T> entries, int start, int count,
        Action<Utf8JsonWriter, T, CancellationToken> write, ref int remaining, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var page = new MemoryStream();
        using (var json = new Utf8JsonWriter(page))
        {
            json.WriteStartObject();
            json.WriteStartArray("schemas");
            json.WriteStringValue(ListSchema);
            json.WriteEndArray();
            json.WriteNumber("totalResults", entries.Count);
            json.WriteNumber("startIndex", start + 1);
            json.WriteNumber("itemsPerPage", count);
            json.WriteStartArray("Resources");
            for (var i = start; i < start + count; i++)
            {
                ct.ThrowIfCancellationRequested();
                json.WriteStartObject();
                write(json, entries[i], ct);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }
        if (page.Length > 4 * 1024 * 1024 || page.Length > remaining)
            throw new InvalidDataException("AD projection exceeds directory import limits.");
        remaining -= (int)page.Length;
        return page.ToArray();
    }

    private static void WriteUser(Utf8JsonWriter json, ScimUser user, CancellationToken _)
    {
        json.WriteStartArray("schemas");
        json.WriteStringValue(UserSchema);
        if (user.Department != null) json.WriteStringValue(EnterpriseSchema);
        json.WriteEndArray();
        json.WriteString("id", user.Id);
        // SCIM requires userName. No display name, sign-in name, email or DN needs to leave this adapter.
        json.WriteString("userName", user.Id);
        json.WriteBoolean("active", user.Active);
        if (user.Department != null)
        {
            json.WriteStartObject(EnterpriseSchema);
            json.WriteString("department", user.Department);
            json.WriteEndObject();
        }
    }

    private static void WriteGroup(Utf8JsonWriter json, ScimGroup group, CancellationToken ct)
    {
        json.WriteStartArray("schemas");
        json.WriteStringValue(GroupSchema);
        json.WriteEndArray();
        json.WriteString("id", group.Id);
        json.WriteString("displayName", group.DisplayName);
        json.WriteStartArray("members");
        foreach (var member in group.Members)
        {
            ct.ThrowIfCancellationRequested();
            json.WriteStartObject();
            json.WriteString("type", "User");
            json.WriteString("value", member);
            json.WriteEndObject();
        }
        json.WriteEndArray();
    }
}
