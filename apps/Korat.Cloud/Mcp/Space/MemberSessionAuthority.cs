using System.Text.Json;
using Korat.Cloud.Web.Spaces;
using Korat.Domain.Entities;
using Korat.Persistence;

namespace Korat.Cloud.Mcp.Space;

// Test composition only. The receiver owns both the context and transaction.
internal sealed class MemberSessionAuthority(IServiceScopeFactory scopes) : IMemberSessionAuthority
{
    public async Task<Func<bool>?> CheckAsync(KoratDbContext db, RelaySession session, bool opening, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var scope = scopes.CreateAsyncScope();
        var publications = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
        try
        {
            return await publications.CheckMemberSessionAsync(db, session, opening, ct);
        }
        catch (Exception ex) when (ex is SharingRejected or InvalidDataException or JsonException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }
}
