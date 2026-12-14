using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Organizations;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.EntityFrameworkCore.Models;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LiveBindingReturnsThePersistedApprovalWithoutChangingState(bool offline) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            consent = consent with { Request = consent.Request! with { OfflineAccess = offline } };
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            await CommitActivationAsync(first, member, command);
            var (key, activation, request) = await ReadLiveBindingKeyAsync(db, command);
            var grant = await db.Grants.AsNoTracking().SingleAsync();
            var approval = new DeliveryApproval(
                new(grant.Id),
                new(new OrganizationSession(new(request.OrganizationId), member.Identity.User, request.MemberGeneration),
                    new(request.SpaceId), consent.ClientId),
                activation.ConsentRevision,
                new(new(new(request.OrganizationId), new(request.SpaceId), new(request.ServerId)),
                    request.CandidateId, grant.ApprovedDefinitionDigest));
            var path = new AssignmentPath(request.AssignmentId,
                new AssignedAccount(member.Identity.User, request.MemberGeneration),
                request.MemberGeneration, DateTimeOffset.MaxValue);
            var expected = new LiveMemberBinding(key, activation.Version, consent.ApplicationVersion, consent.Request.Resource,
                consent.Request.RedirectDigest, offline, request.BindingId, request.PublicationId,
                request.SourceRevision, request.ExecutionBinding, request.Mode, approval, path, request.ExpiresAt);

            var before = await CaptureLiveBindingStoreAsync(db);
            Assert.Equal(expected, await ResolveLiveBindingForTestAsync(second, key));
            foreach (var swapped in new[]
            {
                key with { ActivationId = Guid.NewGuid() },
                key with { AuthorizationId = Guid.NewGuid().ToString() },
                key with { AccountId = owner.Identity.User.Value },
                key with { ApplicationId = Guid.NewGuid().ToString() },
                key with { ClientId = request.ApplicationId },
                key with { SpaceId = request.SpaceId + "-other" },
                key with { ServerId = request.ServerId + "-other" },
                key with { ActivationId = Guid.Empty },
                key with { AccountId = Guid.Empty },
                key with { AuthorizationId = "" },
                key with { ApplicationId = "" },
                key with { ClientId = "" },
                key with { SpaceId = "" },
                key with { ServerId = "" },
            })
                Assert.Null(await ResolveLiveBindingForTestAsync(second, swapped));
            Assert.Equal(expected, await ResolveLiveBindingForTestAsync(second, key));
            Assert.Equal(before, await CaptureLiveBindingStoreAsync(db));
            await AssertNoLiveBindingCredentialsAsync(db);

            // The display label participated in both form fingerprints. It need
            // not match the current label for the same reviewed publication.
            Assert.Equal(1, await db.Spaces.Where(space => space.Id == request.SpaceId)
                .ExecuteUpdateAsync(update => update.SetProperty(space => space.DisplayName, "Renamed synthetic Space")));
            Assert.Equal(expected, await ResolveLiveBindingForTestAsync(second, key));
        });

    [Fact]
    public Task LiveBindingRetiresExactlyOneServiceAndRejectsItsPreviousKeyAfterReplacement() =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var other = Assert.Single((await service.ConsentOptionsAsync(member, default)).Publications,
                item => item.Listing.Id != consent.PublicationId);
            var otherConsent = FreshActivationConsent(consent, clock) with
            {
                PublicationId = other.Listing.Id, Fingerprint = OrganizationPublications.ConsentFingerprint(other)
            };
            var one = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var two = await ApproveForActivationAsync(db, service, owner, member, otherConsent, clock);
            await CommitActivationAsync(first, member, one);
            await CommitActivationAsync(first, member, two);
            var (oneKey, oneActivation, _) = await ReadLiveBindingKeyAsync(db, one);
            var (twoKey, _, _) = await ReadLiveBindingKeyAsync(db, two);
            Assert.Equal(oneKey with
            {
                ActivationId = twoKey.ActivationId, AuthorizationId = twoKey.AuthorizationId, ServerId = twoKey.ServerId
            }, twoKey);
            var oneResult = Assert.IsType<LiveMemberBinding>(await ResolveLiveBindingForTestAsync(second, oneKey));
            var twoResult = Assert.IsType<LiveMemberBinding>(await ResolveLiveBindingForTestAsync(second, twoKey));
            Assert.Equal(oneResult.Approval.Client, twoResult.Approval.Client);
            Assert.Null(await ResolveLiveBindingForTestAsync(second, oneKey with { ServerId = twoKey.ServerId }));
            Assert.Null(await ResolveLiveBindingForTestAsync(second, oneKey with { AuthorizationId = twoKey.AuthorizationId }));
            Assert.Null(await ResolveLiveBindingForTestAsync(second, twoKey with { ActivationId = oneKey.ActivationId }));

            await service.DecideRequestAsync(member, one.RequestId, one.ApprovedVersion, "withdraw", default);
            await AssertRetiredAsync(db, oneActivation, "withdrawn");
            var retired = await CaptureLiveBindingStoreAsync(db);
            Assert.Null(await ResolveLiveBindingForTestAsync(second, oneKey));
            Assert.Equal(twoResult, await ResolveLiveBindingForTestAsync(second, twoKey));
            Assert.Equal(retired, await CaptureLiveBindingStoreAsync(db));

            var replacement = await ApproveForActivationAsync(db, service, owner, member, FreshActivationConsent(consent, clock), clock);
            await CommitActivationAsync(first, member, replacement);
            var (replacementKey, _, _) = await ReadLiveBindingKeyAsync(db, replacement);
            var after = await CaptureLiveBindingStoreAsync(db);
            var result = Assert.IsType<LiveMemberBinding>(await ResolveLiveBindingForTestAsync(second, replacementKey));
            Assert.Equal(oneResult.Approval.Client, result.Approval.Client);
            Assert.NotEqual(oneResult.Key.ActivationId, result.Key.ActivationId);
            Assert.NotEqual(oneResult.Approval.Grant, result.Approval.Grant);
            Assert.NotEqual(oneResult.Approval.ConsentRevision, result.Approval.ConsentRevision);
            Assert.NotEqual(oneResult, result);
            Assert.Null(await ResolveLiveBindingForTestAsync(second, oneKey));
            Assert.Equal(twoResult, await ResolveLiveBindingForTestAsync(second, twoKey));
            Assert.Equal(after, await CaptureLiveBindingStoreAsync(db));
            await AssertNoLiveBindingCredentialsAsync(db);
        }, secondService: true);

    private static async Task<(MemberBindingKey Key, MemberActivation Activation, MemberServiceRequest Request)>
        ReadLiveBindingKeyAsync(KoratDbContext db, MemberActivationCommand command)
    {
        var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(row => row.Id == command.RequestId);
        var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(row => row.RequestId == request.Id);
        return (new(activation.Id, activation.AuthorizationId, request.EmployeeId, request.ApplicationId,
            request.ClientId, request.SpaceId, request.ServerId), activation, request);
    }

    private static async Task<LiveMemberBinding?> ResolveLiveBindingForTestAsync(IServiceProvider provider,
        MemberBindingKey key, CancellationToken ct = default)
    {
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<OrganizationPublications>().ResolveLiveBindingAsync(key, ct);
    }

    // PostgreSQL changes xmin for every committed row update, including a write
    // that restores the previous field value. Compare the touched row versions
    // without selecting browser session or credential data.
    private static Task<string[]> CaptureLiveBindingStoreAsync(KoratDbContext db) =>
        db.Database.SqlQueryRaw<string>("""
            SELECT "Value" FROM (
                SELECT 'activation:' || "Id"::text || ':' || xmin::text AS "Value" FROM "MemberActivations"
                UNION ALL SELECT 'request:' || "Id"::text || ':' || xmin::text FROM "MemberServiceRequests"
                UNION ALL SELECT 'decision:' || "Revision"::text || ':' || xmin::text FROM "MemberConsentDecisions"
                UNION ALL SELECT 'grant:' || "Id" || ':' || xmin::text FROM "Grants"
                UNION ALL SELECT 'authorization:' || "Id" || ':' || xmin::text FROM "OpenIddictAuthorizations"
                UNION ALL SELECT 'publication:' || "Id"::text || ':' || xmin::text FROM "OrganizationPublications"
                UNION ALL SELECT 'session:' || xmin::text FROM "AuthSession"
                UNION ALL SELECT 'audit:' || xmin::text FROM "AuditEvents"
                UNION ALL SELECT 'audit-head:' || "LastSeq"::text || ':' || xmin::text FROM "AuditChainHead"
            ) AS versions
            """).OrderBy(value => value).ToArrayAsync();

    private static async Task AssertNoLiveBindingCredentialsAsync(KoratDbContext db, SessionId? expectedClosed = null)
    {
        Assert.False(await db.Set<OpenIddictEntityFrameworkCoreToken>().AnyAsync());
        if (expectedClosed is { } id)
        {
            var closed = await db.Sessions.AsNoTracking().SingleAsync();
            Assert.Equal((id.Value, SessionStatus.Closed, SessionCloseReason.Revoked),
                (closed.Id, closed.Status, closed.CloseReason));
        }
        else
        {
            Assert.False(await db.Sessions.AnyAsync());
        }
        Assert.False(await db.AccessRequests.AnyAsync());
        Assert.False(await db.AgentClients.AnyAsync());
    }
}
