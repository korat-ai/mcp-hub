using System.Text.Json;
using Korat.Cloud.Web.Spaces;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Persistence;

namespace Korat.Cloud.Mcp.Space;

// Test composition only. The receiver owns both the context and transaction.
internal sealed class MemberSessionAuthority(IServiceScopeFactory scopes) : IMemberSessionAuthority
{
    public Task<Func<bool>?> CheckAsync(KoratDbContext db, RelaySession session, bool opening, CancellationToken ct) =>
        CheckAsync(db, session, opening, TimeSpan.Zero, ct);

    public Task<Func<bool>?> CheckPublisherAsync(KoratDbContext db, RelaySession session, CancellationToken ct) =>
        CheckAsync(db, session, false, MemberDispatchProtocol.Lifetime, ct);

    private async Task<Func<bool>?> CheckAsync(KoratDbContext db, RelaySession session, bool opening,
        TimeSpan reserve, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var scope = scopes.CreateAsyncScope();
        var publications = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
        try
        {
            return await publications.CheckMemberSessionAsync(db, session, opening, reserve, ct);
        }
        catch (Exception ex) when (ex is SharingRejected or InvalidDataException or JsonException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }
}
