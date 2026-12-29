using System.Text.Json.Nodes;
using Korat.Cloud.Gateways;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task QueuedActionOrganizationBurstPreservesEachAttemptAndIndependentReplies() =>
        WithQueuedEmployeesAsync((first, _, _, otherOrg) =>
            WithQueuedConnectionAsync(first, (north, queue) =>
                WithQueuedConnectionAsync(otherOrg, async (south, quiet) =>
                {
                    var db = north.Card.Db;
                    Assert.Same(db, south.Card.Db);
                    var northTicket = await QueuedTicketAsync(north);
                    var southTicket = await QueuedTicketAsync(south);
                    Assert.Equal(northTicket.Admission.Pin.AccountId, southTicket.Admission.Pin.AccountId);
                    Assert.Equal(northTicket.Admission.Pin.ApplicationId, southTicket.Admission.Pin.ApplicationId);
                    Assert.Equal(northTicket.Admission.Pin.ClientId, southTicket.Admission.Pin.ClientId);
                    Assert.Equal(northTicket.Name, southTicket.Name);
                    Assert.NotEqual(northTicket.Scope.Organization, southTicket.Scope.Organization);
                    Assert.NotEqual(northTicket.Admission.Pin.GrantId, southTicket.Admission.Pin.GrantId);
                    Assert.NotEqual(northTicket.Admission.SessionId, southTicket.Admission.SessionId);
                    Assert.NotEqual(northTicket.Admission.ReceiverId, southTicket.Admission.ReceiverId);

                    // Distinguish responses even for identical numeric request IDs.
                    var southResult = JsonNode.Parse(RunbookResult)!;
                    var value = southResult["structuredContent"]!;
                    value["organization"] = "synthetic-south";
                    southResult["content"]![0]!["text"] = value.ToJsonString();
                    south.Transport.OverrideCallResult = southResult.ToJsonString();
                    var burst = Enumerable.Range(101, 16).Select(id => QueuedOffer(northTicket, id)).ToArray();
                    var marker = QueuedOffer(northTicket, 117);
                    var controls = new[] { 103, 101, 102, 117 }.Select(id => QueuedOffer(southTicket, id)).ToArray();
                    Assert.Equal(burst.Length + 1 + controls.Length,
                        burst.Append(marker).Concat(controls).Select(d => d.AttemptId).Distinct().Count());
                    var queued = new List<Task<FrameForwardOutcome>>();

                    async Task ConfirmAsync(InstalledConnection source, QueuedReads reads, MemberActionDispatch dispatch)
                    {
                        var id = checked((int)dispatch.RequestId);
                        if (source == south)
                        {
                            var reply = await reads.ReadReplyAsync(id, refusal: false);
                            Assert.Null(reply["error"]);
                            Assert.True(JsonNode.DeepEquals(southResult, reply["result"]));
                        }
                        else await reads.ReplyAsync(id, allowed: true);
                        await AssertStartedAsync(source, dispatch);
                        await WaitForOutputStateAsync(source, dispatch.AttemptId, "returned");
                    }

                    async Task<(MemberActionStart[] Starts, MemberActionOutput[] Outputs)> HistoryAsync(
                        MemberActionDispatch[] northStarted, MemberActionDispatch[] southStarted, bool held = false)
                    {
                        var starts = await db.Set<MemberActionStart>().AsNoTracking().ToArrayAsync(north.Token);
                        var outputs = await db.Set<MemberActionOutput>().AsNoTracking().ToArrayAsync(north.Token);
                        Assert.Equal(northStarted.Length + southStarted.Length, starts.Length);
                        Assert.Equal(starts.Length - (held ? 1 : 0), outputs.Length);
                        foreach (var (dispatch, ticket, reads) in northStarted.Select(d => (d, northTicket, queue))
                            .Concat(southStarted.Select(d => (d, southTicket, quiet))))
                        {
                            var start = Assert.Single(starts, r => r.AttemptId == dispatch.AttemptId);
                            Assert.Equal(ticket.Scope.Organization.Value, start.OrganizationId);
                            Assert.Equal(dispatch.Evidence.ActivationId, start.ActivationId);
                            Assert.Equal(dispatch.Evidence.GrantId, start.GrantId);
                            Assert.Equal(dispatch.Evidence.SessionId, start.SessionId);
                            Assert.Equal(dispatch.Evidence.Worker.ExecutionId, start.ExecutionId);
                            Assert.Equal(dispatch.Evidence.Worker.ActivationVersion, start.ActivationVersion);
                            Assert.Equal(dispatch.RequestId, start.RequestId);
                            Assert.Equal(dispatch.PolicyRevision, start.PolicyRevision);
                            Assert.Equal("started", start.State);
                            Assert.NotNull(start.FinishedAt);
                            if (held && dispatch == burst[0])
                            {
                                Assert.DoesNotContain(outputs, r => r.AttemptId == dispatch.AttemptId);
                                continue;
                            }
                            var output = Assert.Single(outputs, r => r.AttemptId == dispatch.AttemptId);
                            var reply = Assert.Single(reads.ReturnedReplies, r => r.Dispatch == dispatch);
                            Assert.Equal(start.ActivationId, output.ActivationId);
                            Assert.Equal(start.GrantId, output.GrantId);
                            Assert.Equal("local", output.Stage);
                            Assert.Equal("returned", output.State);
                            Assert.NotNull(output.InvokedAt);
                            Assert.NotNull(output.FinishedAt);
                            Assert.Equal(reply.Digest(), output.Digest);
                        }
                        return (starts, outputs);
                    }

                    static void AssertPreserved(
                        (MemberActionStart[] Starts, MemberActionOutput[] Outputs) earlier,
                        (MemberActionStart[] Starts, MemberActionOutput[] Outputs) later)
                    {
                        foreach (var start in earlier.Starts)
                            Assert.Equivalent(start, Assert.Single(later.Starts, r => r.AttemptId == start.AttemptId), strict: true);
                        foreach (var output in earlier.Outputs)
                            Assert.Equivalent(output, Assert.Single(later.Outputs, r => r.AttemptId == output.AttemptId), strict: true);
                    }

                    await quiet.SendAsync(controls[0]);
                    await ConfirmAsync(south, quiet, controls[0]);
                    var before = await HistoryAsync([], [controls[0]]);
                    var during = before;
                    await queue.WhileHeldAsync(north, burst[0], burst[1], async () =>
                    {
                        foreach (var dispatch in burst.Skip(2))
                        {
                            queued.Add(queue.ForwardAsync(dispatch));
                            await queue.WaitForEnqueueAsync(dispatch);
                        }
                        // 101 is in flight at North, and 102 is waiting in its queue.
                        foreach (var control in controls[1..3])
                        {
                            await quiet.SendAsync(control);
                            await ConfirmAsync(south, quiet, control);
                        }
                        quiet.AssertReceived(south, 103, 101, 102);
                        Assert.All(queued, call => Assert.False(call.IsCompleted));
                        Assert.Empty(queue.OfferedReplies);
                        during = await HistoryAsync([burst[0]], controls[..3], held: true);
                        AssertPreserved(before, during);
                    });

                    Assert.All(await Task.WhenAll(queued).WaitAsync(north.Token),
                        outcome => Assert.Equal(FrameForwardOutcome.Delivered, outcome));
                    foreach (var dispatch in burst) await ConfirmAsync(north, queue, dispatch);
                    var completed = await HistoryAsync(burst, controls[..3]);
                    AssertPreserved(during, completed);
                    await queue.SendAsync(burst[0]); // Replay the exact dispatch, including its attempt identity.
                    await queue.SendAsync(marker); // The next FIFO reply proves the replay has been processed.
                    await ConfirmAsync(north, queue, marker);
                    var allNorth = burst.Append(marker).ToArray();
                    var replayed = await HistoryAsync(allNorth, controls[..3]);
                    AssertPreserved(completed, replayed);

                    await quiet.SendAsync(controls[3]);
                    await ConfirmAsync(south, quiet, controls[3]);
                    var after = await HistoryAsync(allNorth, controls);
                    AssertPreserved(replayed, after);
                    queue.AssertReceived(north, allNorth.Select(d => checked((int)d.RequestId)).ToArray());
                    quiet.AssertReceived(south, 103, 101, 102, 117);
                    Assert.Equal(allNorth, queue.OfferedReplies.Select(r => r.Dispatch));
                    Assert.Equal(allNorth, queue.ReturnedReplies.Select(r => r.Dispatch));
                    Assert.Equal(controls, quiet.OfferedReplies.Select(r => r.Dispatch));
                    Assert.Equal(controls, quiet.ReturnedReplies.Select(r => r.Dispatch));
                    queue.AssertNoReply();
                    quiet.AssertNoReply();
                    queue.AssertNoOrdinaryReply();
                    quiet.AssertNoOrdinaryReply();
                })));
}
