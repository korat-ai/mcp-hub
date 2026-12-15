using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore.Models;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData("withdraw")]
    [InlineData("remove recipient assignment")]
    [InlineData("remove reviewer assignment")]
    [InlineData("close")]
    [InlineData("seal only")]
    [InlineData("replace and restore profile")]
    [InlineData("replace and restore server")]
    [InlineData("change node kind")]
    [InlineData("revoke authorization")]
    [InlineData("expire during read")]
    public Task ServicePublisherDispatchRejectsChangesCommittedDuringPolicyRead(string change)
    {
        var id = SessionId.New();
        return WithLocalProfileActivationAsync(async (db, services, clock, key, profile, withdraw) =>
        {
            var attempt = await OpenPublisherAttemptAsync(services, clock, key, profile, id);
            var server = db.McpServers.Where(m => m.Id == key.ServerId);
            var registry = db.Set<OrganizationPublisherProfile>().Where(p => p.ServerId == key.ServerId);
            var prior = await registry.AsNoTracking().SingleAsync();
            async Task Change()
            {
                // The independent writer commits before the original snapshot ends.
                switch (change)
                {
                    case "withdraw":
                        await withdraw();
                        break;
                    case "remove recipient assignment":
                    case "remove reviewer assignment":
                        var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
                        var assignment = change == "remove recipient assignment"
                            ? request.AssignmentId : request.ReviewerAssignmentId;
                        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                            UPDATE "OrganizationSpaceInvitations" SET "ClosedAt" = {clock.Now} WHERE "Id" = {assignment}
                            """));
                        break;
                    case "close":
                        await attempt.CloseAsync();
                        break;
                    case "seal only":
                        Assert.Equal(1, await db.Set<MemberSessionReceipt>().Where(r => r.SessionId == id.Value)
                            .ExecuteUpdateAsync(set => set.SetProperty(r => r.Sealed, true)));
                        Assert.True(await db.Sessions.AnyAsync(s => s.Id == id.Value && s.Status == SessionStatus.Active));
                        break;
                    case "replace and restore profile":
                        Assert.Equal(1, await registry.ExecuteUpdateAsync(set => set.SetProperty(p => p.ProfileId, Guid.NewGuid())));
                        Assert.Equal(1, await registry.ExecuteUpdateAsync(set => set.SetProperty(p => p.ProfileId, profile)));
                        var replaced = await registry.AsNoTracking().SingleAsync();
                        Assert.Equal(prior.ProfileId, replaced.ProfileId);
                        Assert.NotEqual(prior.Revision, replaced.Revision);
                        break;
                    case "replace and restore server":
                        var original = await server.Select(m => m.LaunchArguments).SingleAsync();
                        Assert.Equal(1, await server.ExecuteUpdateAsync(set => set.SetProperty(m => m.LaunchArguments, "changed")));
                        Assert.Equal(1, await server.ExecuteUpdateAsync(set => set.SetProperty(m => m.LaunchArguments, original)));
                        var restored = Assert.IsType<PublicationSourceSnapshot>(await PublicationSourceReader.ReadAsync(
                            db, attempt.Session.SpaceId, attempt.Session.McpServerId));
                        Assert.Equal(attempt.Digest, McpServerDefinition.Digest(restored.Server));
                        Assert.NotEqual(prior.SourceRevision, restored.Revision);
                        break;
                    case "change node kind":
                        Assert.Equal(1, await db.Nodes.Where(n => n.Id == prior.NodeId)
                            .ExecuteUpdateAsync(set => set.SetProperty(n => n.Kind, NodeKind.Agent)));
                        break;
                    case "revoke authorization":
                        Assert.Equal(1, await db.Set<OpenIddictEntityFrameworkCoreAuthorization>()
                            .Where(a => a.Id == key.AuthorizationId)
                            .ExecuteUpdateAsync(set => set.SetProperty(a => a.Status, "revoked")));
                        break;
                    case "expire during read":
                        clock.Now = attempt.Until - MemberDispatchProtocol.Lifetime;
                        break;
                    default:
                        throw new InvalidOperationException(change);
                }
            }

            var observer = new AfterPublisherRead(attempt.Authority, Change);
            Assert.Null(await attempt.CheckAsync(observer));
            Assert.True(observer.Changed);
            Assert.Null(await attempt.CheckAsync());
            await attempt.CloseAsync();
        }, id);
    }

    [Fact]
    public Task ServicePublisherDispatchRejectsCancellationAndClockRollbackAfterLiveRead()
    {
        var id = SessionId.New();
        return WithLocalProfileActivationAsync(async (_, services, clock, key, profile, _) =>
        {
            var attempt = await OpenPublisherAttemptAsync(services, clock, key, profile, id);
            using var cancel = new CancellationTokenSource();
            var interrupted = new AfterPublisherRead(attempt.Authority, cancel.CancelAsync);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt.CheckAsync(interrupted, cancel.Token));
            Assert.True(interrupted.Changed);
            var permit = Assert.IsType<Func<bool>>(await attempt.CheckAsync());
            clock.Now = clock.Now.AddTicks(-10);
            Assert.False(permit());
            await attempt.CloseAsync();
        }, id);
    }

    private sealed class AfterPublisherRead(IMemberSessionAuthority inner, Func<Task> change) : IMemberSessionAuthority
    {
        public bool Changed { get; private set; }

        public Task<Func<bool>?> CheckAsync(KoratDbContext db, RelaySession session, bool opening, CancellationToken ct) =>
            throw new InvalidOperationException("Dispatch requires the lifetime-aware policy.");

        public async Task<Func<bool>?> CheckPublisherAsync(KoratDbContext db, RelaySession session, CancellationToken ct)
        {
            var permit = Assert.IsType<Func<bool>>(await inner.CheckPublisherAsync(db, session, ct));
            Assert.True(permit());
            Assert.NotNull(db.Database.CurrentTransaction);
            await change();
            Changed = true;
            return permit;
        }
    }
}
