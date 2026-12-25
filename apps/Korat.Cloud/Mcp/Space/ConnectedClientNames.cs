using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore.Models;

namespace Korat.Cloud.Mcp.Space;

/// <summary>
/// The names that OAuth MCP clients registered with, by the consumer identity the hub derived
/// for them. A client that only asked for access has no consumer record yet, so the name comes
/// from the owner's consents. Informational: the client chose it, and nothing is authorized by it.
/// </summary>
public sealed class ConnectedClientNames(IDbContextFactory<KoratDbContext> contexts)
{
    public async Task<IReadOnlyDictionary<string, string>> ListAsync(string spaceId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var owner = await db.Spaces.AsNoTracking()
            .Where(s => s.Id == spaceId).Select(s => s.OwnerUserId).SingleOrDefaultAsync(ct);
        if (!Guid.TryParse(owner, out var ownerId))
            return new Dictionary<string, string>();
        var subject = ownerId.ToString("N");
        // Revoked consents too: activity and old grants still name the client.
        var clients = await db.Set<OpenIddictEntityFrameworkCoreAuthorization>().AsNoTracking()
            .Where(a => a.Subject == subject && a.Application != null)
            .Select(a => new { a.Application!.ClientId, a.Application.DisplayName })
            .Distinct().ToListAsync(ct);

        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var client in clients)
            if (client.ClientId is { Length: > 0 } clientId
                && DisplayNameRules.IsValid(client.DisplayName ?? string.Empty, allowControlChars: false))
                names[SpaceMcpConsumerIdentity.DeriveOAuth(clientId, new UserId(ownerId), new SpaceId(spaceId)).Value] = client.DisplayName!;
        return names;
    }
}
