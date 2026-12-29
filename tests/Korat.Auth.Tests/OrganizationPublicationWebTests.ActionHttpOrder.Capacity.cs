using System.Text.Json.Nodes;
using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using static Korat.Persistence.Tests.MemberActionHistorySizeReader;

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

            var peerGrant = entry.Peer.Opening.Pin.GrantId;
            Assert.NotEqual(pin.GrantId, peerGrant);
            Assert.NotEqual(entry.Handle, entry.PeerHandle);
            var peerWrites = await ReadWritesAsync(entry.PeerHandle, peerGrant);
            Assert.Single(peerWrites);

            var ids = new List<int>();
            var admitted = await AssertSelectedHttpReplyAsync(entry, WaiterRequest(17), ids);
            var body = JsonNode.Parse(admitted.Bytes.Span)!;
            Assert.Equal(17, body["id"]!.GetValue<int>());
            AssertRunbookResult(body["result"]);
            await AssertSelectedHttpTotalsAsync(entry, ids);
            Assert.Equal(1L, await RecordedStartsAsync());
            await CheckPeerWritesAsync(0);
            var starts = db.Set<MemberActionStart>().AsNoTracking().Where(s => s.OrganizationId == organization);
            var first = await starts.SingleAsync(ct);
            var outputs = db.Set<MemberActionOutput>().AsNoTracking().Where(o => o.AttemptId == first.AttemptId);
            var originalOutputs = await outputs.ToArrayAsync(ct);

            // The original peer belongs to this organization. Open an independent
            // source, approval and registered session in the same database as well.
            using var owner = await SignInAsync(entry.Writer, "other-owner");
            using var reviewer = await SignInAsync(entry.Writer, "other-reviewer");
            using var employee = await SignInAsync(entry.Writer, "second-employee");
            var space = await EnableAsync(owner, "South");
            var south = space.OrganizationId!.Value;
            Assert.NotEqual(organization, south);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var source = await AddSourceAsync(entry.Writer, space.SpaceId, name: AdmissionSourceName);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
            var other = await ApproveRegisteredRunbookAsync(entry.Writer, entry.Reader, entry.Client, owner,
                employee, publication, entry.Clock, () => CloseRegisteredAssignmentAsync(owner, assignment));
            var handle = await entry.Routes.OpenAsync(entry.Client, "/mcp", other.Tokens.Access!, other.Principal,
                async key => await OpenRunbookAsync(other, key, ct, _ => Task.FromResult(AlternateRunbookResult)), ct);
            Assert.NotEqual(entry.Handle, handle);
            Assert.NotEqual(pin.GrantId, other.Opening.Pin.GrantId);

            var home = await SnapshotAsync(organization, entry.Handle, pin.GrantId);
            Assert.Equal((true, 1L, 1L), (home.Size.Present, home.Size.Starts, home.Size.HttpWrites));
            var neighbor = await SnapshotAsync(south, handle, other.Opening.Pin.GrantId);
            Assert.Equal(new HistorySize(true, OtherHttpWrites: 1,
                OtherHttpWriteBytes: FieldBytes(Assert.Single(neighbor.Writes))), neighbor.Size);

            const int batch = 4;
            var replies = 1;
            await CheckNeighborAsync();
            for (var round = 0; round < 2; round++)
            {
                for (var i = 0; i < batch; i++)
                {
                    await AssertRefusalAsync(17 + replies);
                    await CheckGrowthAsync(1, 0);
                }

                await AssertHistoryAsync();
                await CheckNeighborAsync();
            }

            entry.Queue.AssertReceived(entry.Source, ids.ToArray());
            Assert.Equal(replies, entry.Queue.OfferedReplies.Count);
            Assert.Equal(replies, entry.Queue.ReturnedReplies.Count);
            Assert.Equal(replies, entry.Dispatches.Count);
            Assert.All(entry.Dispatches,
                call => Assert.Equal(nameof(ISpaceMcpAggregatorGrain.DispatchMemberToolCallAsync), call));
            Assert.Equal(replies, entry.Output.Offered.Count);
            Assert.Equal(replies, entry.Output.Returned.Count);

            await entry.AssertPeerAsync();
            await CheckPeerWritesAsync(1);
            await entry.Member.Opening.Withdraw().WaitAsync(ct);
            await entry.Source.ExpectWorkerClosedAsync();
            Assert.Equal((404, 0, 0), (await entry.SendAsync(WaiterRequest(17 + replies))).Summary);
            await CheckPeerWritesAsync(0);
            await entry.AssertPeerAsync();
            await CheckPeerWritesAsync(1);
            Assert.Equal(replies, entry.Dispatches.Count);
            Assert.Equal(replies, entry.Output.Offered.Count);
            Assert.Equal(replies, entry.Output.Returned.Count);
            Assert.Equal(1 + replies, (await entry.WritesAsync()).Length);
            entry.Queue.AssertReceived(entry.Source, ids.ToArray());
            await AssertHistoryAsync();
            neighbor.AssertOrdinaryGrowth(await SnapshotAsync(south, handle, other.Opening.Pin.GrantId), 0);

            async Task<HttpHistorySnapshot> SnapshotAsync(Guid org, string key, string grant)
            {
                var writes = await ReadWritesAsync(key, grant);
                return new(Assert.IsType<HistorySize>(await ReadHistorySizeAsync(db, org)), writes);
            }

            async Task<MemberResponseWrite[]> ReadWritesAsync(string key, string grant)
            {
                var writes = await db.Set<MemberResponseWrite>().AsNoTracking()
                    .Where(w => w.Handle == key).ToArrayAsync(ct);
                Assert.All(writes, write =>
                {
                    Assert.NotNull(write.ConfirmedAt);
                    Assert.Equal(grant, write.GrantId);
                });
                Assert.Equal((long)writes.Length, await db.Set<MemberResponseCoverage>().Where(c => c.Handle == key)
                    .Select(c => c.AttemptCount).SingleAsync(ct));
                return writes;
            }

            async Task CheckPeerWritesAsync(int added)
            {
                // The organization total cannot detect a same-size change on another opening.
                var next = await ReadWritesAsync(entry.PeerHandle, peerGrant);
                Assert.Equal(peerWrites.Length + added, next.Length);
                foreach (var old in peerWrites)
                    Assert.Equivalent(old, Assert.Single(next, w => w.AttemptId == old.AttemptId), strict: true);
                peerWrites = next;
            }

            async Task CheckGrowthAsync(int refusals, int otherReplies)
            {
                var next = await SnapshotAsync(organization, entry.Handle, pin.GrantId);
                var nextNeighbor = await SnapshotAsync(south, handle, other.Opening.Pin.GrantId);
                home.AssertOrdinaryGrowth(next, refusals);
                neighbor.AssertOrdinaryGrowth(nextNeighbor, otherReplies);
                await CheckPeerWritesAsync(0);
                (home, neighbor) = (next, nextNeighbor);
            }

            async Task CheckNeighborAsync()
            {
                AssertRunbook(await ReadRegisteredRunbookAsync(entry.Client, "/mcp", other.Tokens.Access!, handle, ct),
                    alternate: true);
                await CheckGrowthAsync(0, 1);
            }

            async Task AssertRefusalAsync(int id)
            {
                var reply = await entry.SendAsync(WaiterRequest(id));
                Assert.Equal(200, reply.Status);
                AssertEmployeeCatalogError(JsonNode.Parse(reply.Body)!, id, -32000, "The observed tool is unavailable.");
                replies++;
                Assert.Equal(replies, entry.Selected.Count);
                var refusal = entry.Selected.Last();
                Assert.True(refusal.Source.IsRefusal);
                Assert.Equal(SpaceMcpToolCallReason.GrantUnavailable, refusal.Reason);
                Assert.Equal(refusal.Bytes.ToByteArray(), reply.Content);
                Assert.Equal(reply.Content, entry.Output.Returned.Last());
                var refused = refusal.Source.Dispatch;
                Assert.NotEqual(admitted.Source.Dispatch.AttemptId, refused.AttemptId);
                Assert.NotEqual(admitted.Source.Dispatch.RequestId, refused.RequestId);
                await entry.Queue.ReplyAsync(checked((int)refused.RequestId), allowed: false);
                Assert.False(await db.Set<MemberActionOutput>().AnyAsync(o => o.AttemptId == refused.AttemptId, ct));
            }

            async Task AssertHistoryAsync()
            {
                var start = await starts.SingleAsync(ct);
                Assert.Equivalent(first, start, strict: true);
                Assert.Equivalent(originalOutputs, await outputs.ToArrayAsync(ct), strict: true);
                Assert.Equal(admitted.Source.Dispatch.AttemptId, start.AttemptId);
                Assert.Equal("started", start.State);
                Assert.NotNull(start.FinishedAt);
                Assert.Equal(1L, await RecordedStartsAsync());
                Assert.Equal("returned", (await ReadHttpOutputAsync(entry, admitted))?.State);
            }
        });

    private sealed record HttpHistorySnapshot(HistorySize Size, MemberResponseWrite[] Writes)
    {
        internal void AssertOrdinaryGrowth(HttpHistorySnapshot next, int expected)
        {
            var added = next.Writes.ToDictionary(w => w.AttemptId);
            foreach (var old in Writes)
            {
                Assert.True(added.Remove(old.AttemptId, out var retained));
                Assert.Equivalent(old, retained, strict: true);
            }
            Assert.Equal(expected, added.Count);
            Assert.Equal(Size with
            {
                OtherHttpWrites = Size.OtherHttpWrites + expected,
                OtherHttpWriteBytes = Size.OtherHttpWriteBytes + added.Values.Sum(FieldBytes)
            }, next.Size);
        }
    }
}
