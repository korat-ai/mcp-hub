using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ServiceOpeningRecoverySeeksPastChildlessHandlesAndThroughOneLargeHandleAfterRegistryLoss() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var (_, pin, consumer, target, databases, withdraw, _) = opening;
            var handles = Enumerable.Range(1, 66).Select(i => i.ToString("X32")).ToArray();
            var busy = handles[64];
            var sessions = Enumerable.Range(1, 128).Select(i => i.ToString("x32")).ToArray();
            Assert.True(await opening.HandleAsync(busy));
            Assert.True(await opening.BackendAsync(busy, new(sessions[0])));

            // Use the real writer's parent and child as templates. Insert in
            // reverse order and tie all timestamps to stress the seek keys.
            Guid version;
            Guid execution;
            await using (var db = await databases.CreateDbContextAsync())
            {
                var h = await db.Set<MemberHandleIntent>().SingleAsync();
                var b = await db.Set<MemberBackendIntent>().SingleAsync();
                version = h.ActivationVersion;
                execution = b.ExecutionBinding;
                foreach (var id in handles.Reverse().Where(id => id != busy))
                    db.Add(new MemberHandleIntent
                    {
                        Handle = id, ActivationId = h.ActivationId, GrantId = h.GrantId,
                        Stamp = h.Stamp, ActivationVersion = version, ConsumerId = h.ConsumerId, CreatedAt = h.CreatedAt
                    });
                foreach (var id in sessions.Skip(1).Reverse())
                    db.Add(new MemberBackendIntent
                    {
                        Handle = busy, SessionId = id, ExecutionBinding = execution, Transport = b.Transport,
                        DefinitionDigest = b.DefinitionDigest, PublisherNodeId = b.PublisherNodeId, CreatedAt = b.CreatedAt
                    });
                await db.SaveChangesAsync();
            }

            var registry = RecoveryRegistry();
            await registry.RegisterAsync(busy);
            var generation = (await registry.ReadPageAsync(null, 1)).Generation;
            registry = RecoveryRegistry();
            Assert.NotEqual(generation, (await registry.ReadPageAsync(null, 1)).Generation);
            Assert.Empty(await registry.ListAsync());
            await withdraw();
            await using var check = await databases.CreateDbContextAsync();
            Assert.False(await check.Sessions.AnyAsync());
            var activation = await check.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == pin.ActivationId);
            Assert.NotEqual(version, activation.Version);
            var org = (await check.Set<MemberInvalidationProgress>().SingleAsync(i => i.ActivationId == pin.ActivationId))
                .OrganizationId;

            var reader = new MemberOpeningRecovery(databases);
            Assert.Equal(66L, await check.Set<MemberOpeningCoverage>().Where(c => c.ActivationId == pin.ActivationId)
                .Select(c => c.HandleCount).SingleAsync());
            Assert.Equal(MemberOpeningRecovery.OpeningHistory.Recorded,
                (await InspectOpeningHistoryAsync(opening, default)).History);
            var first = Assert.IsType<MemberOpeningRecovery.Page>(await reader.ReadAsync(org, pin.ActivationId, pin.GrantId));
            Assert.NotNull(first.Next);
            Assert.Null(await reader.ReadAsync(org, pin.ActivationId, pin.GrantId, new UnknownOpeningPosition()));
            var second = await opening.Reapprove();
            await second.Withdraw();
            Assert.Null(await reader.ReadAsync(org, second.Pin.ActivationId, second.Pin.GrantId, first.Next));

            MemberOpeningRecovery.Cursor? cursor = null;
            var seen = new List<(string Handle, string? Session)>();
            foreach (var count in new[] { 64, 64, 64, 1 })
            {
                var page = Assert.IsType<MemberOpeningRecovery.Page>(await new MemberOpeningRecovery(databases)
                    .ReadAsync(org, pin.ActivationId, pin.GrantId, cursor));
                Assert.Equal(count, page.Items.Count);
                foreach (var item in page.Items)
                {
                    Assert.Equal(pin, item.Pin);
                    Assert.Equal(consumer, item.Consumer);
                    Assert.Equal(version, item.ActivationVersion);
                    seen.Add((item.Handle, item.Backend?.SessionId));
                    if (item.Backend is not { } child) continue;
                    Assert.Equal(item.Handle, child.Handle);
                    Assert.Equal(execution, child.ExecutionBinding);
                    Assert.Equal(target.Grant.ApprovedDefinitionDigest, child.DefinitionDigest);
                    Assert.Equal(target.Server.Transport, child.Transport);
                }
                cursor = page.Next;
                if (count == 64) Assert.NotNull(cursor);
            }
            Assert.Null(cursor);
            Assert.Equal(handles.Take(64).Select(id => (id, (string?)null))
                .Concat(sessions.Select(id => (busy, (string?)id))).Append((handles[^1], null)), seen);
            Assert.Null((await check.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == pin.ActivationId))
                .InvalidationCompletedAt);
            Assert.False(await check.Sessions.AnyAsync());
        });

    private sealed record UnknownOpeningPosition : MemberOpeningRecovery.Cursor;

    [Fact]
    public Task ServiceOpeningRecoveryRechecksTheOrganizationAndGrantAcrossReapproval() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var recovery = new MemberOpeningRecovery(opening.Databases);
            var oldHandle = new string('A', 32);
            var old = opening.Pin;
            Assert.True(await opening.HandleAsync(oldHandle));
            await using var db = await opening.Databases.CreateDbContextAsync();
            var org = await db.Set<MemberServiceRequest>().Select(r => r.OrganizationId).SingleAsync();
            Assert.Null(await recovery.ReadAsync(org, old.ActivationId, old.GrantId));
            await opening.Withdraw();

            var replacement = await opening.Reapprove();
            var current = replacement.Pin;
            var newHandle = new string('B', 32);
            Assert.True(await replacement.HandleAsync(newHandle));
            Assert.Equal((opening.Consumer, old.ServerId), (replacement.Consumer, current.ServerId));
            Assert.NotEqual(old.GrantId, current.GrantId);
            Assert.NotEqual(old.ActivationId, current.ActivationId);
            Assert.Null(await recovery.ReadAsync(org, current.ActivationId, current.GrantId));
            await replacement.Withdraw();

            Assert.Null(await recovery.ReadAsync(Guid.NewGuid(), old.ActivationId, old.GrantId));
            Assert.Null(await recovery.ReadAsync(org, current.ActivationId, old.GrantId));
            Assert.Null(await recovery.ReadAsync(org, old.ActivationId, current.GrantId));
            foreach (var (pin, handle) in new[] { (old, oldHandle), (current, newHandle) })
            {
                var page = Assert.IsType<MemberOpeningRecovery.Page>(await recovery.ReadAsync(org, pin.ActivationId, pin.GrantId));
                var row = Assert.Single(page.Items);
                Assert.Equal(pin, row.Pin);
                Assert.Equal(handle, row.Handle);
                Assert.Null(row.Backend);
                Assert.Null(page.Next);
            }
        });

    [Fact]
    public Task ServiceOpeningRecoveryDistinguishesAnEmptyWithdrawalFromAnInvalidStamp() =>
        CheckOpeningStampAsync(matchingAlternateStamp: false);

    [Fact]
    public Task ServiceOpeningRecoveryRejectsAConsistentStampFromAnotherVersion() =>
        CheckOpeningStampAsync(matchingAlternateStamp: true);

    private static Task CheckOpeningStampAsync(bool matchingAlternateStamp) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var pin = opening.Pin;
            await using var db = await opening.Databases.CreateDbContextAsync();
            var active = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == pin.ActivationId);
            var request = await db.Set<MemberServiceRequest>().SingleAsync(r => r.Id == active.RequestId);
            var org = request.OrganizationId;
            var recovery = new MemberOpeningRecovery(opening.Databases);
            await opening.Withdraw();
            var empty = Assert.IsType<MemberOpeningRecovery.Page>(await recovery.ReadAsync(org, active.Id, pin.GrantId));
            Assert.Empty(empty.Items);
            Assert.Null(empty.Next);

            // A shape-valid row with a different opening version cannot
            // justify targeting a peer, even when every other field matches.
            var client = new MemberClient(new(new(org), new(active.AccountId), active.MemberGeneration),
                new(request.SpaceId), request.ClientId);
            var approvedAt = await db.Grants.Where(g => g.Id == active.GrantId).Select(g => g.ApprovedAt).SingleAsync();
            Assert.Equal(pin, MemberOpeningRecovery.OriginalPin(active, request, client, approvedAt, active.Version));
            var otherVersion = Guid.NewGuid();
            var alternate = MemberOpeningRecovery.OriginalPin(active, request, client, approvedAt, otherVersion);
            Assert.NotEqual(pin.Stamp, alternate.Stamp);
            db.Add(new MemberHandleIntent
            {
                Handle = new string('F', 32), ActivationId = active.Id, GrantId = active.GrantId,
                Stamp = matchingAlternateStamp ? alternate.Stamp : pin.Stamp,
                ActivationVersion = otherVersion, ConsumerId = opening.Consumer.Value,
                CreatedAt = active.IssuedAt
            });
            await db.SaveChangesAsync();
            Assert.Null(await recovery.ReadAsync(org, active.Id, pin.GrantId));
            var corrupt = await InspectOpeningHistoryAsync(opening, default);
            Assert.True(corrupt.HasHandles);
            Assert.Equal(MemberOpeningRecovery.OpeningHistory.Unknown, corrupt.History);
            var remaining = await SealOpeningEvidenceAsync(opening);
            Assert.Empty(remaining.Items);
            Assert.Equal(1, remaining.Skipped);
            await AssertRestartStillPendingAsync(opening);
        });
}
