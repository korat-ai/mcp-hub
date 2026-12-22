using Korat.Mcp;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed partial class MemberCatalogTests
{
    [Theory]
    [InlineData("Revoked")]
    [InlineData("ServerDisabled")]
    public async Task PersonalDelayedCloseDuringReopenLeavesFreshCatalogIntact(string close)
    {
        await using var source = new PersonalOwnerSource();
        await source.InitializeAsync();
        await source.IdleCloseAsync();
        var waiting = source.DelayRunbookInitialization = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = source.CallAsync(true);
        var retiring = await waiting.Task.WaitAsync(TestTimeout);
        Assert.False(old.IsCompleted);
        source.ReapproveRunbooks();
        await ReconcilePersonalCatalog(source.Grain, default).WaitAsync(TestTimeout);
        var current = source.RunbookSession;
        Assert.NotEqual(retiring, current);
        AssertPersonalSuccess(await source.CallAsync(true).WaitAsync(TestTimeout), true);
        await source.Grain.OnDeliveryAsync(retiring, [], 0, close).WaitAsync(TestTimeout);
        AssertPersonalRejected(await old.WaitAsync(TestTimeout), true);
        Assert.Contains(PersonalRead, await source.ListAsync());
        AssertPersonalSuccess(await source.CallAsync(true).WaitAsync(TestTimeout), true);
        Assert.Equal(current, source.RunbookSession);
        Assert.Equal(3, source.RunbookAdmissions.Length);
        Assert.Equal(2, source.RunbookCalls);
        Assert.Equal(1, source.GuideAdmissions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersonalUnchangedApprovalPreservesIdleReopen(bool observed)
    {
        await using var source = new PersonalOwnerSource();
        await source.InitializeAsync();
        Assert.Contains(PersonalRead, await source.ListAsync());
        var approval = source.Approval;
        var session = source.RunbookSession;
        await source.IdleCloseAsync();
        Assert.Contains(PersonalRead, await source.ListAsync());
        Assert.Equal(0, source.RunbookCalls);

        AssertPersonalSuccess(await source.CallAsync(observed).WaitAsync(TestTimeout), observed);
        Assert.Equal(1, source.RunbookCalls);
        Assert.NotEqual(session, source.RunbookSession);
        Assert.Equal(2, source.RunbookAdmissions.Length);
        Assert.All(source.RunbookAdmissions, opened => Assert.Equal(approval, opened.Grant));
        Assert.Equal(approval, source.RunbookAdmissions[1].Expected);
        AssertPersonalSuccess(await source.CallAsync(observed, OtherPersonalRead).WaitAsync(TestTimeout), observed);
        Assert.Equal(1, source.GuideCalls);
        Assert.Equal(1, source.GuideAdmissions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersonalTemporaryReadmissionFailureDoesNotDisturbOtherService(bool observed)
    {
        await using var source = new PersonalOwnerSource();
        await source.InitializeAsync();
        Assert.Contains(PersonalRead, await source.ListAsync());
        await source.IdleCloseAsync();
        source.RunbooksAvailable = false;
        AssertPersonalRejected(await source.CallAsync(observed).WaitAsync(TestTimeout), observed);
        Assert.Equal(0, source.RunbookCalls);
        Assert.Single(source.RunbookAdmissions);
        AssertPersonalSuccess(await source.CallAsync(observed, OtherPersonalRead).WaitAsync(TestTimeout), observed);
        Assert.Equal(1, source.GuideCalls);
        Assert.Equal(1, source.GuideAdmissions);

        source.RunbooksAvailable = true;
        Assert.Contains(PersonalRead, await source.ListAsync());
        AssertPersonalSuccess(await source.CallAsync(observed).WaitAsync(TestTimeout), observed);
        Assert.Equal(1, source.RunbookCalls);
        Assert.Equal(2, source.RunbookAdmissions.Length);
        Assert.Equal(source.Approval, source.RunbookAdmissions[1].Expected);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task PersonalReapprovalRequiresFreshDiscoveryAndKeepsOtherService(bool observed, bool idle, bool listFirst)
    {
        await using var source = new PersonalOwnerSource();
        await source.InitializeAsync();
        var discovered = await source.ListAsync();
        Assert.Contains(PersonalRead, discovered);
        Assert.Contains(OtherPersonalRead, discovered);
        var original = source.Approval;
        AssertPersonalSuccess(await source.CallAsync(observed).WaitAsync(TestTimeout), observed);
        Assert.Equal(1, source.RunbookCalls);
        if (idle) await source.IdleCloseAsync();

        source.ReapproveRunbooks();
        Assert.NotEqual(original, source.Approval);
        if (listFirst)
        {
            var authorized = await source.ListAsync();
            Assert.DoesNotContain(PersonalRead, authorized);
            Assert.Contains(OtherPersonalRead, authorized);
        }
        AssertPersonalRejected(await source.CallAsync(observed).WaitAsync(TestTimeout), observed);
        Assert.Equal(1, source.RunbookCalls);
        Assert.DoesNotContain(PersonalRead, await source.ListAsync());
        AssertPersonalSuccess(await source.CallAsync(observed, OtherPersonalRead).WaitAsync(TestTimeout), observed);
        Assert.Equal(1, source.GuideCalls);
        Assert.Equal(1, source.GuideAdmissions);
        Assert.Single(source.RunbookAdmissions);

        await ReconcilePersonalCatalog(source.Grain, default).WaitAsync(TestTimeout);
        var rediscovered = await source.ListAsync();
        Assert.Contains(PersonalRead, rediscovered);
        Assert.Contains(OtherPersonalRead, rediscovered);
        AssertPersonalSuccess(await source.CallAsync(observed).WaitAsync(TestTimeout), observed);
        Assert.Equal(2, source.RunbookCalls);
        Assert.Equal(2, source.RunbookAdmissions.Length);
        Assert.Equal(source.Approval, source.RunbookAdmissions[1].Grant);
        AssertPersonalSuccess(await source.CallAsync(observed, OtherPersonalRead).WaitAsync(TestTimeout), observed);
        Assert.Equal(2, source.GuideCalls);
        Assert.Equal(1, source.GuideAdmissions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersonalApprovalDuringReadmissionRequiresNewDiscovery(bool observed)
    {
        await using var source = new PersonalOwnerSource();
        await source.InitializeAsync();
        Assert.Contains(PersonalRead, await source.ListAsync());
        await source.IdleCloseAsync();
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.BeforeReceive = async frame =>
        {
            if (frame.SessionId != source.RunbookSession || JsonRpcMessage.Parse(frame.Ciphertext.ToStringUtf8()).Method != "initialize")
                return;
            opening.TrySetResult();
            await finish.Task.WaitAsync(TestTimeout);
        };
        var pending = source.CallAsync(observed);
        try
        {
            await opening.Task.WaitAsync(TestTimeout);
            Assert.False(pending.IsCompleted);
            source.ReapproveRunbooks();
            source.BeforeReceive = null;
            finish.SetResult();
            AssertPersonalRejected(await pending.WaitAsync(TestTimeout), observed);
            Assert.Equal(0, source.RunbookCalls);
            Assert.DoesNotContain(PersonalRead, await source.ListAsync());
            AssertPersonalSuccess(await source.CallAsync(observed, OtherPersonalRead).WaitAsync(TestTimeout), observed);
            Assert.Equal(1, source.GuideCalls);
            Assert.Equal(1, source.GuideAdmissions);

            await ReconcilePersonalCatalog(source.Grain, default).WaitAsync(TestTimeout);
            Assert.Contains(PersonalRead, await source.ListAsync());
            AssertPersonalSuccess(await source.CallAsync(observed).WaitAsync(TestTimeout), observed);
            Assert.Equal(1, source.RunbookCalls);
            Assert.Equal(3, source.RunbookAdmissions.Length);
            Assert.Equal(source.Approval, source.RunbookAdmissions[2].Grant);
        }
        finally { finish.TrySetResult(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersonalLateCompletionDoesNotDisturbFreshDiscovery(bool observed)
    {
        await using var source = new PersonalOwnerSource();
        await source.InitializeAsync();
        Assert.Contains(PersonalRead, await source.ListAsync());
        var held = source.HoldNextRunbookReply();
        var oldCall = source.CallAsync(observed);
        var (frame, request) = await held.WaitAsync(TestTimeout);
        Assert.Equal(1, source.RunbookCalls);

        source.ReapproveRunbooks();
        Assert.DoesNotContain(PersonalRead, await source.ListAsync());
        await ReconcilePersonalCatalog(source.Grain, default).WaitAsync(TestTimeout);
        Assert.Contains(PersonalRead, await source.ListAsync());
        var current = source.RunbookSession;
        Assert.NotEqual(frame.SessionId, current);
        AssertPersonalSuccess(await source.CallAsync(observed).WaitAsync(TestTimeout), observed);
        Assert.Equal(2, source.RunbookCalls);

        await source.ReplyAsync(frame, request, PersonalAnswerJson);
        AssertPersonalRejected(await oldCall.WaitAsync(TestTimeout), observed);
        Assert.Contains(PersonalRead, await source.ListAsync());
        AssertPersonalSuccess(await source.CallAsync(observed).WaitAsync(TestTimeout), observed);
        Assert.Equal(current, source.RunbookSession);
        Assert.Equal(2, source.RunbookAdmissions.Length);
        Assert.Equal(3, source.RunbookCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersonalReplyRetainsItsOriginalApproval(bool observed)
    {
        await using var source = new PersonalOwnerSource();
        await source.InitializeAsync();
        Assert.Contains(PersonalRead, await source.ListAsync());
        var held = source.HoldNextRunbookReply();
        var pending = source.CallAsync(observed);
        var (frame, request) = await held.WaitAsync(TestTimeout);
        Assert.False(pending.IsCompleted);
        Assert.Equal(1, source.RunbookCalls);

        source.ReapproveRunbooks();
        await source.ReplyAsync(frame, request, PersonalAnswerJson);
        AssertPersonalRejected(await pending.WaitAsync(TestTimeout), observed);
        Assert.Equal(1, source.RunbookCalls);
        AssertPersonalSuccess(await source.CallAsync(observed, OtherPersonalRead).WaitAsync(TestTimeout), observed);
        Assert.Equal(1, source.GuideCalls);
        Assert.Equal(1, source.GuideAdmissions);

        await ReconcilePersonalCatalog(source.Grain, default).WaitAsync(TestTimeout);
        Assert.Contains(PersonalRead, await source.ListAsync());
        AssertPersonalSuccess(await source.CallAsync(observed).WaitAsync(TestTimeout), observed);
        Assert.Equal(2, source.RunbookCalls);
    }
}
