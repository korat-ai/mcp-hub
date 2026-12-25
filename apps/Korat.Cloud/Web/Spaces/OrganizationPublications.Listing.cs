using System.Data;
using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal sealed record PublicationListingDto(Guid AccountId, Guid Id, string Name, string SpaceName,
    string OrganizationName, string Mode, Guid Revision, DateTimeOffset ApprovedAt)
{
    public PublicationItemDto ToItem() => new(Id, SpaceName, Name, Mode);
}

// One operation's eligibility, never a client authorization. Keep the login,
// exact assignment, server identity and digest out of the browser projection.
internal sealed record RecipientPublication(SpaceAssignment Assignment, Guid LoginId, ReviewedPublication Review,
    PublicationListingDto Listing, string? AccountName, Guid SourceRevision, Guid ExecutionBinding,
    Guid OwnerId = default, string? OwnerName = null)
{
    public override string ToString() => nameof(RecipientPublication);
}

internal sealed partial class OrganizationPublications
{
    // A read-only estimate of publications which still qualify, independent of
    // whether a recipient ever connected an application or used the service.
    internal static async Task<IReadOnlySet<Guid>> CurrentForMemberImpactAsync(KoratDbContext db,
        PublicationScope scope, IReadOnlyList<OrganizationPublication> candidates, TimeProvider clock, CancellationToken ct)
    {
        var ids = candidates.Select(p => p.ServerId).Distinct().ToArray();
        var sources = await CatalogSourcesAsync(db, scope, ids, ct);
        var current = new HashSet<Guid>();
        foreach (var row in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var source = sources.GetValueOrDefault(row.ServerId);
            var authority = PublicationAuthority.TryCreate(scope, row, source, clock);
            if (authority is not null && await authority.CountsTowardImpactAsync(ct))
                current.Add(row.Id);
        }
        return current;
    }

    internal async Task<RecipientPublication?> ResolveRecipientAsync(SharingActor caller, Guid id, CancellationToken ct) =>
        (await ResolveListingAsync(caller, id, null, ct)).Resource;

    internal async Task<(RecipientPublication? Resource, CodexWorkProfileDto? CodexProfile)> ResolveListingAsync(
        SharingActor caller, Guid id, string? codexEndpoint, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await sharing.ValidatePublicationCallerAsync(db, caller, false, ct);
        var row = await db.Set<OrganizationPublication>().AsNoTracking().SingleOrDefaultAsync(p =>
            p.Id == id && p.RecipientId == caller.Identity.User.Value && p.Approved == true &&
            p.WithdrawnAt == null && p.InvalidatedAt == null, ct);
        if (row is null) return (null, null);

        var scope = await sharing.PublicationScopeAsync(db, caller, row.BindingId, false, ct);
        if (scope is null) return (null, null);
        var sources = await CatalogSourcesAsync(db, scope, [row.ServerId], ct);
        var authority = PublicationAuthority.TryCreate(scope, row, sources.GetValueOrDefault(row.ServerId), clock);
        if (authority is null) return (null, null);
        var resource = await authority.ForRecipientAsync(caller, ct);
        var profile = resource is null || codexEndpoint is null ? null :
            await SelectCodexProfileAsync(db, caller, authority, resource, codexEndpoint, ct);
        await sharing.ValidatePublicationCallerAsync(db, caller, false, ct);
        await tx.CommitAsync(ct);

        // Clock deadlines can pass during the final database round trips.
        var now = clock.GetUtcNow();
        if (caller.ProofExpiresAt <= now) throw new SharingRejected(SharingFailure.Unauthenticated);
        return authority.IsCurrent(now) ? (resource, profile?.IsCurrent(now) == true ? profile.Profile : null) : (null, null);
    }
}
