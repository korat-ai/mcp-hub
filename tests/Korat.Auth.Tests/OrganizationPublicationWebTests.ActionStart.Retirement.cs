using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ActionStartRetirementWaitsForOriginalWorkerDespiteOtherwiseCompleteHistory() =>
        WithEmployeeListStatusAsync(seed => WithQueuedConnectionAsync(seed, async (source, queue) =>
        {
            var ct = source.Token;
            var db = seed.Db;
            var dispatch = QueuedOffer(await QueuedTicketAsync(source), 381);
            await using var senderScope = seed.ReaderServices.CreateAsyncScope();
            var sender = senderScope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var reservation = Guid.NewGuid();
            var permit = Assert.IsType<MemberStartPermit>(await sender.ReserveActionStartAsync(dispatch, reservation, ct));
            Assert.True(await sender.ActionStartCurrentAsync(permit, false, ct));

            await using var recoveryScope = seed.WriterServices.CreateAsyncScope();
            var recovery = recoveryScope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var claim = await DrainActionOpeningAsync(seed, source, dispatch, recovery);
            Assert.False(await sender.ActionStartCurrentAsync(permit, false, ct));
            var before = await ReadPendingCompletionAsync(db, ct);
            Assert.False(await recovery.FinishActionStartAsync(dispatch, Guid.NewGuid(), "skipped", ct));
            Assert.Equal(MemberInvalidationDecision.Confirmation, await recovery.CheckMemberInvalidationAsync(claim, ct));
            Assert.Equivalent(before, await ReadPendingCompletionAsync(db, ct), strict: true);
            Assert.True(await sender.FinishActionStartAsync(dispatch, reservation, "skipped", ct));
            Assert.Equal(MemberInvalidationDecision.Completed, await recovery.CheckMemberInvalidationAsync(claim, ct));
            await AssertInvalidationCompletionAsync(db, claim.ActivationId, ct);
            queue.AssertReceived(source);
        }), reviewSeconds: 3600, restrictedEnrollment: true);

    private static async Task<MemberInvalidationProgress> DrainActionOpeningAsync(EmployeeListCard seed,
        InstalledConnection source, Korat.GrainInterfaces.MemberActionDispatch dispatch, OrganizationPublications recovery)
    {
        var ct = source.Token;
        var db = seed.Db;
        var opening = seed.Opening;
        // PrepareEmployeeListScopeAsync also records a synthetic opening without
        // a running receiver. Settle only that seed, keeping its original IDs.
        var key = seed.Reads.Key;
        Assert.NotEqual(dispatch.Evidence.SessionId, key.SessionId);
        var metadata = Assert.IsType<EfMetadataRepository>(seed.WriterServices.GetRequiredService<IMetadataRepository>());
        var session = await MemberSessionReceipt.ReadActiveSessionAsync(db, key.SessionId, ct);
        Assert.NotNull(session);
        var original = await metadata.ReserveHttpExecutionAsync(session.Id, session.AgentConnectionId,
            HttpDispatchTarget.Capture(opening.Target.Server), seed.Reads.Stamp.ExecutionId, ct);
        var binding = Assert.IsType<MemberHttpExecutionBinding>(original?.Binding);
        Assert.True(await metadata.ConfirmHttpExecutionAsync(binding, ct));
        Assert.Equal(SessionStatus.Closed,
            (await metadata.EndSessionAsync(session.Id, session, SessionCloseReason.Completed, ct))?.Status);
        Assert.Equal(1, await db.Set<MemberReceiverStop>()
            .Where(r => r.Handle == key.Handle && r.ReceiverId == key.ReceiverId && r.DrainedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.DrainedAt, seed.Clock.Now), ct));

        await source.CloseForIdleAsync();
        await source.Receiver.CloseIndexAsync(ct);
        var registration = Assert.IsType<Korat.Cloud.Gateways.SessionRoutingTable.AgentStreamRegistration>(
            source.Queue.ReplyRegistration);
        await registration.CloseAsync();
        await registration.Cleanup.WaitAsync(ct);
        await seed.Withdraw().WaitAsync(ct);
        var claim = Assert.IsType<MemberInvalidationProgress>(await new MemberInvalidationQueue(opening.Databases)
            .ClaimAsync(TimeSpan.FromMinutes(2), ct));
        Assert.Equal(dispatch.Evidence.ActivationId, claim.ActivationId);
        Assert.True(await recovery.PrepareMemberInvalidationAsync(claim, ct));
        var page = await SealOpeningEvidenceAsync(opening, ct: ct);
        Assert.Null(page.Next);
        Assert.Equal(0, page.Skipped);
        Assert.Equal(2, page.Items.Count);
        Assert.All(page.Items, item =>
        {
            Assert.True(item.SealedTerminal);
            Assert.Equal(MemberOpeningRecovery.HttpStop.Confirmed, item.LocalHttpStop);
            Assert.Equal(MemberOpeningRecovery.RegistrationHistory.Closed, item.Registration);
            Assert.Equal(MemberOpeningRecovery.ReceiverHistory.Drained, item.Receiver);
            Assert.Equal(MemberOpeningRecovery.ResponseHistory.NoWrites, item.ResponseWrites);
            Assert.Equal(MemberOpeningRecovery.TransferHistory.NoTransfers, item.Transfers);
        });
        return claim;
    }
}
