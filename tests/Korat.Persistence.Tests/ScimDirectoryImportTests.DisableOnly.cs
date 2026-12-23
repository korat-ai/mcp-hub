using System.Text;
using Korat.Domain.Organizations;
using Korat.Persistence.DirectoryImport;

namespace Korat.Persistence.Tests;

public sealed partial class ScimDirectoryImportTests
{
    [SkippableFact]
    public Task ActiveDirectoryDisableAloneInvalidatesOnlyTheAffectedOrganizationSession() => WithPostgresAsync(async factory =>
    {
        var clock = new Clock(InitialTime);
        var store = new EfOrganizationDirectory(factory, clock);
        await SeedAccountsAsync(factory);
        var importer = await CreateAsync(store, _sourceA, _ownerA);
        var second = await CreateAsync(store, _sourceB, _ownerB);
        var anna = new AdUser(Guid.NewGuid(), _employee, "CN=Anna,OU=Staff,DC=example,DC=test", "engineering");
        var ben = new AdUser(Guid.NewGuid(), _colleague, "CN=Ben,OU=Staff,DC=example,DC=test", "engineering");
        var staff = new AdGroup(Guid.NewGuid(), "Staff", [anna.Dn, ben.Dn]);
        var departments = DepartmentTree();
        AdReadFixture Snapshot(long revision, bool active) =>
            AdRead(_sourceA, revision, clock.GetUtcNow(), [anna with { Active = active }, ben], departments, [staff]);
        var initial = Snapshot(1, true);
        await ApplyAdReadAsync(importer, initial);
        await ApplyAdReadAsync(second, AdRead(_sourceB, 1, clock.GetUtcNow(), [anna, ben], DepartmentTree(), [staff]));
        var owner = Assert.IsType<OrganizationSession>(await store.SignInAsync(_sourceA.Organization, _ownerA));
        var session = Assert.IsType<OrganizationSession>(await store.SignInAsync(_sourceA.Organization, _employee));
        var other = Assert.IsType<OrganizationSession>(await store.SignInAsync(_sourceB.Organization, _employee));
        var peer = Assert.IsType<OrganizationSession>(await store.SignInAsync(_sourceA.Organization, _colleague));
        var before = Assert.IsType<OrganizationMember>(await store.ResolveAsync(session));
        Assert.True(before.IsActive);
        Assert.False(before.LocallySuspended);
        Assert.Single(before.GroupGenerations);
        var otherState = await CaptureAsync(factory, _sourceB);
        var peerState = await ReadStoredAdMemberAsync(factory, _sourceA, _colleague);

        clock.Advance(TimeSpan.FromMinutes(1));
        var change = Snapshot(2, false);
        // Exactly one byte differs. Only Anna changes from 512 to 514.
        Assert.Equal(initial.Bytes.Length, change.Bytes.Length);
        Assert.Single(initial.Bytes.Zip(change.Bytes), pair => pair.First != pair.Second);
        Assert.Equal("userAccountControl: 514", Encoding.UTF8.GetString(change.Bytes).Split('\n')[3]);
        Assert.Equal("userAccountControl: 512", Encoding.UTF8.GetString(initial.Bytes).Split('\n')[3]);
        var target = new DirectoryAutomationTarget(_sourceA, Guid.NewGuid());
        var source = new AdLdifExportSource(_sourceA, _ => Task.FromResult<AdLdifApproval?>(change.Approval),
            (_, _) => Task.FromResult<Stream>(new MemoryStream(change.Bytes, writable: false)));
        var job = new DirectoryAutomationJob(importer, target.Installation,
            new ContinuityPolicy(target, clock.GetUtcNow().AddHours(2)), source, clock);
        Assert.NotNull(await store.ResolveAsync(session));
        Assert.Equal(DirectoryAutomationOutcome.Completed, (await job.RunOnceAsync()).Outcome);
        var restarted = new EfOrganizationDirectory(factory, clock);
        Assert.Null(await restarted.ResolveAsync(session));
        Assert.Null(await restarted.SignInAsync(_sourceA.Organization, _employee));
        var stopped = await ReadStoredAdMemberAsync(factory, _sourceA, _employee);
        Assert.False(stopped.LocallySuspended);
        Assert.Equal(MembershipStatus.Suspended, stopped.Status);
        Assert.True(stopped.Generation > before.Generation);
        Assert.Null(stopped.Department);
        Assert.Empty(stopped.GroupGenerations);
        Assert.Single(await restarted.PendingAsync(_sourceA.Organization), x => x.OperationId == change.Approval.OperationId);
        var disabled = await CaptureAsync(factory, _sourceA);
        Assert.Equal(DirectoryAutomationOutcome.Completed, (await job.RunOnceAsync()).Outcome);
        Assert.Equal(disabled, await CaptureAsync(factory, _sourceA));
        await OthersContinue();

        // Replaying the earlier active observation must leave this disabled session invalid.
        change = initial;
        Assert.Equal(DirectoryAutomationOutcome.Completed, (await job.RunOnceAsync()).Outcome);
        Assert.Null(await restarted.SignInAsync(_sourceA.Organization, _employee));
        Assert.Null(await restarted.ResolveAsync(session));
        Assert.Equal(disabled, await CaptureAsync(factory, _sourceA));
        await OthersContinue();

        clock.Advance(TimeSpan.FromMinutes(1));
        change = Snapshot(3, true);
        Assert.Equal(DirectoryAutomationOutcome.Completed, (await job.RunOnceAsync()).Outcome);
        Assert.Null(await restarted.ResolveAsync(session));
        var resumed = Assert.IsType<OrganizationSession>(await restarted.SignInAsync(_sourceA.Organization, _employee));
        Assert.True(resumed.Generation > stopped.Generation);
        var member = Assert.IsType<OrganizationMember>(await restarted.ResolveAsync(resumed));
        Assert.False(member.Administrator);
        Assert.Equal(before.Identity, member.Identity);
        Assert.Equal(before.Department, member.Department);
        var (groupId, oldGeneration) = Assert.Single(before.GroupGenerations);
        Assert.Equal(groupId, Assert.Single(member.GroupGenerations).Key);
        Assert.True(member.GroupGenerations[groupId] > oldGeneration);
        await OthersContinue();

        async Task OthersContinue()
        {
            Assert.NotNull(await restarted.ResolveAsync(owner));
            Assert.NotNull(await restarted.ResolveAsync(other));
            var colleague = Assert.IsType<OrganizationMember>(await restarted.ResolveAsync(peer));
            Assert.Equal(peerState.Generation, colleague.Generation);
            Assert.Equal(peerState.GroupGenerations.ToArray(), colleague.GroupGenerations.ToArray());
            Assert.Equal(otherState, await CaptureAsync(factory, _sourceB));
            await AssertPersonalAccountAsync(factory);
        }
    });
}
