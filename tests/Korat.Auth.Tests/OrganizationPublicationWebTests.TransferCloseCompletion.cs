using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using HttpStop = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.HttpStop;
using ReceiverHistory = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.ReceiverHistory;
using RegistrationHistory = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.RegistrationHistory;
using ResponseHistory = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.ResponseHistory;
using TransferHistory = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.TransferHistory;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TransferCloseCompletionWaitsForTheOriginalReceiverAndSettlesTheBufferedReply(bool failWriter) =>
        WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var client = CreateRenewalClient(reader);
            var (organization, _, member, peer) = await ApproveRegisteredRunbooksAsync(
                writer, reader, client, owner, reviewer, employee, colleague, clock);
            var (_, ownerSession, _) = await ApproveRegisteredRunbookOwnerAsync(writer, reader, client, owner, fixedUrl: false);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            var ct = timeout.Token;
            async Task AssertOnlyEmployeeLostAccessAsync()
            {
                Assert.False(await member.Principal.CanDeliverAsync(ct));
                Assert.True(await peer.Principal.CanDeliverAsync(ct));
                await AssertAdmissionOwnerAsync(reader, owner, ownerSession.Access!);
            }

            var opening = member.Opening;
            var handle = MintIntentHandle();
            var id = SessionId.New();
            var receiver = await ReserveReceiverAsync(opening, handle, ct);
            Assert.True(await receiver.StartAsync(ct));
            var nats = new SessionRoutingTableTests.ReceiverNatsSubscription();
            var inspector = new McpToolCallInspector(new NotificationsNoopSink(), NullLogger<McpToolCallInspector>.Instance);
            await using var table = new SessionRoutingTable(nats.CreateBackplane(), null!, inspector,
                _ => throw new NotSupportedException(), _ => throw new NotSupportedException(),
                NullLogger<SessionRoutingTable>.Instance, new MemberTransferStore(opening.ReceiverDatabases));
            var output = new HeldReceiverWriter(ct);
            var session = ReceiverRequest(opening, handle, id);
            var registration = table.BeginMemberStreamRegistration(session.AgentConnectionId, output, ct, receiver);
            try
            {
                await registration.Registered.WaitAsync(ct);
                Assert.True(await opening.BackendAsync(handle, id, ct));
                var store = Assert.IsType<EfMetadataRepository>(reader.Services.GetRequiredService<IMetadataRepository>());
                session.Status = SessionStatus.Active;
                Assert.Equal(SessionAdmissionKind.Member, await store.CreateSessionAsync(session, ct));
                Assert.True(registration.TryBindBackend(id.Value));
                var http = await store.ReserveHttpExecutionAsync(id, session.AgentConnectionId,
                    HttpDispatchTarget.Capture(opening.Target.Server), Guid.NewGuid(), ct);
                var binding = Assert.IsType<MemberHttpExecutionBinding>(http?.Binding);
                var response = Assert.IsType<MemberResponseAdmission>(await member.Principal.AdmitResponse!(handle, ct));
                var transfers = new MemberTransferStore(opening.Databases);
                var a = Assert.IsType<MemberTransfer>(await transfers.ReserveAsync(session.AgentConnectionId, id.Value, ct));
                var b = Assert.IsType<MemberTransfer>(await transfers.ReserveAsync(session.AgentConnectionId, id.Value, ct));
                var frameA = TransferFrame(id, 0x31);
                var frameB = TransferFrame(id, 0x32);
                nats.PushTransfer(frameA, a.AttemptId);
                Assert.Equal(frameA, await output.Began.Task.WaitAsync(ct));
                nats.PushTransfer(frameB, b.AttemptId);
                if (failWriter)
                    nats.PushTransfer(frameA, a.AttemptId);

                await using var db = Database(reader);
                async Task<Dictionary<Guid, MemberTransferAttempt>> ReceiptsAsync()
                {
                    var rows = await db.Set<MemberTransferAttempt>().AsNoTracking().ToDictionaryAsync(x => x.AttemptId, ct);
                    Assert.Equal(2, rows.Count);
                    return rows;
                }

                var before = await ReceiptsAsync();
                Assert.NotNull(before[a.AttemptId].ClaimedAt);
                Assert.Null(before[a.AttemptId].FinishedAt);
                Assert.Null(before[b.AttemptId].ClaimedAt);
                Assert.Null(before[b.AttemptId].FinishedAt);

                await opening.Withdraw(); // This fixture revokes the assignment as the owner.
                registration.Close();
                Assert.False(registration.IsActive);
                Assert.False(registration.Cleanup.IsCompleted);
                await AssertOnlyEmployeeLostAccessAsync();
                var claim = Assert.IsType<MemberInvalidationProgress>(await new MemberInvalidationQueue(opening.Databases)
                    .ClaimAsync(TimeSpan.FromMinutes(2), ct));
                Assert.Equal((organization, opening.Pin.ActivationId), (claim.OrganizationId, claim.ActivationId));
                await using var scope = reader.Services.CreateAsyncScope();
                var publications = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
                Assert.True(await publications.PrepareMemberInvalidationAsync(claim, ct));
                await receiver.CloseIndexAsync(ct);
                Assert.Equal(SessionStatus.Closed,
                    (await store.EndSessionAsync(id, session, SessionCloseReason.Revoked, ct))?.Status);
                await response.ConfirmAsync(ct);
                Assert.True(await store.ConfirmHttpExecutionAsync(binding, ct));
                Assert.Equal(1, await db.Set<MemberSessionReceipt>().Where(r => r.SessionId == id.Value)
                    .Select(r => r.HttpExecutionCount).SingleAsync(ct));

                async Task AssertHistoryAsync(ReceiverHistory recipient, TransferHistory transfer)
                {
                    var item = Assert.Single((await SealOpeningEvidenceAsync(opening, ct: ct)).Items);
                    Assert.Equal(handle, item.Handle);
                    Assert.Equal(id.Value, item.Backend?.SessionId);
                    Assert.True(item.SealedTerminal);
                    Assert.Equal(RegistrationHistory.Closed, item.Registration);
                    Assert.Equal(ResponseHistory.AllReturned, item.ResponseWrites);
                    Assert.Equal(HttpStop.Confirmed, item.LocalHttpStop);
                    Assert.Equal(recipient, item.Receiver);
                    Assert.Equal(transfer, item.Transfers);
                }

                await AssertHistoryAsync(ReceiverHistory.Started, TransferHistory.Pending);
                Assert.Equal(MemberInvalidationDecision.Confirmation, await publications.CheckMemberInvalidationAsync(claim, ct));
                Assert.False(registration.Cleanup.IsCompleted);
                Assert.Equal(1, output.Count);
                var waiting = await ReceiptsAsync();
                Assert.Equal(before[a.AttemptId].ClaimedAt, waiting[a.AttemptId].ClaimedAt);
                Assert.Null(waiting[a.AttemptId].FinishedAt);
                Assert.Null(waiting[b.AttemptId].ClaimedAt);
                Assert.Null(waiting[b.AttemptId].FinishedAt);
                var activation = db.Set<MemberActivation>().AsNoTracking().Where(a => a.Id == claim.ActivationId);
                var audits = db.AuditEvents.AsNoTracking().Where(e => e.Action == AuditActions.MemberInvalidationCompleted);
                Assert.Null(await activation.Select(a => a.InvalidationCompletedAt).SingleAsync(ct));
                Assert.False(await audits.AnyAsync(ct));

                if (failWriter) output.Release.TrySetException(new IOException("Synthetic interrupted write."));
                else output.Release.TrySetResult();
                await registration.Cleanup.WaitAsync(ct);
                Assert.Equal(1, nats.Disposals);
                Assert.Equal(1, output.Count);
                var after = await ReceiptsAsync();
                Assert.Equal(before[a.AttemptId].ClaimedAt, after[a.AttemptId].ClaimedAt);
                Assert.False(after[a.AttemptId].Withheld);
                Assert.NotNull(after[b.AttemptId].ClaimedAt);
                Assert.NotNull(after[b.AttemptId].FinishedAt);
                Assert.True(after[b.AttemptId].Withheld);
                await AssertOnlyEmployeeLostAccessAsync();
                if (failWriter)
                {
                    Assert.Null(after[a.AttemptId].FinishedAt);
                    await AssertHistoryAsync(ReceiverHistory.Started, TransferHistory.Pending);
                    Assert.False(await publications.TryCompleteMemberInvalidationAsync(claim, ct));
                    Assert.Null(await activation.Select(a => a.InvalidationCompletedAt).SingleAsync(ct));
                    Assert.False(await audits.AnyAsync(ct));
                    return;
                }
                Assert.NotNull(after[a.AttemptId].FinishedAt);
                await AssertHistoryAsync(ReceiverHistory.Drained, TransferHistory.AllSettled);
                Assert.True(await publications.TryCompleteMemberInvalidationAsync(claim, ct));
                await AssertInvalidationCompletionAsync(db, claim.ActivationId, ct);
                var completed = await activation.Select(a => a.InvalidationCompletedAt).SingleAsync(ct);
                var audit = await audits.SingleAsync(ct);
                var head = await db.AuditChainHead.AsNoTracking().SingleAsync(ct);
                var stops = db.Set<MemberReceiverStop>().AsNoTracking().Where(s => s.Handle == handle);
                var drain = await stops.SingleAsync(ct);
                Assert.Equal(receiver.TransferTarget!.ReceiverId, drain.ReceiverId);
                Assert.NotNull(drain.DrainedAt);

                clock.Now = clock.Now.AddSeconds(1);
                await receiver.ConfirmAsync(ct);
                await response.ConfirmAsync(ct);
                Assert.True(await store.ConfirmHttpExecutionAsync(binding, ct));
                Assert.False(await publications.TryCompleteMemberInvalidationAsync(claim, ct));
                Assert.Equal(completed, await activation.Select(a => a.InvalidationCompletedAt).SingleAsync(ct));
                Assert.Equivalent(audit, await audits.SingleAsync(ct), strict: true);
                Assert.Equivalent(head, await db.AuditChainHead.AsNoTracking().SingleAsync(ct), strict: true);
                Assert.Equivalent(drain, await stops.SingleAsync(ct), strict: true);
                var repeated = await ReceiptsAsync();
                Assert.Equivalent(after[a.AttemptId], repeated[a.AttemptId], strict: true);
                Assert.Equivalent(after[b.AttemptId], repeated[b.AttemptId], strict: true);
                await AssertOnlyEmployeeLostAccessAsync();
            }
            finally
            {
                output.Release.TrySetResult();
                registration.Close();
                if (!registration.Cleanup.IsCompleted)
                    await registration.Cleanup.WaitAsync(ct);
            }
        }, memberHttpCoverage: true);
}
