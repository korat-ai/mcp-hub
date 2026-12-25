using System.Data;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal sealed record RemovalSummary(Guid AssignmentId, string? RecipientName, DateTimeOffset ClosedAt,
    string Status, int IssuanceCount, int ServiceCount, DateTimeOffset? CompletedAt);
internal sealed record RemovalEntry(string? ServiceName, string? ClientName, DateTimeOffset IssuedAt,
    string Status, DateTimeOffset? CheckedAt, DateTimeOffset? CompletedAt, string? Reason);
internal sealed record RemovalList(RemovalSummary[] Items, Guid? Next);
internal sealed record RemovalDetails(RemovalSummary Summary, RemovalEntry[] Items, Guid? Next);

internal sealed partial class OrganizationPublications
{
    private const int RemovalPageSize = 20;

    internal async Task<IResult> ReadRemovalHistoryAsync(SharingActor caller, Guid organizationId,
        string spaceId, Guid bindingId, Guid? assignmentId, Guid? after, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var assignments = await sharing.ReadRemovalsAsync(db, caller, organizationId, spaceId, bindingId,
            assignmentId, after, RemovalPageSize + 1, ct);
        if (assignmentId.HasValue && assignments.Count == 0) throw new SharingRejected(SharingFailure.Unavailable);
        var page = assignments.Take(RemovalPageSize).ToArray();
        var issues = RemovalIssuances(db, bindingId, page.Select(i => i.Id).ToArray());

        // Never infer completion from the visible detail page. Include old versions,
        // independently retired approvals and even work with no remaining queue row.
        var totals = await issues.GroupBy(x => x.AssignmentId).Select(g => new
        {
            Id = g.Key,
            Count = g.Count(x => x.Linked),
            Services = g.Where(x => x.Linked).Select(x => x.ServerId).Distinct().Count(),
            Missing = g.Any(x => !x.Linked || !x.Reviewed || x.HistoryGap),
            Pending = g.Any(x => x.CompletedAt == null),
            Last = g.Max(x => x.CompletedAt)
        }).ToDictionaryAsync(g => g.Id, ct);
        var summaries = page.Select(i =>
        {
            var total = totals.GetValueOrDefault(i.Id);
            var status = total is null ? (i.Accepted ? "no_grants" : "cancelled")
                : !i.Accepted || total.Missing ? "incomplete" : total.Pending ? "pending" : "completed";
            return new RemovalSummary(i.Id, i.RecipientName, i.ClosedAt, status, total?.Count ?? 0,
                total?.Services ?? 0, status == "completed" ? total?.Last : null);
        }).ToArray();

        var result = assignmentId.HasValue
            ? Results.Ok(await RemovalEntriesAsync(db, summaries.Single(), issues, after, ct))
            : Results.Ok(new RemovalList(summaries, assignments.Count > page.Length ? page[^1].Id : null));
        await sharing.ValidatePublicationCallerAsync(db, caller, false, ct);
        await tx.CommitAsync(ct);
        if (caller.ProofExpiresAt <= clock.GetUtcNow()) throw new SharingRejected(SharingFailure.Unauthenticated);
        return result;
    }

    private static async Task<RemovalDetails> RemovalEntriesAsync(KoratDbContext db, RemovalSummary summary,
        IQueryable<RemovalIssuance> all, Guid? after, CancellationToken ct)
    {
        // An inconsistent link contributes a gap, never a label or timestamp
        // from a different person. The cursor is an original scoped request.
        var rows = all.Where(x => x.Linked);
        if (after is { } cursor)
        {
            var position = await rows.Where(x => x.RequestId == cursor).SingleOrDefaultAsync(ct)
                ?? throw new SharingRejected(SharingFailure.Unavailable);
            rows = rows.Where(x => x.IssuedAt < position.IssuedAt ||
                x.IssuedAt == position.IssuedAt && x.ActivationId.CompareTo(position.ActivationId) < 0);
        }
        var slice = await rows.OrderByDescending(x => x.IssuedAt).ThenByDescending(x => x.ActivationId)
            .Take(RemovalPageSize + 1).ToArrayAsync(ct);
        var page = slice.Take(RemovalPageSize).ToArray();
        if (page.Length == 0) return new(summary, [], null);

        var ids = page.Select(i => i.RequestId).ToArray();
        var requests = await db.Set<MemberServiceRequest>().AsNoTracking()
            .Where(r => ids.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        // A previous change to a registration is irreversible even when a later
        // edit restores its old identifiers. Never give it a replacement label.
        var registrationIds = requests.Values.Where(x => x.RegistrationInvalidatedAt == null)
            .Select(x => x.ApplicationId).Distinct().ToArray();
        var applications = await RegistrationsAsync(db, registrationIds, ct);
        var entries = page.Select(x =>
        {
            var request = requests[x.RequestId];
            var client = x.Reviewed && request.RegistrationInvalidatedAt == null &&
                applications.TryGetValue(request.ApplicationId, out var app) && app.Matches(request, out _)
                ? EfOrganizationSharing.DisplayLabel(app.DisplayName, request.ClientId) : null;
            var service = x.Reviewed ? EfOrganizationSharing.DisplayLabel(x.ServiceName, x.ServerId) : null;
            var missing = !x.Reviewed || x.HistoryGap;
            var final = missing ? null : x.CompletedAt;
            return new RemovalEntry(service, client, x.IssuedAt,
                missing ? "incomplete" : final is null ? "pending" : "completed",
                final ?? x.CheckedAt, final, final.HasValue ? null : x.Reason ?? (missing ? "history" : null));
        }).ToArray();
        return new(summary, entries, slice.Length > page.Length ? page[^1].RequestId : null);
    }
}
