using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task RegisteredResponseOrderExpiresDuringAdmissionAndAllowsANewReadAfterRenewal()
    {
        var routes = new RegisteredRunbookRoutes();
        return WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var client = CreateRenewalClient(reader);
            var (_, _, member, _) = await ApproveRegisteredRunbooksAsync(
                writer, reader, client, owner, reviewer, employee, colleague, clock);
            var validated = await ValidateRenewalAccessAsync(writer, member.Tokens.Access!, employee.Id,
                AdmissionResource, offline: true);
            var evidence = Assert.IsType<MemberAccessEvidence>(
                MemberAccessEvidence.Parse(validated, new Uri(ConsentOrigin), AdmissionResource));
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = budget.Token;
            var reads = 0;
            var handle = await routes.OpenAsync(client, "/mcp", member.Tokens.Access!, member.Principal, async key =>
            {
                Assert.True(await member.Opening.HandleAsync(key, ct));
                return await MemberCatalogTests.RunbookFixtureAsync(member.Principal, member.Opening.Policy, _ =>
                {
                    Interlocked.Increment(ref reads);
                    return Task.FromResult(RunbookResult);
                });
            }, ct);

            // The source has replied. Advance only the test clock during the last
            // database read. Expiry of this request must leave the assignment intact.
            await using var observer = Database(reader);
            await using var control = Database(writer);
            await using var gate = await control.Database.BeginTransactionAsync(ct);
            await control.Database.ExecuteSqlRawAsync("""LOCK TABLE "MemberHandleIntents" IN ACCESS EXCLUSIVE MODE""", ct);
            var read = SendRegisteredRunbookAsync(client, "/mcp", member.Tokens.Access!, ReadRunbook, handle, ct);
            try
            {
                await WaitForActivationLockAsync(observer, 1, ct, read);
                Assert.Equal(1, Volatile.Read(ref reads));
                Assert.True(clock.Now < evidence.ExpiresAt);
                clock.Now = evidence.ExpiresAt;
            }
            finally
            {
                await gate.CommitAsync();
                await read.WaitAsync(ct);
            }
            Assert.Equal((404, 0, 0), (await read).Summary);
            var attempts = observer.Set<MemberResponseWrite>().AsNoTracking().Where(w => w.Handle == handle);
            Assert.Equal(1, await attempts.CountAsync(ct));
            using var renewal = CreateRenewalClient(writer);
            var fresh = await RotateRenewalAsync(renewal, member.Tokens.Refresh!);
            AssertRenewalSuccess(fresh, offline: true);
            AssertRunbook(await ReadRegisteredRunbookAsync(client, "/mcp", fresh.Access!, handle, ct));
            Assert.Equal(2, await attempts.CountAsync(w => w.ConfirmedAt != null, ct));
            Assert.Equal(2, Volatile.Read(ref reads));
        }, readerCluster: routes.Cluster);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RegisteredResponseOrderSerializesAdmissionWithAssignmentClosure(bool closeFirst)
    {
        var routes = new RegisteredRunbookRoutes();
        return WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var client = CreateRenewalClient(reader);
            var (_, _, member, peer) = await ApproveRegisteredRunbooksAsync(
                writer, reader, client, owner, reviewer, employee, colleague, clock);
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = budget.Token;
            var reads = 0;
            var handle = await routes.OpenAsync(client, "/mcp", member.Tokens.Access!, member.Principal, async key =>
            {
                Assert.True(await member.Opening.HandleAsync(key, ct));
                return await MemberCatalogTests.RunbookFixtureAsync(member.Principal, member.Opening.Policy, _ =>
                {
                    Interlocked.Increment(ref reads);
                    return Task.FromResult(RunbookResult);
                });
            }, ct);
            var sibling = await routes.OpenAsync(client, "/mcp", peer.Tokens.Access!, peer.Principal, async key =>
            {
                Assert.True(await peer.Opening.HandleAsync(key, ct));
                return await MemberCatalogTests.RunbookFixtureAsync(peer.Principal, peer.Opening.Policy,
                    _ => Task.FromResult(AlternateRunbookResult));
            }, ct);

            // Exercise the authority directly so the dispatcher's binding check cannot mask a wrong handle.
            var admit = member.Principal.AdmitResponse;
            Assert.NotNull(admit);
            Assert.Null(await admit(sibling, ct));
            Assert.Null(await admit(MintIntentHandle(), ct));

            await using var observer = Database(reader);
            var activation = member.Opening.Pin.ActivationId;
            var assignment = await observer.Set<MemberActivation>().Where(a => a.Id == activation)
                .Select(a => a.AssignmentId).SingleAsync(ct);
            await using var control = Database(writer);
            if (closeFirst) await InstallOwnerCloseCommitGateAsync(control, onInvitation: true, ct);
            await using var gate = await control.Database.BeginTransactionAsync(ct);
            // Pause closure at its deferred commit trigger, or admission at its handle read
            // after it has pinned the assignment. Both gates are local to this temporary database.
            if (closeFirst)
                await control.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(21079)", ct);
            else
                await control.Database.ExecuteSqlRawAsync("""LOCK TABLE "MemberHandleIntents" IN ACCESS EXCLUSIVE MODE""", ct);

            Task<RegisteredRunbookResponse> ReadAsync() =>
                SendRegisteredRunbookAsync(client, "/mcp", member.Tokens.Access!, ReadRunbook, handle, ct);
            Task? close = null;
            Task<RegisteredRunbookResponse>? read = null;
            try
            {
                Task first = closeFirst ? (close = member.Opening.Withdraw()) : (read = ReadAsync());
                await WaitForActivationLockAsync(observer, 1, ct, first);
                var gatePid = ((NpgsqlConnection)control.Database.GetDbConnection()).ProcessID;
                var firstPid = await observer.Database.SqlQuery<int>($"""
                    SELECT pid AS "Value" FROM pg_stat_activity
                    WHERE datname = current_database() AND {gatePid} = ANY(pg_blocking_pids(pid))
                    """).SingleAsync(ct);

                Task second = closeFirst ? (read = ReadAsync()) : (close = member.Opening.Withdraw());
                await WaitForActivationLockAsync(observer, 2, ct, first, second);
                Assert.True(await IsSessionBoundaryBlockerAsync(observer, firstPid, ct));
                Assert.Equal(1, Volatile.Read(ref reads));
                Assert.Null(await ReadOwnerAssignmentCloseAsync(observer, assignment));
                Assert.False(await observer.Set<MemberInvalidationProgress>().AnyAsync(ct));
                Assert.False(first.IsCompleted);
                Assert.False(second.IsCompleted);
            }
            finally
            {
                await gate.CommitAsync();
                await Task.WhenAll(close ?? Task.CompletedTask, read ?? Task.CompletedTask).WaitAsync(ct);
            }

            var response = await read!;
            if (closeFirst) Assert.Equal((404, 0, 0), response.Summary);
            else
            {
                Assert.Equal(0, response.Summary.SessionHeaders);
                AssertRunbook((response.Status, response.Body));
            }

            Assert.NotNull(await ReadOwnerAssignmentCloseAsync(observer, assignment));
            var queued = await observer.Set<MemberInvalidationProgress>().Select(i => i.ActivationId).SingleAsync(ct);
            Assert.True(queued == activation);
            Assert.Null(await admit(handle, ct));
            var attempts = observer.Set<MemberResponseWrite>().AsNoTracking().Where(w => w.Handle == handle);
            Assert.Equal(closeFirst ? 1 : 2, await attempts.CountAsync(ct));
            Assert.False(await attempts.AnyAsync(w => w.ConfirmedAt == null, ct));
            AssertRunbook(await ReadRegisteredRunbookAsync(client, "/mcp", peer.Tokens.Access!, sibling, ct), alternate: true);
        }, readerCluster: routes.Cluster);
    }
}
