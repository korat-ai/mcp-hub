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
    internal async Task<RecipientPublication?> ResolveRecipientAsync(SharingActor caller, Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await sharing.ValidatePublicationCallerAsync(db, caller, false, ct);
        var row = await db.Set<OrganizationPublication>().AsNoTracking().SingleOrDefaultAsync(p =>
            p.Id == id && p.RecipientId == caller.Identity.User.Value && p.Approved == true &&
            p.WithdrawnAt == null && p.InvalidatedAt == null, ct);
        if (row is null) return null;

        var scope = await sharing.PublicationScopeAsync(db, caller, row.BindingId, false, ct);
        if (scope is null) return null;
        var sources = await CatalogSourcesAsync(db, scope, [row.ServerId], ct);
        var authority = PublicationAuthority.TryCreate(scope, row, sources.GetValueOrDefault(row.ServerId), clock);
        if (authority is null) return null;
        var resource = await authority.ForRecipientAsync(caller, ct);
        await sharing.ValidatePublicationCallerAsync(db, caller, false, ct);
        await tx.CommitAsync(ct);

        // Clock deadlines can pass during the final database round trips.
        if (caller.ProofExpiresAt <= clock.GetUtcNow()) throw new SharingRejected(SharingFailure.Unauthenticated);
        return authority.IsCurrent() ? resource : null;
    }
}
