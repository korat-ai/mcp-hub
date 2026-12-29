using System.Text.Json.Nodes;
using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RegisteredActionHttpFullHistoryKeepsTheAdmittedReplyAndRefusesTheNextStart(bool telemetry) =>
        WithActionHttpEntryAsync(telemetry, async entry =>
        {
            var ct = entry.Token;
            var pin = entry.Member.Opening.Pin;
            await using var db = Database(entry.Writer);
            var organization = await (
                from activation in db.Set<MemberActivation>()
                join request in db.Set<MemberServiceRequest>() on activation.RequestId equals request.Id
                where activation.Id == pin.ActivationId && activation.GrantId == pin.GrantId
                select request.OrganizationId).SingleAsync(ct);
            Assert.False(await db.Set<MemberActionStart>().AnyAsync(s => s.OrganizationId == organization, ct));
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "MemberActionStartCapacity" ("OrganizationId", "MaximumStarts")
                VALUES ({organization}, 1)
                """, ct));

            Task<long> RecordedStartsAsync() => db.Database.SqlQuery<long>($"""
                SELECT "RecordedStarts" AS "Value" FROM "MemberActionStartCapacity" WHERE "OrganizationId" = {organization}
                """).SingleAsync(ct);
            Assert.Equal(0L, await RecordedStartsAsync());

            var ids = new List<int>();
            var admitted = await AssertSelectedHttpReplyAsync(entry, WaiterRequest(17), ids);
            var body = JsonNode.Parse(admitted.Bytes.Span)!;
            Assert.Equal(17, body["id"]!.GetValue<int>());
            AssertRunbookResult(body["result"]);
            await AssertSelectedHttpTotalsAsync(entry, ids);
            Assert.Equal(1L, await RecordedStartsAsync());

            var reply = await entry.SendAsync(WaiterRequest(18));
            Assert.Equal(200, reply.Status);
            AssertEmployeeCatalogError(JsonNode.Parse(reply.Body)!, 18, -32000, "The observed tool is unavailable.");
            Assert.Equal(2, entry.Selected.Count);
            var refusal = entry.Selected.Last();
            Assert.True(refusal.Source.IsRefusal);
            Assert.Equal(SpaceMcpToolCallReason.GrantUnavailable, refusal.Reason);
            Assert.Equal(refusal.Bytes.ToByteArray(), reply.Content);
            var refused = refusal.Source.Dispatch;
            Assert.NotEqual(admitted.Source.Dispatch.AttemptId, refused.AttemptId);
            Assert.NotEqual(admitted.Source.Dispatch.RequestId, refused.RequestId);
            await entry.Queue.ReplyAsync(checked((int)refused.RequestId), allowed: false);
            entry.Queue.AssertReceived(entry.Source, ids.ToArray());
            Assert.Equal(2, entry.Queue.OfferedReplies.Count);
            Assert.Equal(2, entry.Queue.ReturnedReplies.Count);
            Assert.Equal(2, entry.Dispatches.Count);
            Assert.All(entry.Dispatches,
                call => Assert.Equal(nameof(ISpaceMcpAggregatorGrain.DispatchMemberToolCallAsync), call));
            Assert.Equal(2, entry.Output.Offered.Count);
            Assert.Equal(2, entry.Output.Returned.Count);
            Assert.Equal(reply.Content, entry.Output.Returned.Last());

            var writes = await entry.WritesAsync();
            Assert.Equal(3, writes.Length); // initialization, admitted result, ordinary refusal
            Assert.All(writes, write => Assert.NotNull(write.ConfirmedAt));
            Assert.Equal((long)writes.Length, await db.Set<MemberResponseCoverage>().Where(c => c.Handle == entry.Handle)
                .Select(c => c.AttemptCount).SingleAsync(ct));
            Assert.False(await db.Set<MemberActionOutput>().AnyAsync(o => o.AttemptId == refused.AttemptId, ct));
            await AssertHistoryAsync();

            await entry.AssertPeerAsync();
            await entry.Member.Opening.Withdraw().WaitAsync(ct);
            await entry.Source.ExpectWorkerClosedAsync();
            Assert.Equal((404, 0, 0), (await entry.SendAsync(WaiterRequest(19))).Summary);
            await entry.AssertPeerAsync();
            Assert.Equal(2, entry.Dispatches.Count);
            Assert.Equal(2, entry.Output.Offered.Count);
            Assert.Equal(2, entry.Output.Returned.Count);
            Assert.Equal(3, (await entry.WritesAsync()).Length);
            entry.Queue.AssertReceived(entry.Source, ids.ToArray());
            await AssertHistoryAsync();

            async Task AssertHistoryAsync()
            {
                var start = await db.Set<MemberActionStart>().AsNoTracking()
                    .SingleAsync(s => s.OrganizationId == organization, ct);
                Assert.Equal(admitted.Source.Dispatch.AttemptId, start.AttemptId);
                Assert.Equal("started", start.State);
                Assert.NotNull(start.FinishedAt);
                Assert.Equal(1L, await RecordedStartsAsync());
                Assert.Equal("returned", (await ReadHttpOutputAsync(entry, admitted))?.State);
            }
        });
}
