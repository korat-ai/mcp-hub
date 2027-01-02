using System.Collections.Concurrent;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Orleans;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OwnerRevocationAfterRestartWaitsForSelectedAppResponse(bool revokeSecond) =>
        WithRegisteredEntryAsync(async (writer, reader, _, businessClock) =>
        {
            const string secondClientId = "synthetic-second-runbooks-editor";
            await RegisterConsentClientAsync(writer, secondClientId);
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var ownerOnReader = owner with { Client = ConsentBrowser(reader, owner) };
            using var employeeOnReader = employee with { Client = ConsentBrowser(reader, employee) };
            using var firstClient = CreateRenewalClient(reader);
            using var secondClient = CreateRenewalClient(reader);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = deadline.Token;

            var space = await EnableAsync(owner);
            var organization = space.OrganizationId!.Value;
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var server = await AddSourceAsync(writer, space.SpaceId, name: AdmissionSourceName);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, server.Id.Value);
            Task CloseAssignmentAsync() => throw new InvalidOperationException("Only the selected approval is revoked.");
            var first = await ApproveRegisteredRunbookAsync(writer, reader, firstClient, owner, employee,
                publication, businessClock, CloseAssignmentAsync);
            var second = await ApproveRegisteredRunbookAsync(writer, reader, secondClient, owner, employee,
                publication, businessClock, CloseAssignmentAsync, clientId: secondClientId);
            Assert.NotEqual(first.RequestId, second.RequestId);
            Assert.Equal(publication, first.PublicationId);
            Assert.Equal(publication, second.PublicationId);
            var firstPin = first.Opening.Pin;
            var secondPin = second.Opening.Pin;
            Assert.Equal((owner.Id, employee.Id, space.SpaceId, server.Id.Value),
                (firstPin.OwnerId, firstPin.AccountId, firstPin.SpaceId, firstPin.ServerId));
            Assert.Equal((firstPin.OwnerId, firstPin.AccountId, firstPin.SpaceId, firstPin.ServerId),
                (secondPin.OwnerId, secondPin.AccountId, secondPin.SpaceId, secondPin.ServerId));
            Assert.Equal((ConsentClientId, secondClientId), (firstPin.ClientId, secondPin.ClientId));
            Assert.NotEqual(firstPin.ApplicationId, secondPin.ApplicationId);
            Assert.NotEqual(firstPin.ActivationId, secondPin.ActivationId);
            Assert.NotEqual(firstPin.GrantId, secondPin.GrantId);
            Assert.NotEqual(first.Opening.Consumer, second.Opening.Consumer);

            var (original, peer) = revokeSecond ? (second, first) : (first, second);
            var opening = original.Opening;
            var id = opening.Pin.ActivationId;

            async Task<(string Handle, MemberReceiverReservation Receiver, MemberResponseAdmission Response)> AdmitAsync(
                RegisteredRunbookApproval approval)
            {
                var handle = MintIntentHandle();
                var receiver = await ReserveReceiverAsync(approval.Opening, handle, ct);
                Assert.True(await receiver.StartAsync(ct));
                var response = Assert.IsType<MemberResponseAdmission>(await approval.Principal.AdmitResponse!(handle, ct));
                Assert.True(await receiver.IsIndexedAsync(ct));
                return (handle, receiver, response);
            }

            var pending = await AdmitAsync(original);
            var surviving = await AdmitAsync(peer);
            Assert.NotEqual(pending.Handle, surviving.Handle);
            await using var db = await opening.Databases.CreateDbContextAsync(ct);
            var activations = db.Set<MemberActivation>().AsNoTracking();
            var progress = db.Set<MemberInvalidationProgress>().AsNoTracking();
            var writes = db.Set<MemberResponseWrite>().AsNoTracking();
            var audits = db.AuditEvents.AsNoTracking().Where(a => a.Action == AuditActions.MemberInvalidationCompleted);

            var peerActivation = await activations.SingleAsync(a => a.Id == peer.Opening.Pin.ActivationId, ct);
            var peerGrant = await db.Grants.AsNoTracking().SingleAsync(g => g.Id == peer.Opening.Pin.GrantId, ct);
            Assert.Null(peerActivation.RevokedAt);
            Assert.Equal(GrantStatus.Active, peerGrant.Status);

            var originalWrite = await writes.SingleAsync(w => w.Handle == pending.Handle, ct);
            var peerWrite = await writes.SingleAsync(w => w.Handle == surviving.Handle, ct);
            Assert.Equal((id, opening.Pin.GrantId, opening.Consumer.Value),
                (originalWrite.ActivationId, originalWrite.GrantId, originalWrite.ConsumerId));
            Assert.Equal((peer.Opening.Pin.ActivationId, peer.Opening.Pin.GrantId, peer.Opening.Consumer.Value),
                (peerWrite.ActivationId, peerWrite.GrantId, peerWrite.ConsumerId));
            Assert.Null(originalWrite.ConfirmedAt);
            Assert.Null(peerWrite.ConfirmedAt);
            Assert.False(await db.Set<MemberBackendIntent>().AnyAsync(ct));
            Assert.False(await db.Sessions.AnyAsync(ct));

            var rows = (await ReadRequestsAsync(owner)).Received;
            var approved = Assert.Single(rows, row => row.Id == original.RequestId);
            var peerRequest = Assert.Single(rows, row => row.Id == peer.RequestId);
            Assert.Equal("approved", approved.Status);
            Assert.Equal("approved", peerRequest.Status);
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, approved, "revoke"));
            var retired = await activations.SingleAsync(a => a.Id == id, ct);
            Assert.NotNull(retired.RevokedAt);
            Assert.Equal("owner_revoked", retired.RevocationReason);
            Assert.Null(retired.InvalidationCompletedAt);

            async Task<RequestRow> WithdrawalAsync(string expected)
            {
                var row = await AssertWithdrawalCheckAsync(owner, employee, original.RequestId, expected);
                Assert.Equal(row, await AssertWithdrawalCheckAsync(ownerOnReader, employeeOnReader, original.RequestId, expected));
                return row;
            }

            var withdrawn = await WithdrawalAsync("pending");
            Assert.False(await original.Principal.CanDeliverAsync(ct));
            Assert.Null(await original.Principal.AdmitResponse!(pending.Handle, ct));

            // Only the acknowledgement of the already admitted write is outstanding.
            await pending.Receiver.CloseIndexAsync(ct);
            await pending.Receiver.ConfirmAsync(ct);
            Assert.False(await pending.Receiver.IsIndexedAsync(ct));
            var history = Assert.IsType<MemberOpeningRecovery.Page>(await new MemberOpeningRecovery(opening.Databases)
                .ReadAsync(organization, id, opening.Pin.GrantId, ct: ct));
            var item = Assert.Single(history.Items);
            Assert.Equal(pending.Handle, item.Handle);
            Assert.Null(item.Backend);
            Assert.Equal(MemberOpeningRecovery.ResponseHistory.Pending, item.ResponseWrites);
            Assert.Equal(MemberOpeningRecovery.ReceiverHistory.Drained, item.Receiver);
            Assert.Equal(MemberOpeningRecovery.RegistrationHistory.Closed, item.Registration);

            async Task AssertPeerAsync()
            {
                Assert.Equivalent(peerActivation,
                    await activations.SingleAsync(a => a.Id == peerActivation.Id, ct), strict: true);
                Assert.Equivalent(peerGrant,
                    await db.Grants.AsNoTracking().SingleAsync(g => g.Id == peerGrant.Id, ct), strict: true);
                Assert.Equal(peerRequest, Assert.Single((await ReadRequestsAsync(owner)).Received, row => row.Id == peer.RequestId));
                Assert.Equal(peerRequest, Assert.Single((await ReadRequestsAsync(employee)).Sent, row => row.Id == peer.RequestId));
                Assert.True(await peer.Principal.CanDeliverAsync(ct));
                Assert.True(await surviving.Receiver.IsIndexedAsync(ct));
            }

            async Task<SavedCheck> AssertPendingAsync()
            {
                var row = await progress.SingleAsync(ct);
                Assert.Equal((organization, id), (row.OrganizationId, row.ActivationId));
                Assert.Null(row.ClaimId);
                Assert.Null((await activations.SingleAsync(a => a.Id == id, ct)).InvalidationCompletedAt);
                Assert.False(await audits.AnyAsync(ct));
                Assert.Equivalent(originalWrite, await writes.SingleAsync(w => w.Handle == pending.Handle, ct), strict: true);
                Assert.False(await pending.Receiver.IsIndexedAsync(ct));
                var check = Assert.IsType<SavedCheck>(await ReadCheckAsync(opening, ct));
                Assert.Equal((organization, "confirmation", false), (check.OrganizationId, check.Reason, check.HistoryIncomplete));
                Assert.Equal(withdrawn, await WithdrawalAsync("pending"));
                await AssertPeerAsync();
                return check;
            }

            await RunAppConfirmationPassAsync(opening, pending.Handle, ct);
            var beforeRestart = await AssertPendingAsync();

            // A real acknowledgement from the other app is insufficient for this removal.
            Assert.True(await surviving.Response.ConfirmAsync(ct));
            var confirmedPeer = await writes.SingleAsync(w => w.Handle == surviving.Handle, ct);
            Assert.Equal(peerWrite.AttemptId, confirmedPeer.AttemptId);
            Assert.NotNull(confirmedPeer.ConfirmedAt);
            // Advance only the persisted retry deadline between complete passes on the test database.
            await MakeInvalidationDueAsync(opening.Databases, id);
            await RunAppConfirmationPassAsync(opening, pending.Handle, ct);
            var afterRestart = await AssertPendingAsync();
            Assert.True(afterRestart.CheckedAt > beforeRestart.CheckedAt);

            async Task RespondAgainAsync(int expectedWrites)
            {
                var next = Assert.IsType<MemberResponseAdmission>(await peer.Principal.AdmitResponse!(surviving.Handle, ct));
                Assert.True(await next.ConfirmAsync(ct));
                var returned = writes.Where(w => w.Handle == surviving.Handle && w.ConfirmedAt != null);
                Assert.Equal(expectedWrites, await returned.CountAsync(ct));
            }

            await RespondAgainAsync(2);
            Assert.Equal(Conflict, await ActOnRequestAsync(owner, approved, "revoke"));
            Assert.Equal(afterRestart, await AssertPendingAsync());
            Assert.True(await pending.Response.ConfirmAsync(ct));
            var confirmed = await writes.SingleAsync(w => w.Handle == pending.Handle, ct);
            Assert.Equal(originalWrite.AttemptId, confirmed.AttemptId);
            Assert.NotNull(confirmed.ConfirmedAt);
            Assert.Equal(withdrawn, await WithdrawalAsync("pending"));

            await MakeInvalidationDueAsync(opening.Databases, id);
            await RunAppConfirmationPassAsync(opening, pending.Handle, ct);
            await AssertInvalidationCompletionAsync(db, id, ct);
            var completed = await activations.SingleAsync(a => a.Id == id, ct);
            var audit = await audits.SingleAsync(ct);
            Assert.Equal(retired.RevokedAt, completed.RevokedAt);
            Assert.Equal(opening.Pin.SpaceId, audit.SpaceId);
            Assert.Equal(withdrawn with { WithdrawalCheck = "completed" }, await WithdrawalAsync("completed"));
            await AssertPeerAsync();

            Assert.Equal(Conflict, await ActOnRequestAsync(owner, approved, "revoke"));
            Assert.False(await pending.Response.ConfirmAsync(ct));
            await RunAppConfirmationPassAsync(opening, pending.Handle, ct, idle: true);
            await AssertInvalidationCompletionAsync(db, id, ct);
            Assert.Equivalent(completed, await activations.SingleAsync(a => a.Id == id, ct), strict: true);
            Assert.Equivalent(audit, await audits.SingleAsync(ct), strict: true);
            Assert.Equivalent(confirmed, await writes.SingleAsync(w => w.Handle == pending.Handle, ct), strict: true);
            Assert.Equivalent(confirmedPeer, await writes.SingleAsync(w =>
                w.Handle == surviving.Handle && w.AttemptId == peerWrite.AttemptId, ct), strict: true);
            Assert.Equal(withdrawn with { WithdrawalCheck = "completed" }, await WithdrawalAsync("completed"));
            Assert.False(await original.Principal.CanDeliverAsync(ct));
            Assert.Null(await original.Principal.AdmitResponse!(pending.Handle, ct));
            await AssertPeerAsync();
            await RespondAgainAsync(3);
        });

    // Restart the hosted worker between passes, retaining both applications and the database.
    private static async Task RunAppConfirmationPassAsync(ApprovedOpening opening, string handle,
        CancellationToken ct, bool idle = false)
    {
        // The synthetic opening has no live aggregator or backend. Recovery can
        // inspect its durable history even after the original index has closed.
        var registry = RecoveryRegistry();

        // Recovery tolerates failed lookups. Check for wrong targets outside its catch block.
        var unexpected = new ConcurrentQueue<string>();
        var aggregator = InvalidationFake<ISpaceMcpAggregatorGrain>((method, args) =>
        {
            if (method.Name == nameof(ISpaceMcpAggregatorGrain.TerminateMemberAsync) &&
                args is [MemberServicePin pin] && pin == opening.Pin)
                return Task.FromResult(false);
            unexpected.Enqueue(method.Name);
            throw new NotSupportedException(method.Name);
        });
        var cluster = InvalidationFake<IClusterClient>((method, args) =>
        {
            if (method.Name == "GetGrain" && method.GetGenericArguments() is [var grain] &&
                args is [string key, ..])
            {
                if (grain == typeof(ISpaceMcpConsumerSessionsGrain) && key == opening.Consumer.Value) return registry;
                if (grain == typeof(ISpaceMcpAggregatorGrain) && key == handle) return aggregator;
            }
            unexpected.Enqueue(method.Name);
            throw new NotSupportedException(method.Name);
        });

        var clock = new IdleNotificationClock(opening.Clock.Now.AddSeconds(1));
        using var worker = RegisteredCompletionHost(opening.Databases, clock, cluster, enabled: true);
        await worker.StartAsync(ct);
        try
        {
            if (idle)
            {
                using var turns = new RecoveryMeasurements();
                await AdvanceRecoveryAsync(clock, RecoveryPoll, RecoveryPoll, ct);
                turns.AssertOutcomes("idle");
                return;
            }

            // Registry, backend scan, then the durable opening and completion decision.
            await AdvanceRecoveryAsync(clock, RecoveryPoll, RecoveryContinue, ct);
            await AdvanceRecoveryAsync(clock, RecoveryContinue, RecoveryContinue, ct);
            await AdvanceRecoveryAsync(clock, RecoveryContinue, RecoveryContinue, ct);
        }
        finally
        {
            await worker.StopAsync(ct);
            Assert.Empty(unexpected);
        }
    }
}
