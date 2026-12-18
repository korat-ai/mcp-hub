using System.Text.Json.Nodes;
using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using ResponseHistory = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.ResponseHistory;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task RegisteredResponseRecoveryKeepsBothAttemptsAfterWithdrawalAndWorkerRestart()
    {
        var routes = new RegisteredRunbookRoutes();
        return WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var client = CreateRenewalClient(reader);
            var (org, _, member, peer) = await ApproveRegisteredRunbooksAsync(
                writer, reader, client, owner, reviewer, employee, colleague, clock);
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = budget.Token;
            var opening = member.Opening;
            var handle = await routes.OpenAsync(client, "/mcp", member.Tokens.Access!, member.Principal, async key =>
            {
                Assert.True(await opening.HandleAsync(key, ct));
                return await MemberCatalogTests.RunbookFixtureAsync(member.Principal, opening.Policy,
                    _ => Task.FromResult(RunbookResult));
            }, ct);
            // A registered initialization has already written, with no backend.
            // An application error follows the same outbound path.
            var error = await SendRegisteredRunbookAsync(client, "/mcp", member.Tokens.Access!,
                RunbooksWithCursor, handle, ct);
            Assert.Equal((200, true, 0), (error.Status, error.Summary.BodyBytes > 0, error.Summary.SessionHeaders));
            Assert.Equal(-32602, JsonNode.Parse(error.Body)!["error"]!["code"]!.GetValue<int>());
            await using var observer = Database(reader);
            var writes = observer.Set<MemberResponseWrite>().AsNoTracking().Where(w => w.Handle == handle);
            var coverage = observer.Set<MemberResponseCoverage>().AsNoTracking().Where(c => c.Handle == handle);
            Assert.Equal(2, await writes.CountAsync(w => w.ConfirmedAt != null, ct));
            Assert.Equal(2L, await coverage.Select(c => c.AttemptCount).SingleAsync(ct));
            Assert.False(await observer.Set<MemberBackendIntent>().AnyAsync(b => b.Handle == handle, ct));

            var otherHandle = MintIntentHandle();
            Assert.True(await opening.HandleAsync(otherHandle, ct));
            // Each request has its own ordinary authenticated principal. Hold
            // the coverage row until both admissions are waiting in PostgreSQL.
            var first = member.Principal.AdmitResponse;
            var second = (await CheckAdmissionAsync(reader, member.Tokens.Access!)).Principal?.AdmitResponse;
            Assert.NotNull(first);
            Assert.NotNull(second);
            await using var blocker = Database(writer);
            await using var gate = await blocker.Database.BeginTransactionAsync(ct);
            await blocker.Database.ExecuteSqlAsync($"""
                SELECT "Handle" FROM "MemberResponseCoverages" WHERE "Handle" = {handle} FOR UPDATE
                """, ct);
            var a = first(handle, ct);
            var b = second(handle, ct);
            try
            {
                await WaitForActivationLockAsync(observer, 2, ct, a, b);
                Assert.Equal(2L, await coverage.Select(c => c.AttemptCount).SingleAsync(ct));
            }
            finally
            {
                await gate.CommitAsync();
                await Task.WhenAll(a, b).WaitAsync(ct);
            }
            var one = Assert.IsType<MemberResponseAdmission>(await a);
            var two = Assert.IsType<MemberResponseAdmission>(await b);
            Assert.Equal(4L, await coverage.Select(c => c.AttemptCount).SingleAsync(ct));
            Assert.Equal(2, await writes.CountAsync(w => w.ConfirmedAt == null, ct));
            await opening.Withdraw().WaitAsync(ct);
            Assert.Null(await first(handle, ct));
            Assert.True(await peer.Principal.CanDeliverAsync(ct));

            async Task CheckRestartAsync(ResponseHistory expected)
            {
                // A fresh reader sees only committed history. It has no in-memory
                // knowledge of either dispatcher or the original grant decision.
                var page = await new MemberOpeningRecovery(opening.Databases)
                    .ReadAsync(org, opening.Pin.ActivationId, opening.Pin.GrantId, ct: ct);
                Assert.NotNull(page);
                Assert.Equal(2, page.Items.Count);
                Assert.Equal(expected, page.Items.Single(i => i.Handle == handle).ResponseWrites);
                Assert.Equal(ResponseHistory.NoWrites, page.Items.Single(i => i.Handle == otherHandle).ResponseWrites);
                Assert.All(page.Items, item => Assert.Null(item.Backend));
            }

            await CheckRestartAsync(ResponseHistory.Pending);
            async Task CheckWorkerAsync(int pending, int returned)
            {
                await MakeInvalidationDueAsync(opening.Databases, opening.Pin.ActivationId);
                var observations = new List<(int Pending, int Returned, int Empty)>();
                await RunRestartPassAsync(opening, new RestartTransports(), turn =>
                {
                    var page = turn.Page;
                    if (page.AggregatorAttempts != 0)
                        observations.Add((page.PendingResponses, page.ReturnedResponses, page.HandlesWithoutResponses));
                    return Task.CompletedTask;
                });
                Assert.Equal((pending, returned, 1), Assert.Single(observations));
            }
            await CheckWorkerAsync(1, 0);
            // Simulate independent server write completions and a repeated
            // acknowledgement. Neither callback is permission to send again.
            clock.Now = clock.Now.AddSeconds(1);
            await two.ConfirmAsync(ct);
            var firstTime = await writes.MaxAsync(w => w.ConfirmedAt, ct);
            Assert.Equal(1, await writes.CountAsync(w => w.ConfirmedAt == null, ct));
            await CheckRestartAsync(ResponseHistory.Pending);
            clock.Now = clock.Now.AddSeconds(1);
            await two.ConfirmAsync(ct);
            Assert.Equal(firstTime, await writes.MaxAsync(w => w.ConfirmedAt, ct));
            await CheckRestartAsync(ResponseHistory.Pending);
            await one.ConfirmAsync(ct);
            await CheckRestartAsync(ResponseHistory.AllReturned);
            await CheckWorkerAsync(0, 1);
            Assert.Equal(4, await writes.CountAsync(w => w.ConfirmedAt != null, ct));
            Assert.Null(await observer.Set<MemberActivation>().Where(x => x.Id == opening.Pin.ActivationId)
                .Select(x => x.InvalidationCompletedAt).SingleAsync(ct));
        }, readerCluster: routes.Cluster);
    }
}
