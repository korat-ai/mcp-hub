using System.Text;
using System.Text.Json.Nodes;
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
    private static MemberToolDefinitions ObserveDefinitions(string json) =>
        MemberToolDefinitions.Capture(JsonNode.Parse(json)!.AsArray());

    [Fact]
    public Task ToolObservationReadsTheActualPaginatedListingAndInvalidatesIt() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var scope = new MemberToolScope(opening.Pin, opening.Consumer, session.Id.Value, Guid.NewGuid());
            var observer = new MemberToolObserver(opening.ReaderScopes);
            var witness = new MemberToolObserver(opening.WriterScopes);
            var store = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority);
            var target = HttpDispatchTarget.Capture(opening.Target.Server);
            var watch = new MemberToolWatch(observer, scope);
            var cursors = new List<string?>();
            const string first = """{"tools":[{"name":"get_runbook","outputSchema":{"type":"string"}}],"nextCursor":"page 2"}""";
            const string second = """{"tools":[{"name":"guide","x-local":{"format":"plain"}}]}""";
            const string changed = "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/tools/list_changed\"}\n";
            var interruptPage = false;
            var page1 = first;
            var page2 = second;
            var backend = await MemberToolDefinitionTests.CreateBackendAsync(request =>
            {
                var cursor = request.Params?["cursor"]?.GetValue<string>();
                cursors.Add(cursor);
                var prefix = cursor is not null && interruptPage ? changed : "";
                return prefix + MemberToolDefinitionTests.ResultEnvelope(request, cursor is null ? page1 : page2);
            }, watch, opening.Pin.ServerId, session.Id.Value, async (_, _, ct) =>
            {
                var permission = await store.CheckHttpDispatchAsync(session.Id, session.AgentConnectionId, target, ct);
                return permission?.Invoke() == true;
            });
            Task Notify() => backend.OnInboundBytesAsync(Encoding.UTF8.GetBytes(changed), 0, default);
            async Task<MemberToolSnapshot> Discover()
            {
                var listing = await backend.ReadToolListingAsync(true, default);
                var saved = await witness.ReadAsync(scope, default);
                Assert.Equal(MemberToolStatus.Current, saved.Status);
                Assert.Equal(listing.Tools.Count, saved.Snapshot!.Count);
                return saved.Snapshot;
            }
            var initial = await Discover();
            Assert.Equal([null, "page 2"], cursors);
            Assert.Equal("string", initial.DefinitionOf("get_runbook")!.Value
                .GetProperty("outputSchema").GetProperty("type").GetString());
            Assert.Equal("plain", initial.DefinitionOf("guide")!.Value.GetProperty("x-local").GetProperty("format").GetString());
            await Notify();
            page1 = first.Replace("string", "number", StringComparison.Ordinal);
            var revised = await Discover();
            Assert.NotEqual(initial.GenerationOf("get_runbook"), revised.GenerationOf("get_runbook"));
            Assert.Equal(initial.GenerationOf("guide"), revised.GenerationOf("guide"));
            page1 = first;
            await Notify();
            var restored = await Discover();
            Assert.NotEqual(initial.GenerationOf("get_runbook"), restored.GenerationOf("get_runbook"));
            Assert.Equal(initial.GenerationOf("guide"), restored.GenerationOf("guide"));

            await Notify();
            await Notify();
            var gap = await Discover();
            Assert.NotEqual(restored.GenerationOf("guide"), gap.GenerationOf("guide"));
            foreach (var bad in new[] { """{"tools":[{"name":"get_runbook"}]}""", """{}""" })
            {
                page2 = bad;
                await Notify();
                await Assert.ThrowsAsync<InvalidOperationException>(() => backend.ReadToolListingAsync(true, default));
                Assert.Null((await witness.ReadAsync(scope, default)).Snapshot);
                await using var db = await opening.Databases.CreateDbContextAsync();
                var retained = await db.Set<MemberToolObservation>().AsNoTracking().SingleAsync();
                Assert.Equal("unavailable", retained.Status);
                Assert.True(gap.SameVersions(MemberToolSnapshot.Decode(retained.Snapshot!)));
            }
            page2 = second;
            var recovered = await Discover();
            Assert.NotEqual(gap.GenerationOf("guide"), recovered.GenerationOf("guide"));
            page1 = """{"tools":[]}""";
            Assert.Equal(0, (await Discover()).Count);
            page1 = first;
            var returned = await Discover();
            Assert.NotEqual(recovered.GenerationOf("get_runbook"), returned.GenerationOf("get_runbook"));
            Assert.NotEqual(recovered.GenerationOf("guide"), returned.GenerationOf("guide"));
            await using var view = await opening.Databases.CreateDbContextAsync();
            var row = await view.Set<MemberToolObservation>().SingleAsync();
            Assert.Equal(0, MemberToolSnapshot.Decode(row.Previous!).Count);

            // A list_changed on the wire between pages leaves no current evidence.
            // The ordinary service-wide listing still returns both tools.
            interruptPage = true;
            var interrupted = await backend.ReadToolListingAsync(true, default);
            Assert.Equal(2, interrupted.Tools.Count);
            Assert.Equal(MemberToolStatus.Unavailable, (await witness.ReadAsync(scope, default)).Status);
            interruptPage = false;
            var revalidated = await Discover();
            Assert.NotEqual(returned.GenerationOf("guide"), revalidated.GenerationOf("guide"));
        });

    [Fact]
    public Task ToolObservationRestartsAndRechecksTheAdmittedSession() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var original = new MemberToolScope(opening.Pin, opening.Consumer, session.Id.Value, Guid.NewGuid());
            var observer = new MemberToolObserver(opening.ReaderScopes);
            var definitions = ObserveDefinitions("""[{"name":"read"}]""");
            var previous = await observer.BeginAsync(original, default);
            var before = await observer.CompleteAsync(original, previous.Revision, definitions, default);
            Assert.Equal(MemberToolStatus.Current, before.Status);
            var fresh = new MemberToolObserver(opening.WriterScopes);
            var next = original with { ObserverId = Guid.NewGuid() };
            Assert.Equal(MemberToolStatus.Unavailable, (await fresh.ReadAsync(next, default)).Status);
            var pending = await fresh.BeginAsync(next, default);
            var after = await fresh.CompleteAsync(next, pending.Revision, definitions, default);
            Assert.NotNull(after.Snapshot);
            Assert.NotEqual(before.Snapshot!.GenerationOf("read"), after.Snapshot.GenerationOf("read"));
            Assert.Null((await observer.ReadAsync(original, default)).Snapshot);
            var abandoned = await fresh.BeginAsync(next, default);
            var recovered = await observer.BeginAsync(original, default);
            var current = await observer.CompleteAsync(original, recovered.Revision, definitions, default);
            Assert.NotNull(current.Snapshot);
            await fresh.FailAsync(next, abandoned.Revision, default);
            Assert.Equal(current.SnapshotId, (await fresh.ReadAsync(original, default)).SnapshotId);

            var waiting = await observer.BeginAsync(original, default);
            await Receiver(opening, session.Id).CloseAsync(SessionCloseReason.Revoked);
            Assert.NotNull(await opening.Policy.ResolveAsync(opening.Pin, opening.Consumer, session.SpaceId,
                session.McpServerId, default));
            Assert.Null((await observer.CompleteAsync(original, waiting.Revision, definitions, default)).Snapshot);
            Assert.Null((await fresh.ReadAsync(original, default)).Snapshot);
        });

    [Theory]
    [InlineData("withdraw")]
    [InlineData("source")]
    [InlineData("execution")]
    public Task ToolObservationRejectsLateResultsAfterAuthorityChanges(string change) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var scope = new MemberToolScope(opening.Pin, opening.Consumer, session.Id.Value, Guid.NewGuid());
            var recorder = new MemberToolObserver(opening.ReaderScopes);
            var attempt = await recorder.BeginAsync(scope, default);
            Assert.Equal(MemberToolStatus.Pending, attempt.Status);
            await using var db = await opening.Databases.CreateDbContextAsync();
            if (change == "withdraw") await opening.Withdraw();
            else
            {
                var row = await db.McpServers.SingleAsync(s => s.Id == scope.Pin.ServerId);
                if (change == "execution") row.AuthMode = McpServerAuthModes.Bearer;
                else row.RemoteUrl = "https://another-source.example.invalid/mcp";
                await db.SaveChangesAsync();
            }
            var result = await recorder.CompleteAsync(scope, attempt.Revision,
                ObserveDefinitions("""[{"name":"read"}]"""), default);
            Assert.Equal(MemberToolStatus.Unavailable, result.Status);
            Assert.Null((await recorder.ReadAsync(scope, default)).Snapshot);
            Assert.Null((await db.Set<MemberToolObservation>().AsNoTracking().SingleAsync()).Snapshot);
        });

    [Fact]
    public Task ToolObservationOnlyLatestAttemptCanPublishAcrossHosts() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var scope = new MemberToolScope(opening.Pin, opening.Consumer, session.Id.Value, Guid.NewGuid());
            var a = new MemberToolObserver(opening.ReaderScopes);
            var b = new MemberToolObserver(opening.WriterScopes);
            var first = await a.BeginAsync(scope, default);
            Assert.Equal(MemberToolStatus.Pending, first.Status);
            var second = await b.BeginAsync(scope, default);
            Assert.Equal(MemberToolStatus.Pending, second.Status);
            Assert.NotEqual(first.Revision, second.Revision);
            var def = ObserveDefinitions("""[{"name":"get_runbook","outputSchema":{"type":"string"}}]""");
            var current = await b.CompleteAsync(scope, second.Revision, def, default);
            Assert.Equal(MemberToolStatus.Current, current.Status);
            Assert.NotNull(current.SnapshotId);
            Assert.NotNull(current.Snapshot!.GenerationOf("get_runbook"));
            var old = ObserveDefinitions("""[{"name":"previous"}]""");
            Assert.Equal(MemberToolStatus.Unavailable,
                (await a.CompleteAsync(scope, first.Revision, old, default)).Status);
            await a.FailAsync(scope, first.Revision, default);
            await a.InvalidateAsync(scope, first.Revision, default);
            await b.FailAsync(scope, second.Revision, default);
            var reader = new MemberToolObserver(opening.ReaderScopes);
            var saved = await reader.ReadAsync(scope, default);
            Assert.Equal(current.SnapshotId, saved.SnapshotId);
            Assert.True(current.Snapshot.SameVersions(saved.Snapshot!));
            Assert.Null(saved.Snapshot!.DefinitionOf("previous"));

            var pending = await a.BeginAsync(scope, default);
            await b.InvalidateAsync(scope, pending.Revision, default);
            Assert.Equal(MemberToolStatus.Unavailable,
                (await a.CompleteAsync(scope, pending.Revision, old, default)).Status);
            Assert.Null((await reader.ReadAsync(scope, default)).Snapshot);
            await using var db = await opening.Databases.CreateDbContextAsync();
            var history = await db.Set<MemberToolObservation>().AsNoTracking().SingleAsync();
            Assert.Equal("unavailable", history.Status);
            Assert.Equal(current.SnapshotId, history.SnapshotId);
            Assert.True(current.Snapshot.SameVersions(MemberToolSnapshot.Decode(history.Snapshot!)));
        });
}
