using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string CapacityListing = """[{"name":"read_guide"},{"name":"read_history"}]""";

    // Exercise the ordinary paged listing on a real authorized test session.
    // Only the two page replies and optional worker stamp are synthetic. The
    // first stamp callback independently observes admission before page one.
    private static async Task<MemberToolListing> ReadCapacityCatalogAsync(IServiceProvider services,
        MemberToolScope scope, string connection, bool? expectObservation,
        Func<CancellationToken, Task>? beforeSecondPage = null, Action? entered = null,
        MemberToolWorkerStamp? stamp = null, bool verifyRead = false,
        bool captureEnabled = true, Action<TimeSpan>? elapsed = null, Action? listingStarted = null)
    {
        var store = new EfMetadataRepository(services.GetRequiredService<IDbContextFactory<KoratDbContext>>(),
            new MemberSessionAuthority(services.GetRequiredService<IServiceScopeFactory>()));
        var server = await store.GetMcpServerAsync(new(scope.Pin.ServerId));
        Assert.NotNull(server);
        var target = HttpDispatchTarget.Capture(server);
        var probes = 0;
        var pages = 0;
        var authorizedPages = 0;
        var reads = 0;
        var observer = services.GetService<MemberToolObserver>();
        Assert.Equal(captureEnabled, observer is not null);
        var watch = observer is null ? null : new MemberToolWatch(observer, scope, _ =>
        {
            if (++probes == 1) entered?.Invoke();
            return Task.FromResult(stamp);
        });
        var backend = await MemberToolDefinitionTests.CreateBackendAsync(request =>
        {
            Assert.Equal(pages + 1, authorizedPages);
            var cursor = request.Params?["cursor"]?.GetValue<string>();
            Assert.Equal(++pages == 1 ? null : "next", cursor);
            return MemberToolDefinitionTests.ResultEnvelope(request, cursor is null
                ? """{"tools":[{"name":"read_guide"}],"nextCursor":"next"}"""
                : """{"tools":[{"name":"read_history"}]}""");
        }, watch, scope.Pin.ServerId, scope.SessionId, async (method, args, ct) =>
        {
            if (method == "tools/list" && args?["cursor"] is not null && beforeSecondPage is not null)
                await beforeSecondPage(ct);
            var authorized = await store.CheckHttpDispatchAsync(new(scope.SessionId), new(connection), target, ct);
            var allowed = authorized?.Invoke() == true;
            if (allowed && method == "tools/list") authorizedPages++;
            return allowed;
        }, readOnlyReply: request =>
        {
            Assert.True(verifyRead);
            Assert.Equal("read_guide", request.Params?["name"]?.GetValue<string>());
            reads++;
            return MemberToolDefinitionTests.ResultEnvelope(request,
                """{"content":[{"type":"text","text":"Release rollback guide"}]}""");
        });
        var started = Stopwatch.GetTimestamp();
        var pending = backend.ReadToolListingAsync(true, default);
        listingStarted?.Invoke();
        var listing = await pending;
        elapsed?.Invoke(Stopwatch.GetElapsedTime(started));
        Assert.Equal(2, pages);
        Assert.Equal(2, authorizedPages);
        Assert.Equal(2, listing.Tools.Count);
        var expected = ObserveDefinitions(CapacityListing);
        var definitions = Assert.IsType<MemberToolDefinitions>(listing.Definitions);
        Assert.Equal(2, definitions.Count);
        var reconciled = definitions.Reconcile(expected);
        foreach (var name in new[] { "read_guide", "read_history" })
        {
            Assert.NotNull(definitions.VersionOf(name));
            Assert.Same(expected.VersionOf(name), reconciled.VersionOf(name));
        }
        if (expectObservation.HasValue) Assert.Equal(expectObservation.Value, probes > 0);
        if (probes == 0) Assert.Null(listing.Witness);
        Assert.Equal(0, reads);
        if (verifyRead)
        {
            // Only an explicit employee action may trigger this in-memory reply.
            var catalog = new AggregateCatalog();
            catalog.SetGranted(backend.ServerId, backend.Slug, "Guides", listing.Tools);
            var guide = Assert.Single(listing.Tools, t => t.OriginalName == "read_guide");
            Assert.True(catalog.TryResolve(guide.NamespacedName, out var route));
            Assert.NotNull(route);
            Assert.Equal(scope.Pin.ServerId, route.ServerId);
            Assert.Equal(guide.OriginalName, route.OriginalName);
            var version = expected.VersionOf(guide.OriginalName);
            Assert.NotNull(version);
            var reply = await backend.SendRequestAsync("tools/call", new JsonObject
            {
                ["name"] = route.OriginalName,
                ["arguments"] = new JsonObject()
            }, default, TimeSpan.FromSeconds(5),
                () => ReferenceEquals(version, reconciled.VersionOf(guide.OriginalName)),
                checkAction: (name, _) => Task.FromResult(name == guide.OriginalName));
            using var body = JsonDocument.Parse(reply.Raw());
            Assert.Equal("Release rollback guide", body.RootElement.GetProperty("result")
                .GetProperty("content")[0].GetProperty("text").GetString());
            Assert.Equal(1, reads);
            Assert.Equal(2, pages);
        }
        return listing;
    }

    [Fact]
    public Task EmployeeMaintenanceCapacityBusySessionPreservesDiscoveryAndWithholdsOwnerComparison() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var db = card.Db;
            var org = await ReadToolObservationCompletionAsync(db, card.Scope);
            var used = await AssertEmployeeBudgetAsync(db, org.OrganizationId);
            var before = await ReadActionsAsync(card);
            Assert.True(before.GetProperty("hasBaseline").GetBoolean());
            var cursor = Assert.IsType<string>(before.GetProperty("next").GetString());
            var session = await OpenHttpDispatchSessionAsync(card.Opening);
            var peer = new MemberToolScope(card.Scope.Pin, card.Scope.Consumer, session.Id.Value, Guid.NewGuid());
            Assert.NotEqual(card.Scope.SessionId, peer.SessionId);
            Assert.Equal(card.Scope.Pin.GrantId, session.GrantId.Value);

            var audit = new AuditVerifier(card.Opening.Databases);
            var originalAudit = await audit.VerifyAsync();
            Assert.True(originalAudit.Ok);
            var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var observers = 0;
            void Enter() => Interlocked.Increment(ref observers);
            var holder = ReadCapacityCatalogAsync(card.ReaderServices, peer, session.AgentConnectionId.Value,
                true, async ct =>
                {
                    arrived.SetResult();
                    await release.Task.WaitAsync(ct);
                }, Enter);
            try
            {
                await arrived.Task.WaitAsync(TimeSpan.FromSeconds(8));
                Assert.Equal(1, await ActiveEmployeeObservationsAsync(db, org.OrganizationId));
                Assert.Equal(1, await db.Set<MemberToolObservation>().CountAsync(o => o.Status == "pending"));
                Assert.Equal(1, Volatile.Read(ref observers));
                // The other authorized session announces a catalog change. It
                // ends the old evidence but cannot stop the outstanding page.
                await card.Observer.ChangedAsync(card.Scope, org.Revision);
                Assert.False(holder.IsCompleted);
                Assert.False(await db.Set<MemberToolObservation>().AnyAsync(o => o.Status == "pending"));
                Assert.False(await db.Set<MemberToolReadHead>().AnyAsync());
                Assert.Equal(1, await ActiveEmployeeObservationsAsync(db, org.OrganizationId));
                await ReadCapacityCatalogAsync(card.WriterServices, card.Scope, card.Reads.Key.ConnectionId, false,
                    entered: Enter, stamp: card.Reads.Stamp);
                Assert.False(holder.IsCompleted);
                Assert.Equal(1, Volatile.Read(ref observers));
                Assert.Equal(1, await ActiveEmployeeObservationsAsync(db, org.OrganizationId));
                // Pending rows alone would have reported spare room.
                Assert.False(await db.Set<MemberToolObservation>().AnyAsync(o => o.Status == "pending"));
                Assert.True(await db.Set<MemberToolReadHead>().AnyAsync(h => h.ActivationId == org.ActivationId));
                Assert.Equal(used, await AssertEmployeeBudgetAsync(db, org.OrganizationId));
                Assert.Equal(originalAudit, await audit.VerifyAsync());
                AssertToolObservationReviewAgeSlots(org, await ReadToolObservationCompletionAsync(db, card.Scope));
                await AssertCapacityOwnerUnavailableAsync(card);
                await AssertNoActionPageAsync(card, ActionPath(card.Path) + "&after=" + Uri.EscapeDataString(cursor),
                    System.Net.HttpStatusCode.Conflict);
                Assert.False(holder.IsCompleted);
            }
            finally
            {
                release.TrySetResult();
                await holder;
            }
            Assert.Null((await holder).Witness);
            Assert.Equal(0, await ActiveEmployeeObservationsAsync(db, org.OrganizationId));
            AssertToolObservationReviewAgeSlots(org, await ReadToolObservationCompletionAsync(db, card.Scope));
            await AssertEmployeeBudgetDecisionAsync(db, org.ActivationId, org.Revision, "saved");
            Assert.Equal(used, await AssertEmployeeBudgetAsync(db, org.OrganizationId));
            Assert.Equal(MemberToolStatus.Unavailable,
                (await card.ReaderServices.GetRequiredService<MemberToolObserver>().ReadAsync(peer, default)).Status);
            await AssertCapacityOwnerUnavailableAsync(card);
            await AssertCapacityRecoveryAsync(card);
            var after = await audit.VerifyAsync();
            Assert.True(after.Ok);
            Assert.True(after.CheckedCount > originalAudit.CheckedCount);
        }, initial: ChangesListing(true), latest: ChangesListing(false),
            reviewSeconds: 120, maintenance: true, budget: true, capacity: true);

    private static async Task AssertCapacityOwnerUnavailableAsync(EmployeeListCard card)
    {
        Assert.Equal(JsonValueKind.Null, (await ReadActionsAsync(card, status: "unconfirmed", live: false)).ValueKind);
        using var response = await card.Owner.Client.PostAsJsonAsync(ActionSearchPath(card.Path),
            new { changesOnly = true, query = "release" });
        var body = await ReadReviewAgeResponseAsync(card, response, "unconfirmed");
        Assert.Equal(JsonValueKind.Null, body.GetProperty("comparison").ValueKind);
        Assert.Empty(card.Reads.Calls);
    }

    private static async Task AssertCapacityRecoveryAsync(EmployeeListCard card)
    {
        var fresh = await ReadCapacityCatalogAsync(card.WriterServices, card.Scope, card.Reads.Key.ConnectionId,
            true, stamp: card.Reads.Stamp);
        var witness = Assert.IsType<MemberToolWitness>(fresh.Witness);
        var current = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
        Assert.Equal(current.Revision, witness.Revision);
        Assert.Equal(current.SnapshotId, witness.SnapshotId);
        Assert.Equal(0, await ActiveEmployeeObservationsAsync(card.Db, current.OrganizationId));
        await AssertEmployeeBudgetDecisionAsync(card.Db, current.ActivationId, witness.Revision, "saved");
        await AssertEmployeeBudgetAsync(card.Db, current.OrganizationId);
        var completed = Assert.IsType<DateTimeOffset>(current.LastCompletedAt);
        card.Clock.Now = completed.AddSeconds(1);
        card.Reads.Key = card.Reads.Key with { Revision = witness.Revision, SnapshotId = witness.SnapshotId };
        var page = await ReadActionsAsync(card with { CompletedAt = completed });
        Assert.Contains("read_guide", page.GetRawText());
        Assert.Contains("read_history", page.GetRawText());
    }

    [Fact]
    public Task EmployeeMaintenanceCapacityWithdrawalDuringDiscoveryKeepsTheGrantRevoked() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var db = card.Db;
            var before = await ReadToolObservationCompletionAsync(db, card.Scope);
            var used = await AssertEmployeeBudgetAsync(db, before.OrganizationId);
            var betweenPages = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = 0;
            var listing = ReadCapacityCatalogAsync(card.WriterServices, card.Scope, card.Reads.Key.ConnectionId,
                true, async ct =>
                {
                    betweenPages.SetResult();
                    await resume.Task.WaitAsync(ct);
                }, () => Interlocked.Increment(ref started));
            try
            {
                await betweenPages.Task.WaitAsync(TimeSpan.FromSeconds(8));
                Assert.Equal(1, Volatile.Read(ref started));
                await card.Withdraw();
                Assert.False(listing.IsCompleted);
                Assert.Equal(1, await ActiveEmployeeObservationsAsync(db, before.OrganizationId));
                using var response = await card.GetAsync();
                Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
            }
            finally { resume.TrySetResult(); }

            // The ordinary per-page check must stop the next page before the fake source.
            var denied = await Assert.ThrowsAsync<InvalidOperationException>(() => listing);
            Assert.Equal("Session authority is unavailable.", denied.Message);
            Assert.Equal(0, await ActiveEmployeeObservationsAsync(db, before.OrganizationId));
            var grant = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == before.ActivationId);
            Assert.NotNull(grant.RevokedAt);
            Assert.NotEqual(before.ActivationVersion, grant.Version);
            Assert.Equal(MemberToolStatus.Unavailable, (await card.Observer.ReadAsync(card.Scope, default)).Status);
            AssertToolObservationReviewAgeSlots(before, await ReadToolObservationCompletionAsync(db, card.Scope));
            Assert.Equal(used, await AssertEmployeeBudgetAsync(db, before.OrganizationId));
            Assert.True((await new AuditVerifier(card.Opening.Databases).VerifyAsync()).Ok);
        }, maintenance: true, budget: true, capacity: true);

    [Fact]
    public Task EmployeeMaintenanceCapacityUnavailableStoreKeepsTheListingAndClosesEarlierEvidence() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var db = card.Db;
            var previous = await ReadToolObservationCompletionAsync(db, card.Scope);
            var used = await AssertEmployeeBudgetAsync(db, previous.OrganizationId);
            await ReadActionsAsync(card);
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE public."SyntheticEmployeeObservationSlots" RENAME TO "OfflineObservationSlots"
                """);
            try
            {
                await ReadCapacityCatalogAsync(card.WriterServices, card.Scope, card.Reads.Key.ConnectionId,
                    false, stamp: card.Reads.Stamp);
                await AssertCapacityOwnerUnavailableAsync(card);
                AssertToolObservationReviewAgeSlots(previous, await ReadToolObservationCompletionAsync(db, card.Scope));
                Assert.Equal(used, await AssertEmployeeBudgetAsync(db, previous.OrganizationId));
            }
            finally
            {
                await db.Database.ExecuteSqlRawAsync("""
                    ALTER TABLE public."OfflineObservationSlots" RENAME TO "SyntheticEmployeeObservationSlots"
                    """);
            }
            Assert.Equal(0, await ActiveEmployeeObservationsAsync(db, previous.OrganizationId));
            await AssertCapacityOwnerUnavailableAsync(card);
            await AssertCapacityRecoveryAsync(card);
        }, initial: ChangesListing(true), latest: ChangesListing(false),
            reviewSeconds: 120, maintenance: true, budget: true, capacity: true);
}
