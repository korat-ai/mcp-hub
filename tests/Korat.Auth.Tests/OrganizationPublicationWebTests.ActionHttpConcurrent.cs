using System.Text.Json.Nodes;
using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false, 2)]
    [InlineData(false, 4)]
    [InlineData(true, 2)]
    [InlineData(true, 4)]
    public Task RegisteredActionHttpConcurrentReturnsEachAuthorizedResultExactlyOnce(bool telemetry, int width) =>
        WithActionHttpEntryAsync(telemetry, async entry =>
        {
            var ids = new List<int>();
            for (var round = 0; round < 5; round++)
            {
                var clientIds = Enumerable.Range(0, width).Select(i => $"p{round}-{i}").ToArray();
                var calls = clientIds.Select(id => entry.SendAsync(WaiterRequest(id))).ToArray();
                var replies = await Task.WhenAll(calls).WaitAsync(entry.Token);
                Assert.All(replies, reply => Assert.Equal(200, reply.Status));

                // The worker's FIFO arrival order and the HTTP completion order
                // can differ. Match HTTP replies by the original caller ID.
                foreach (var (id, reply) in clientIds.Zip(replies))
                {
                    Assert.Empty(reply.SessionHandles);
                    var json = JsonNode.Parse(reply.Body)!;
                    Assert.Equal(id, json["id"]!.GetValue<string>());
                    Assert.Null(json["error"]);
                    AssertRunbookResult(json["result"]);
                    var selected = Assert.Single(entry.Selected.Where(result =>
                        result.ClientIdJson == JsonValue.Create(id)!.ToJsonString()));
                    Assert.False(selected.Source.IsRefusal);
                    Assert.Equal(SpaceMcpToolCallReason.Completed, selected.Reason);
                    Assert.Equal(selected.Bytes.ToByteArray(), reply.Content);
                    Assert.Single(entry.Output.Offered.Where(bytes => bytes.SequenceEqual(reply.Content)));
                    Assert.Single(entry.Output.Returned.Where(bytes => bytes.SequenceEqual(reply.Content)));
                }

                var returned = entry.Queue.ReturnedReplies.Skip(ids.Count).ToArray();
                Assert.Equal(width, returned.Length);
                foreach (var receipt in returned)
                {
                    var dispatch = receipt.Dispatch;
                    var id = checked((int)dispatch.RequestId);
                    Assert.DoesNotContain(id, ids);
                    ids.Add(id);
                    var original = await entry.Queue.ReadReplyAsync(id, refusal: false);
                    var selected = Assert.Single(entry.Selected.Where(result =>
                        result.Source.Dispatch.AttemptId == dispatch.AttemptId));
                    Assert.Equal(SpaceMcpToolCallReason.Completed, selected.Reason);
                    Assert.True(JsonNode.DeepEquals(JsonNode.Parse(selected.Source.Bytes.Span), original));
                    await AssertStartedAsync(entry.Source, dispatch);
                }
                entry.Queue.AssertNoReply();
                await AssertSelectedHttpTotalsAsync(entry, ids);
            }

            // Check each durable action output against its matching HTTP write,
            // independently of callback order and aggregate row counts.
            var writes = await entry.WritesAsync();
            await using var db = Database(entry.Writer);
            var outputs = await db.Set<MemberActionOutput>().AsNoTracking()
                .Where(o => o.ActivationId == entry.Member.Opening.Pin.ActivationId).ToListAsync(entry.Token);
            foreach (var selected in entry.Selected)
            {
                var dispatch = selected.Source.Dispatch;
                var http = Assert.Single(outputs.Where(o => o.AttemptId == dispatch.AttemptId && o.Stage == "http"));
                Assert.Equal(selected.Digest, http.Digest);
                Assert.Equal("returned", http.State);
                Assert.NotNull(http.InvokedAt);
                Assert.NotNull(http.FinishedAt);
                Assert.Single(outputs.Where(o => o.AttemptId == dispatch.AttemptId && o.Stage == "local"));
                var write = Assert.Single(writes.Where(w => w.AttemptId == http.ReservationId));
                Assert.Equal(dispatch.Evidence.ActivationId, write.ActivationId);
                Assert.Equal(dispatch.Evidence.GrantId, write.GrantId);
                Assert.Equal(dispatch.Evidence.Worker.ActivationVersion, write.ActivationVersion);
                Assert.NotNull(write.ConfirmedAt);
            }
            Assert.Empty(entry.Ordinary);
            await entry.AssertPeerAsync();
        });
}
