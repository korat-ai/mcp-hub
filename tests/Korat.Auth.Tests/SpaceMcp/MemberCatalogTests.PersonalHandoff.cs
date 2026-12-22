using Korat.Cloud.Gateways;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Domain.Entities;
using Korat.Mcp;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed partial class MemberCatalogTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersonalFirstRediscoveryOpensFreshGrantWhileOldAdmissionIsPending(bool observed)
    {
        await using var source = new PersonalOwnerSource();
        await source.InitializeAsync();
        await source.IdleCloseAsync();
        var old = new TaskCompletionSource<AdmissionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.HeldReadmission = old.Task;
        var pending = source.CallAsync(observed);
        try
        {
            Assert.False(pending.IsCompleted);
            source.HeldReadmission = null;
            source.ReapproveRunbooks();
            var poll = ReconcilePersonalCatalog(source.Grain, default);
            AssertPersonalSuccess(await source.CallAsync(observed, OtherPersonalRead).WaitAsync(TestTimeout), observed);
            await poll.WaitAsync(TestTimeout);
            Assert.False(pending.IsCompleted);
            Assert.Contains(PersonalRead, await source.ListAsync());
            Assert.Equal(0, source.RunbookCalls);
            Assert.Equal(source.Approval, source.RunbookAdmissions.Last().Expected);
            AssertPersonalSuccess(await source.CallAsync(observed).WaitAsync(TestTimeout), observed);
        }
        finally { old.TrySetResult(new AdmissionResult.Denied("previous approval ended")); }
        AssertPersonalRejected(await pending.WaitAsync(TestTimeout), observed);
        AssertPersonalSuccess(await source.CallAsync(observed).WaitAsync(TestTimeout), observed);
        Assert.Equal(2, source.RunbookAdmissions.Length);
        Assert.Equal(2, source.RunbookCalls);
        Assert.Equal(1, source.GuideAdmissions);
    }

    [Fact]
    public async Task PersonalGrantLostAtHandoffIsReportedAsDenied()
    {
        await using var source = new PersonalOwnerSource();
        await source.InitializeAsync();
        // Complete the route lookup on the original grant. At the next handoff the
        // service and consumer are identical and the active decision has changed.
        source.RunbookApprovalRead = () =>
        {
            source.RunbookApprovalRead = () =>
            {
                source.RunbookApprovalRead = null;
                source.ReapproveRunbooks();
                return Task.FromResult<Grant?>(source.ActiveRunbookGrant);
            };
            return Task.FromResult<Grant?>(source.ActiveRunbookGrant);
        };
        var result = await source.CallAsync(true).WaitAsync(TestTimeout);
        Assert.NotEqual(source.RunbookAdmissions.Single().Grant, source.Approval);
        AssertPersonalRejected(result, true);
        Assert.Equal(SpaceMcpToolCallReason.GrantUnavailable, result.Reason);
        Assert.Equal(0, source.RunbookCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersonalDelayedGrantReadCannotDiscardNewCatalog(bool list)
    {
        await using var source = new PersonalOwnerSource();
        await source.InitializeAsync();
        var read = new TaskCompletionSource<Grant?>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.RunbookApprovalRead = () => read.Task;
        var pending = list ? source.ListAsync() : (Task)source.CallAsync(true);
        Assert.False(pending.IsCompleted);
        source.RunbookApprovalRead = null;
        source.ReapproveRunbooks();
        await ReconcilePersonalCatalog(source.Grain, default).WaitAsync(TestTimeout);
        Assert.Equal(2, source.RunbookAdmissions.Length);
        var current = source.RunbookSession;
        read.SetResult(null);
        await pending.WaitAsync(TestTimeout);
        Assert.Equal(0, source.RunbookCalls);
        Assert.Contains(PersonalRead, await source.ListAsync());
        AssertPersonalSuccess(await source.CallAsync(true).WaitAsync(TestTimeout), true);
        Assert.Equal(current, source.RunbookSession);
        Assert.Equal(1, source.RunbookCalls);
    }

    [Fact]
    public async Task PersonalPendingApprovalReadLeavesPublisherFreeForOtherService()
    {
        await using var source = new PersonalOwnerSource();
        await source.InitializeAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<Grant?>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.BeforeReceive = _ =>
        {
            started.TrySetResult();
            return finish.Task.WaitAsync(TestTimeout);
        };
        var firstGuide = source.CallAsync(true, OtherPersonalRead);
        await started.Task.WaitAsync(TestTimeout);
        var queued = source.CallAsync(true);
        try
        {
            Assert.False(queued.IsCompleted);
            source.BeforeReceive = null;
            source.RunbookApprovalRead = () =>
            {
                checking.TrySetResult();
                return decision.Task;
            };
            finish.SetResult();
            await checking.Task.WaitAsync(TestTimeout);
            AssertPersonalSuccess(await firstGuide.WaitAsync(TestTimeout), true);
            var nextGuide = source.CallAsync(true, OtherPersonalRead);
            AssertPersonalSuccess(await nextGuide.WaitAsync(TestTimeout), true);
            Assert.False(queued.IsCompleted);
            Assert.Equal(2, source.GuideCalls);
            Assert.Equal(1, source.GuideAdmissions);
        }
        finally
        {
            finish.TrySetResult();
            decision.TrySetResult(null);
        }
        AssertPersonalRejected(await queued.WaitAsync(TestTimeout), true);
        Assert.Equal(0, source.RunbookCalls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PersonalRequestRechecksApprovalWhenSharedWriterBecomesAvailable(bool observed, bool replace)
    {
        await using var source = new PersonalOwnerSource();
        await source.InitializeAsync();
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.BeforeReceive = frame =>
        {
            if (frame.SessionId == source.RunbookSession) return Task.CompletedTask;
            writing.TrySetResult();
            return release.Task.WaitAsync(TestTimeout);
        };

        // A different service on the same publisher is already writing. All repository
        // reads complete synchronously in this fixture, so the second call waits on the writer.
        var guide = source.CallAsync(observed, OtherPersonalRead);
        await writing.Task.WaitAsync(TestTimeout);
        var queued = source.CallAsync(observed);
        try
        {
            Assert.False(queued.IsCompleted);
            Assert.Equal(0, source.RunbookCalls);
            if (replace) source.ReapproveRunbooks();
        }
        finally { release.TrySetResult(); }

        AssertPersonalSuccess(await guide.WaitAsync(TestTimeout), observed);
        var result = await queued.WaitAsync(TestTimeout);
        if (replace)
        {
            AssertPersonalRejected(result, observed);
            if (observed) Assert.Equal(SpaceMcpToolCallReason.GrantUnavailable, result.Reason);
        }
        else AssertPersonalSuccess(result, observed);
        Assert.Single(source.RunbookAdmissions);
        Assert.Equal(replace ? 0 : 1, source.RunbookCalls);
        AssertPersonalSuccess(await source.CallAsync(observed, OtherPersonalRead).WaitAsync(TestTimeout), observed);
        Assert.Equal(2, source.GuideCalls);
        Assert.Equal(1, source.GuideAdmissions);

        await ReconcilePersonalCatalog(source.Grain, default).WaitAsync(TestTimeout);
        AssertPersonalSuccess(await source.CallAsync(observed).WaitAsync(TestTimeout), observed);
        Assert.Equal(replace ? 1 : 2, source.RunbookCalls);
        Assert.Equal(source.Approval, source.RunbookAdmissions.Last().Grant);
    }

    [Theory]
    [InlineData(false, "absent", false)]
    [InlineData(true, "absent", false)]
    [InlineData(false, "absent", true)]
    [InlineData(true, "absent", true)]
    [InlineData(false, "unknown", false)]
    [InlineData(true, "unknown", false)]
    [InlineData(false, "rejected", false)]
    [InlineData(true, "rejected", false)]
    public async Task PersonalRetryNeedsOriginalApprovalAndConfirmedNonDelivery(bool observed, string outcome, bool replace)
    {
        await using var source = new PersonalOwnerSource();
        await source.InitializeAsync();
        var initial = source.RunbookSession;
        var offered = 0;
        // Simulate the transport's outcome for the first offer only. A retry will have
        // to use a newly admitted session and the fixture's ordinary counting publisher.
        Forward(Backends(source.Grain)[initial]) = (_, frame, _) =>
        {
            Assert.Equal(initial, frame.SessionId);
            Assert.Equal("tools/call", JsonRpcMessage.Parse(frame.Ciphertext.ToStringUtf8().Trim()).Method);
            offered++;
            if (replace) source.ReapproveRunbooks();
            return Task.FromResult(outcome switch
            {
                "absent" => FrameForwardOutcome.PeerUnavailable,
                "unknown" => FrameForwardOutcome.DeliveryUnknown,
                _ => FrameForwardOutcome.Rejected
            });
        };

        var result = await source.CallAsync(observed).WaitAsync(TestTimeout);
        var canRetry = outcome == "absent" && !replace;
        Assert.Equal(1, offered);
        if (canRetry) AssertPersonalSuccess(result, observed);
        else AssertPersonalRejected(result, observed);
        Assert.Equal(canRetry ? 1 : 0, source.RunbookCalls);
        Assert.Equal(canRetry ? 2 : 1, source.RunbookAdmissions.Length);
        if (canRetry) Assert.NotEqual(initial, source.RunbookSession);
        if (replace) Assert.DoesNotContain(PersonalRead, await source.ListAsync());
        AssertPersonalSuccess(await source.CallAsync(observed, OtherPersonalRead).WaitAsync(TestTimeout), observed);
        Assert.Equal(1, source.GuideAdmissions);
    }
}
