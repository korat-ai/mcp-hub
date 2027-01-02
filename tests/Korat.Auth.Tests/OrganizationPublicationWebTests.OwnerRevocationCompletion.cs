using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Orleans;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OwnerRevocationCompletionAfterRestartPreservesFreshApproval(bool reapproveBeforeCheckpoint) =>
        WithRegisteredEntryAsync(async (writer, reader, _, businessClock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var ownerOnReader = owner with { Client = ConsentBrowser(reader, owner) };
            using var employeeOnReader = employee with { Client = ConsentBrowser(reader, employee) };
            using var client = CreateRenewalClient(reader);
            var accounts = await OpenQueuedRemovalAccountsAsync(writer, reader, client, owner, reviewer,
                employee, colleague, businessClock, RemovalScope.OwnerRevocation);
            var original = accounts.Member;
            var opening = original.Opening;
            var id = opening.Pin.ActivationId;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = deadline.Token;
            await using var db = await opening.Databases.CreateDbContextAsync(ct);
            var activations = db.Set<MemberActivation>().AsNoTracking();
            var progress = db.Set<MemberInvalidationProgress>().AsNoTracking();
            var audits = db.AuditEvents.AsNoTracking().Where(a => a.Action == AuditActions.MemberInvalidationCompleted);

            Task<MemberActivation> ActivationAsync(RegisteredRunbookApproval approval) =>
                activations.SingleAsync(a => a.Id == approval.Opening.Pin.ActivationId, ct);

            async Task<RequestRow> WithdrawalAsync(string expected)
            {
                var row = await AssertWithdrawalCheckAsync(owner, employee, original.RequestId, expected);
                Assert.Equal(row, await AssertWithdrawalCheckAsync(ownerOnReader, employeeOnReader,
                    original.RequestId, expected));
                return row;
            }

            var issued = await ActivationAsync(original);
            var peer = await ActivationAsync(accounts.Peer);
            async Task AssertNoOpeningsAsync()
            {
                var coverage = await db.Set<MemberOpeningCoverage>().AsNoTracking()
                    .SingleAsync(c => c.ActivationId == id, ct);
                Assert.Equal((opening.Pin.GrantId, issued.Version, 0L),
                    (coverage.GrantId, coverage.ActivationVersion, coverage.HandleCount));
                Assert.False(await db.Set<MemberHandleIntent>().AnyAsync(ct));
                Assert.False(await db.Sessions.AnyAsync(ct));
            }

            await AssertNoOpeningsAsync();
            await accounts.Revoke();
            var withdrawn = await WithdrawalAsync("pending");
            var retired = await ActivationAsync(original);
            Assert.NotNull(retired.RevokedAt);
            Assert.Equal("owner_revoked", retired.RevocationReason);
            Assert.Null(retired.InvalidationCompletedAt);
            var queued = await progress.SingleAsync(ct);
            Assert.Equal((accounts.Organization, id), (queued.OrganizationId, queued.ActivationId));
            Assert.False(queued.RegistryDone);
            Assert.False(queued.BackendDone);
            Assert.Null(queued.ClaimId);

            async Task<(RegisteredRunbookApproval, MemberActivation)> ReapproveAsync()
            {
                var approval = await accounts.Reapprove();
                return (approval, await ActivationAsync(approval));
            }

            (RegisteredRunbookApproval, MemberActivation)? early =
                reapproveBeforeCheckpoint ? await ReapproveAsync() : null;
            Assert.Equal(withdrawn, await WithdrawalAsync("pending"));

            var registry = RecoveryRegistry();
            var registryReads = 0;
            var cluster = InvalidationFake<IClusterClient>((method, args) =>
            {
                if (method.Name == "GetGrain" && method.IsGenericMethod &&
                    method.GetGenericArguments().Single() == typeof(ISpaceMcpConsumerSessionsGrain) &&
                    Equals(args![0], opening.Consumer.Value))
                {
                    Interlocked.Increment(ref registryReads);
                    return registry;
                }
                throw new NotSupportedException(method.Name);
            });
            var clock = new IdleNotificationClock(businessClock.Now.AddSeconds(1));
            IHost Host() => RegisteredCompletionHost(opening.Databases, clock, cluster, enabled: true);
            using var turns = new RecoveryMeasurements();
            using var openings = new RecoveryMeasurements(name: "korat.member.recovery.openings");

            using (var first = Host())
            {
                await first.StartAsync(ct);
                try
                {
                    await AdvanceRecoveryAsync(clock, RecoveryPoll, RecoveryContinue, ct);
                    var saved = await progress.SingleAsync(ct);
                    Assert.Equal((accounts.Organization, id), (saved.OrganizationId, saved.ActivationId));
                    Assert.True(saved.RegistryDone);
                    Assert.False(saved.BackendDone);
                    Assert.Null(saved.ClaimId);
                    Assert.Equal(1, Volatile.Read(ref registryReads));
                    Assert.Null((await ActivationAsync(original)).InvalidationCompletedAt);
                    Assert.False(await audits.AnyAsync(ct));
                    Assert.Equal(withdrawn, await WithdrawalAsync("pending"));
                    turns.AssertOutcomes("checkpointed");
                }
                finally { await first.StopAsync(ct); }
            }

            var (fresh, replacement) = early ?? await ReapproveAsync();
            Assert.Equal(original.PublicationId, fresh.PublicationId);
            Assert.Equal(opening.Consumer, fresh.Opening.Consumer);
            Assert.Equal(accounts.Assignment, replacement.AssignmentId);

            async Task AssertSurvivorsAsync()
            {
                Assert.Equivalent(peer, await ActivationAsync(accounts.Peer), strict: true);
                Assert.Equivalent(replacement, await ActivationAsync(fresh), strict: true);
                await accounts.CheckReapproved();
            }

            await AssertSurvivorsAsync();
            Assert.Equal(withdrawn, await WithdrawalAsync("pending"));
            Assert.True((await progress.SingleAsync(ct)).RegistryDone);
            Assert.Null((await ActivationAsync(original)).InvalidationCompletedAt);
            Assert.False(await audits.AnyAsync(ct));

            using (var restarted = Host())
            {
                await restarted.StartAsync(ct);
                try
                {
                    await AdvanceRecoveryAsync(clock, RecoveryPoll, RecoveryContinue, ct);
                    turns.AssertOutcomes("checkpointed", "completed");
                    openings.AssertOutcomes("no_openings");
                    Assert.Equal(1, Volatile.Read(ref registryReads));
                    await AssertInvalidationCompletionAsync(db, id, ct);
                    Assert.Equal(retired.RevokedAt, (await ActivationAsync(original)).RevokedAt);
                    await AssertSurvivorsAsync();
                    Assert.Equal(withdrawn with { WithdrawalCheck = "completed" }, await WithdrawalAsync("completed"));
                }
                finally { await restarted.StopAsync(ct); }
            }

            var completed = await ActivationAsync(original);
            var completion = await audits.SingleAsync(ct);
            Assert.Equal(opening.Pin.SpaceId, completion.SpaceId);
            using (var replay = Host())
            {
                await replay.StartAsync(ct);
                try
                {
                    await AdvanceRecoveryAsync(clock, RecoveryPoll, RecoveryPoll, ct);
                    turns.AssertOutcomes("checkpointed", "completed", "idle");
                    openings.AssertOutcomes("no_openings");
                    Assert.Equal(1, Volatile.Read(ref registryReads));
                    await AssertInvalidationCompletionAsync(db, id, ct);
                    Assert.Equivalent(completed, await ActivationAsync(original), strict: true);
                    Assert.Equal(withdrawn with { WithdrawalCheck = "completed" }, await WithdrawalAsync("completed"));
                    Assert.Equivalent(completion, await audits.SingleAsync(ct), strict: true);
                    await AssertSurvivorsAsync();
                    Assert.False(await original.Principal.CanDeliverAsync(ct));
                    var denied = await CheckAdmissionAsync(reader, original.Tokens.Access!);
                    Assert.Null(denied.Principal);
                    Assert.Equal(StatusCodes.Status401Unauthorized, denied.Status);
                    Assert.True(denied.HasChallenge);
                    await AssertRenewalGrantStatusAsync(reader, id, GrantStatus.Revoked);
                    foreach (var survivor in new[] { accounts.Peer, fresh })
                    {
                        Assert.True(await survivor.Principal.CanDeliverAsync(ct));
                        var admitted = await CheckAdmissionAsync(reader, survivor.Tokens.Access!);
                        Assert.Equal(StatusCodes.Status200OK, admitted.Status);
                        Assert.False(admitted.HasChallenge);
                        Assert.Equal(survivor.Opening.Pin, Assert.IsType<SpaceMcpPrincipal>(admitted.Principal).Member);
                        await AssertRenewalGrantStatusAsync(reader, survivor.Opening.Pin.ActivationId, GrantStatus.Active);
                    }
                    await AssertNoOpeningsAsync();
                }
                finally { await replay.StopAsync(ct); }
            }
        });
}
