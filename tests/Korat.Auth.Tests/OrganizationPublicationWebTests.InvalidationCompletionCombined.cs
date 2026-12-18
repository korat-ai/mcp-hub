using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using HttpStop = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.HttpStop;
using ResponseHistory = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.ResponseHistory;
using TransferHistory = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.TransferHistory;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData("response", 0)]
    [InlineData("transfer", 0)]
    [InlineData("http", 0)]
    [InlineData("response", 1)]
    [InlineData("response", 2)]
    public Task InvalidationCompletionCombinedWaitsForTheLastConfirmationOnOneOpening(string last, int interruptions)
    {
        var fault = new ResponseConfirmationRetryFault();
        return WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var client = CreateRenewalClient(reader);
            var (organization, _, member, _) = await ApproveRegisteredRunbooksAsync(
                writer, reader, client, owner, reviewer, employee, colleague, clock);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            var ct = timeout.Token;
            var opening = member.Opening;
            var handle = MintIntentHandle();
            var receiver = await ReserveReceiverAsync(opening, handle, ct);
            Assert.True(await receiver.StartAsync(ct));
            var id = SessionId.New();
            Assert.True(await opening.BackendAsync(handle, id, ct));
            var store = Assert.IsType<EfMetadataRepository>(reader.Services.GetRequiredService<IMetadataRepository>());
            var session = ReceiverRequest(opening, handle, id);
            session.Status = SessionStatus.Active;
            Assert.Equal(SessionAdmissionKind.Member, await store.CreateSessionAsync(session, ct));
            var reservation = await store.ReserveHttpExecutionAsync(id, session.AgentConnectionId,
                HttpDispatchTarget.Capture(opening.Target.Server), Guid.NewGuid(), ct);
            var binding = Assert.IsType<MemberHttpExecutionBinding>(reservation?.Binding);

            // A remote receiver can return the frame before its transfer acknowledgement
            // commits. The server response and HTTP worker each have their own receipt.
            var transfers = new MemberTransferStore(opening.Databases);
            var transfer = Assert.IsType<MemberTransfer>(await transfers.ReserveAsync(session.AgentConnectionId, id.Value, ct));
            Assert.True(await transfers.ClaimAsync(transfer, ct));
            Assert.True(await receiver.AdmitFrameAsync(id.Value, ct));
            var admit = member.Principal.AdmitResponse;
            Assert.NotNull(admit);
            var response = Assert.IsType<MemberResponseAdmission>(await admit(handle, ct));

            await opening.Withdraw();
            var claim = Assert.IsType<MemberInvalidationProgress>(await new MemberInvalidationQueue(opening.Databases)
                .ClaimAsync(TimeSpan.FromMinutes(2), ct));
            Assert.Equal((organization, opening.Pin.ActivationId), (claim.OrganizationId, claim.ActivationId));
            await using var scope = reader.Services.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            Assert.True(await service.PrepareMemberInvalidationAsync(claim, ct));
            await receiver.CloseIndexAsync(ct);
            await receiver.ConfirmAsync(ct);
            Assert.Equal(SessionStatus.Closed,
                (await store.EndSessionAsync(id, session, SessionCloseReason.Revoked, ct))?.Status);

            await using var db = Database(reader);
            Assert.Equal(1, await db.Set<MemberSessionReceipt>().Where(r => r.SessionId == id.Value)
                .Select(r => r.HttpExecutionCount).SingleAsync(ct));
            var activation = db.Set<MemberActivation>().Where(a => a.Id == claim.ActivationId);
            var audits = db.AuditEvents.AsNoTracking().Where(e => e.Action == AuditActions.MemberInvalidationCompleted);
            var attempt = await db.Set<MemberResponseWrite>().AsNoTracking().SingleAsync(w => w.Handle == handle, ct);
            fault.Arm(handle, attempt.AttemptId, (number, _) =>
            {
                if (number <= interruptions) throw TransientReceiverFailure();
            });
            var confirmations = new (string Name, Func<CancellationToken, Task> Apply)[]
            {
                ("response", response.ConfirmAsync),
                ("transfer", async token =>
                    Assert.True(await transfers.FinishAsync(transfer, MemberTransferOutcome.Returned, token))),
                ("http", async token => Assert.True(await store.ConfirmHttpExecutionAsync(binding, token)))
            };
            var pending = confirmations.Select(step => step.Name).ToHashSet();
            async Task AssertHistoryAsync()
            {
                var item = Assert.Single((await SealOpeningEvidenceAsync(opening, ct: ct)).Items);
                Assert.Equal(handle, item.Handle);
                Assert.Equal(id.Value, item.Backend?.SessionId);
                Assert.True(item.SealedTerminal);
                Assert.Equal(pending.Contains("response") ? ResponseHistory.Pending : ResponseHistory.AllReturned,
                    item.ResponseWrites);
                Assert.Equal(pending.Contains("transfer") ? TransferHistory.Pending : TransferHistory.AllSettled,
                    item.Transfers);
                Assert.Equal(pending.Contains("http") ? HttpStop.Pending : HttpStop.Confirmed, item.LocalHttpStop);
            }

            async Task AssertPendingAsync()
            {
                await AssertHistoryAsync();
                Assert.Equal(MemberInvalidationDecision.Confirmation, await service.CheckMemberInvalidationAsync(claim, ct));
                Assert.Null(await activation.Select(a => a.InvalidationCompletedAt).SingleAsync(ct));
                Assert.False(await audits.AnyAsync(ct));
            }

            foreach (var step in confirmations.OrderBy(step => step.Name == last))
            {
                await AssertPendingAsync();
                if (step.Name == "response" && interruptions == 2)
                {
                    var error = await Record.ExceptionAsync(() => step.Apply(ct));
                    Assert.True(Assert.IsType<Npgsql.NpgsqlException>(UnwrapReceiverProviderFailure(error)).IsTransient);
                    fault.AssertRetriedWithNewContext();
                    Assert.Equal("response", Assert.Single(pending));
                    await AssertPendingAsync();
                    return;
                }
                await step.Apply(ct);
                pending.Remove(step.Name);
            }

            Assert.Equal(interruptions + 1, fault.Attempts.Count);
            await AssertHistoryAsync();
            Assert.True(await service.TryCompleteMemberInvalidationAsync(claim, ct));
            await AssertInvalidationCompletionAsync(db, claim.ActivationId, ct);
            var completed = await activation.Select(a => a.InvalidationCompletedAt).SingleAsync(ct);
            var audit = await audits.SingleAsync(ct);
            var head = await db.AuditChainHead.AsNoTracking().SingleAsync(ct);
            clock.Now = clock.Now.AddSeconds(1);
            foreach (var step in confirmations) await step.Apply(ct);
            Assert.False(await service.TryCompleteMemberInvalidationAsync(claim, ct));
            Assert.Equal(completed, await activation.Select(a => a.InvalidationCompletedAt).SingleAsync(ct));
            Assert.Equivalent(audit, await audits.SingleAsync(ct), strict: true);
            Assert.Equivalent(head, await db.AuditChainHead.AsNoTracking().SingleAsync(ct), strict: true);
        }, memberHttpCoverage: true, readerObserver: fault);
    }
}
