using System.Security.Cryptography;
using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using static Korat.Persistence.SharingFailure;

namespace Korat.Cloud.Web.Spaces;

internal enum EmployeeActionView { Legacy, SeparateTitles, FieldChanges }

// A cursor only records a position and a fingerprint. It cannot select
// an observation or substitute for authorization or a new live check.
internal sealed record EmployeeActionRequest(IDataProtector Protector, EmployeeActionRequest.Cursor? After, string? Query = null,
    bool ChangesOnly = false, EmployeeActionView View = EmployeeActionView.Legacy)
{
    internal const int MaxBytes = 96 * 1024;
    private const int MaxSearchRequestBytes = 8 * 1024;
    internal sealed record Cursor(string Scope, int Offset);

    internal static bool ReadSeparateTitlesHeader(HttpRequest request)
    {
        if (!request.Headers.TryGetValue("X-Korat-Action-View", out var view)) return false;
        if (view.Count != 1 || view[0] != "2") throw new SharingRejected(Invalid);
        return true;
    }

    // Keep the v2 header for servers that predate field summaries. They can
    // ignore the new header and identify their own projection in the reply.
    internal static EmployeeActionView ReadView(HttpRequest request)
    {
        var titles = ReadSeparateTitlesHeader(request);
        if (!request.Headers.TryGetValue("X-Korat-Action-Fields", out var fields))
            return titles ? EmployeeActionView.SeparateTitles : EmployeeActionView.Legacy;
        if (!titles || fields.Count != 1 || fields[0] != "1") throw new SharingRejected(Invalid);
        return EmployeeActionView.FieldChanges;
    }

    internal static EmployeeActionRequest Parse(IDataProtectionProvider provider, string? after, EmployeeActionView view)
    {
        var protector = provider.CreateProtector(view switch
        {
            EmployeeActionView.Legacy => "Korat.OrganizationSharing.EmployeeActions.v1",
            EmployeeActionView.SeparateTitles => "Korat.OrganizationSharing.EmployeeActions.v2",
            EmployeeActionView.FieldChanges => "Korat.OrganizationSharing.EmployeeActions.v3",
            _ => throw new SharingRejected(Invalid)
        });
        if (after is null) return new(protector, null, View: view);
        if (after.Length is 0 or > 1024) throw new SharingRejected(Invalid);
        try
        {
            var cursor = JsonSerializer.Deserialize<Cursor>(protector.Unprotect(after));
            if (cursor is not { Scope.Length: 64, Offset: > 0 and < 20_000 } ||
                cursor.Offset % EmployeeActionComparisonDto.GetPageSize(view != EmployeeActionView.Legacy) != 0)
                throw new SharingRejected(Invalid);
            return new(protector, cursor, View: view);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            throw new SharingRejected(Invalid);
        }
    }

    internal static async Task<EmployeeActionRequest> ParseSearchAsync(HttpRequest request, IDataProtectionProvider provider,
        EmployeeActionView view, CancellationToken ct)
    {
        if (!request.HasJsonContentType() || request.ContentLength > MaxSearchRequestBytes)
            throw new SharingRejected(Invalid);

        // Bound actual reads too when the request does not declare a length.
        // Parse inside the endpoint after its normal guards, and report only opaque errors.
        var buffer = new byte[MaxSearchRequestBytes + 1];
        var length = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken: ct);
        if (length > MaxSearchRequestBytes) throw new SharingRejected(Invalid);

        try
        {
            using var document = JsonDocument.Parse(buffer.AsMemory(0, length));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new SharingRejected(Invalid);
            string? query = null;
            string? after = null;
            var hasAfter = false;
            var changesOnly = false;
            foreach (var property in root.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "query" when query is null && property.Value.ValueKind == JsonValueKind.String:
                        query = property.Value.GetString()?.Trim();
                        break;
                    case "after" when !hasAfter && property.Value.ValueKind is JsonValueKind.String or JsonValueKind.Null:
                        after = property.Value.GetString();
                        hasAfter = true;
                        break;
                    case "changesOnly" when !changesOnly && property.Value.ValueKind == JsonValueKind.True:
                        changesOnly = true;
                        break;
                    default:
                        throw new SharingRejected(Invalid);
                }
            }
            if ((query is null && !changesOnly) || query is { Length: 0 or > 256 }) throw new SharingRejected(Invalid);
            return Parse(provider, after, view) with { Query = query, ChangesOnly = changesOnly };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new SharingRejected(Invalid);
        }
    }

    internal string Next(string scope, int offset) =>
        Protector.Protect(JsonSerializer.Serialize(new Cursor(scope, offset)));

    // Measure the exact wire representation including the grant, escaping
    // and continuation, before approving the read in the audit transaction.
    internal static byte[] Serialize(Guid accountId, DateTimeOffset checkedAt, DateTimeOffset recheckAt,
        EmployeeGrantDto grant, EmployeeActionListDto actionList, EmployeeActionComparisonDto? comparison)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            new { accountId, checkedAt, recheckAt, grant, actionList, comparison }, JsonSerializerOptions.Web);
        if (bytes.Length > MaxBytes) throw new SharingRejected(Busy);
        return bytes;
    }

    public override string ToString() => nameof(EmployeeActionRequest);
}

internal sealed partial class OrganizationPublications
{
    // Called only in the final authorized repeatable-read snapshot, after
    // both live witnesses matched. Inventory and ordinary detail never load
    // these potentially large fields. Both slots belong to the same row.
    private static async Task<EmployeeActionComparisonDto?> ReadEmployeeActionsAsync(
        KoratDbContext db, SharingActor caller, EmployeeListCheck check, EmployeeActionRequest request,
        CancellationToken ct)
    {
        var candidate = check.Candidate;
        var key = candidate.Key;
        var prior = candidate.PreviousId;
        var includePrevious = prior.HasValue && (candidate.Window is null || candidate.Window.Previous.HasValue);
        var slots = await db.Set<MemberToolObservation>().AsNoTracking()
            .Where(o => o.ActivationId == key.Pin.ActivationId && o.GrantId == key.Pin.GrantId &&
                o.Revision == key.Revision && o.Status == "current" && o.SnapshotId == key.SnapshotId &&
                o.PreviousId == prior)
            .Select(o => new { o.Snapshot, Previous = includePrevious ? o.Previous : null }).SingleOrDefaultAsync(ct);
        if (slots?.Snapshot is null || includePrevious != (slots.Previous is not null) ||
            prior == Guid.Empty || prior == key.SnapshotId || check.ChangeVersion is null) return null;

        // Also bind the bytes. A changed slot under an old ID must not shift
        // page boundaries, even when the version metadata was left intact.
        var scope = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            caller.Identity.User.Value, caller.LoginId, caller.SessionId, candidate, check.ChangeVersion,
            current = SHA256.HashData(slots.Snapshot),
            previous = slots.Previous is null ? null : SHA256.HashData(slots.Previous)
        })));
        if (request.ChangesOnly)
            scope = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { scope, changesOnly = true, query = request.Query })));
        else if (request.Query is { } query)
            scope = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { scope, query })));
        if (request.After is { } after && after.Scope != scope) throw new SharingRejected(Conflict);

        try
        {
            ct.ThrowIfCancellationRequested();
            var current = MemberToolSnapshot.Decode(slots.Snapshot);
            var previous = slots.Previous is null ? null : MemberToolSnapshot.Decode(slots.Previous);
            var page = EmployeeActionComparisonDto.Create(current, previous, request.After?.Offset ?? 0,
                offset => request.Next(scope, offset), request.Query, request.ChangesOnly,
                separateTitles: request.View != EmployeeActionView.Legacy);
            return request.View == EmployeeActionView.FieldChanges ? page.WithFields(current, previous) : page;
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or JsonException)
        {
            // Damaged history is not an absent baseline or a list of removals.
            return null;
        }
    }
}
