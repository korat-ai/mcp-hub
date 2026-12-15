using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static async Task<RelaySession> OpenCoveredHttpSessionAsync(ApprovedOpening opening)
    {
        var (handle, id) = await ReserveSessionOrderAsync(opening);
        var repository = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority,
            new MemberHttpCoverage(Enabled: true));
        var session = await ReceiveAsync(Receiver(repository, id), ReceiverRequest(opening, handle, id));
        await using var db = await opening.Databases.CreateDbContextAsync();
        var receipt = await db.Set<MemberSessionReceipt>().SingleAsync(r => r.SessionId == id.Value);
        Assert.False(receipt.Sealed);
        Assert.Equal(0, receipt.HttpExecutionCount);
        return session;
    }
}
