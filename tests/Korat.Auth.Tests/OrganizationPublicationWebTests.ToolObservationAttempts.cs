using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ToolObservationRejectsOldSessionWhenNewerDiscoveryCannotWriteHistory() =>
        CheckCompetingToolReadsAsync(BlockedStore.History, delayFirstResponse: false);

    [Fact]
    public Task ToolObservationRejectsLateCompletionWhenNewerDiscoveryCannotWriteHistory() =>
        CheckCompetingToolReadsAsync(BlockedStore.History, delayFirstResponse: true);

    [Fact]
    public Task ToolObservationRetiresOldSessionWhenReadHeadIsBusy() =>
        CheckCompetingToolReadsAsync(BlockedStore.Head, delayFirstResponse: false);

    [Fact]
    public Task ToolObservationRetiresPendingSessionWhenReadHeadIsBusy() =>
        CheckCompetingToolReadsAsync(BlockedStore.Head, delayFirstResponse: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ToolObservationAcrossTwoSessionsRetainsOnlyNewerDiscovery(bool delayFirstResponse) =>
        CheckCompetingToolReadsAsync(BlockedStore.None, delayFirstResponse);

    private enum BlockedStore { None, History, Head }

    private Task CheckCompetingToolReadsAsync(BlockedStore blocked, bool delayFirstResponse) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var earlier = await OpenHttpDispatchSessionAsync(opening);
            var later = await OpenHttpDispatchSessionAsync(opening);
            Assert.NotEqual(earlier.Id, later.Id);
            Assert.Equal(earlier.GrantId, later.GrantId);
            var a = new MemberToolScope(opening.Pin, opening.Consumer, earlier.Id.Value, Guid.NewGuid());
            var b = new MemberToolScope(opening.Pin, opening.Consumer, later.Id.Value, Guid.NewGuid());
            var reader = new MemberToolObserver(opening.ReaderScopes);
            var writer = new MemberToolObserver(opening.WriterScopes);
            var store = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority);
            var target = HttpDispatchTarget.Capture(opening.Target.Server);
            Task<SpaceBackendSession> CreateAsync(MemberToolScope scope, RelaySession session,
                MemberToolObserver observer, string title) =>
                MemberToolDefinitionTests.CreateBackendAsync(request =>
                    MemberToolDefinitionTests.ResultEnvelope(request,
                        $$$"""{"tools":[{"name":"get_runbook","title":"{{{title}}}","inputSchema":{"type":"object"}}]}"""),
                    new MemberToolWatch(observer, scope), opening.Pin.ServerId, session.Id.Value, async (_, _, ct) =>
                    {
                        var permit = await store.CheckHttpDispatchAsync(session.Id, session.AgentConnectionId, target, ct);
                        return permit?.Invoke() == true;
                    });
            var backendA = await CreateAsync(a, earlier, reader, "before");
            var backendB = await CreateAsync(b, later, writer, "after");
            var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var forward = ToolObservationForward(backendA);
            if (delayFirstResponse)
            {
                ToolObservationForward(backendA) = async (sender, frame, ct) =>
                {
                    sent.TrySetResult();
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    return await forward(sender, frame, ct);
                };
            }
            var firstDiscovery = backendA.ReadToolListingAsync(true, default);
            if (delayFirstResponse) await sent.Task.WaitAsync(TimeSpan.FromSeconds(10));
            else
            {
                Assert.Equal("before", Assert.Single((await firstDiscovery).Tools).Title);
                Assert.Equal(MemberToolStatus.Current, (await writer.ReadAsync(a, default)).Status);
            }
            await using var db = await opening.Databases.CreateDbContextAsync();
            try
            {
                await using var tx = await db.Database.BeginTransactionAsync();
                if (blocked == BlockedStore.Head)
                    await db.Database.ExecuteSqlRawAsync("LOCK TABLE \"MemberToolReadHeads\" IN ACCESS EXCLUSIVE MODE");
                if (blocked == BlockedStore.History)
                    await db.Database.ExecuteSqlRawAsync("LOCK TABLE \"MemberToolObservations\" IN ACCESS EXCLUSIVE MODE");
                Assert.Equal("after", Assert.Single((await backendB.ReadToolListingAsync(true, default)).Tools).Title);
                await tx.RollbackAsync();
            }
            finally { release.TrySetResult(); }
            Assert.Equal("before", Assert.Single((await firstDiscovery).Tools).Title);
            var now = await reader.ReadAsync(b, default);
            Assert.Equal(blocked != BlockedStore.None ? MemberToolStatus.Unavailable : MemberToolStatus.Current, now.Status);
            var stale = await new MemberToolObserver(opening.WriterScopes).ReadAsync(a, default);
            Assert.Equal(MemberToolStatus.Unavailable, stale.Status);
            Assert.Equal(blocked == BlockedStore.History,
                await db.Set<MemberToolReadHead>().AnyAsync(h => h.ActivationId == opening.Pin.ActivationId));

            // An abandoned reservation needs no timer or cleanup job. The next
            // fresh discovery replaces it and owns the only current revision.
            Assert.Equal("after", Assert.Single((await backendB.ReadToolListingAsync(true, default)).Tools).Title);
            var recovered = await new MemberToolObserver(opening.ReaderScopes).ReadAsync(b, default);
            Assert.Equal(MemberToolStatus.Current, recovered.Status);
            Assert.Equal("after", recovered.Snapshot!.DefinitionOf("get_runbook")!.Value.GetProperty("title").GetString());
            Assert.Equal(MemberToolStatus.Unavailable, (await writer.ReadAsync(a, default)).Status);
            Assert.False(await db.Set<MemberToolReadHead>().AnyAsync(h => h.ActivationId == opening.Pin.ActivationId));
        });
}
