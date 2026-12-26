using System.Security.Cryptography;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.GrainInterfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static MemberActionAdmission ReaderAdmission(EmployeeListCard card,
        MemberActionEnrollment enrollment = MemberActionEnrollment.Compatible)
    {
        var key = card.Reads.Key;
        return new(key.Pin, card.Scope.Consumer, key.Handle, key.ReceiverId, key.SessionId, key.ConnectionId, enrollment);
    }

    // Capture the installed version, independently of subsequent durable edits.
    private static MemberActionLive ReaderLive(EmployeeListCard card, string digest)
    {
        var key = card.Reads.Key;
        var stamp = card.Reads.Stamp;
        return new(() => true, expected => expected == key ? new(stamp, digest) : null,
            _ => Task.FromResult<MemberToolWorkerStamp?>(stamp));
    }

    private static async Task<string> ReaderDigestAsync(EmployeeListCard card)
    {
        var row = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
        return Convert.ToHexString(SHA256.HashData(row.Snapshot!));
    }

    private static async Task<MemberActionCatalog> ReaderListAsync(EmployeeListCard card, MemberActionLive live,
        MemberActionAdmission? admission = null, IServiceProvider? host = null, CancellationToken ct = default)
    {
        await using var scope = (host ?? card.ReaderServices).CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<OrganizationPublications>()
            .ListMemberActionsAsync(admission ?? ReaderAdmission(card), live, ct);
    }

    private static async Task<MemberActionCall> ReaderSelectAsync(EmployeeListCard card, MemberActionLive live, string name,
        MemberActionAdmission? admission = null, IServiceProvider? host = null, CancellationToken ct = default)
    {
        await using var scope = (host ?? card.ReaderServices).CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<OrganizationPublications>()
            .SelectMemberActionAsync(admission ?? ReaderAdmission(card), live, name, ct);
    }

    private static async Task<MemberActionCall> ReaderRecheckAsync(EmployeeListCard card, MemberActionLive live,
        string name, MemberActionTicket? ticket, MemberActionAdmission? admission = null, IServiceProvider? host = null,
        CancellationToken ct = default)
    {
        await using var scope = (host ?? card.ReaderServices).CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<OrganizationPublications>()
            .RecheckMemberActionAsync(admission ?? ReaderAdmission(card), live, name, ticket, ct);
    }
}
