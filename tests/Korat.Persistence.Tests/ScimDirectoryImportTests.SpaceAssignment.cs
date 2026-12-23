using System.Data;
using System.Text.Json;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;
using Korat.Persistence.DirectoryImport;
using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence.Tests;

public sealed partial class ScimDirectoryImportTests
{
    [SkippableFact]
    public Task ActiveDirectorySpaceAssignmentChecksFollowFreshnessAndOriginalMembership() => WithPostgresAsync(async factory =>
    {
        var clock = new Clock(InitialTime);
        await SeedAccountsAsync(factory);
        var ownerA = await SeedStatusActorAsync(factory, _ownerA);
        var ownerB = await SeedStatusActorAsync(factory, _ownerB);
        var employee = await SeedStatusActorAsync(factory, _employee);
        var colleague = await SeedStatusActorAsync(factory, _colleague);
        const string employeeName = "Synthetic Anna";
        const string colleagueName = "Synthetic Ben";
        await using (var db = factory.CreateDbContext())
        {
            var annaAccount = await db.Users.SingleAsync(u => u.Id == _employee.User);
            var benAccount = await db.Users.SingleAsync(u => u.Id == _colleague.User);
            db.Entry(annaAccount).CurrentValues.SetValues(annaAccount with { DisplayName = employeeName });
            db.Entry(benAccount).CurrentValues.SetValues(benAccount with { DisplayName = colleagueName });
            await db.SaveChangesAsync();
        }

        var a = await EnableNamedDirectoryAsync(factory, clock, ownerA, "Same company");
        var b = await EnableNamedDirectoryAsync(factory, clock, ownerB, "Same company");
        Assert.NotEqual(a.Source.Organization, b.Source.Organization);
        var repository = new EfOrganizationDirectory(factory, clock);
        var importerA = new ScimDirectoryImporter(repository, a);
        var importerB = new ScimDirectoryImporter(repository, b);
        var anna = new AdUser(Guid.NewGuid(), _employee, "CN=Anna,OU=Staff,DC=example,DC=test", "engineering");
        var ben = new AdUser(Guid.NewGuid(), _colleague, "CN=Ben,OU=Staff,DC=example,DC=test", "engineering");
        var staff = new AdGroup(Guid.NewGuid(), "Staff", [anna.Dn, ben.Dn]);
        var departmentsA = DepartmentTree();
        var departmentsB = DepartmentTree();
        AdReadFixture SnapshotA(long revision, bool active = true) =>
            AdRead(a.Source, revision, clock.GetUtcNow(), [anna with { Active = active }, ben], departmentsA, [staff]);
        AdReadFixture SnapshotB(long revision) =>
            AdRead(b.Source, revision, clock.GetUtcNow(), [anna, ben], departmentsB, [staff]);
        var initial = SnapshotA(1);
        await ApplyAdReadAsync(importerA, initial);
        await ApplyAdReadAsync(importerB, SnapshotB(1));
        var sharing = new EfOrganizationSharing(factory, clock);
        var spaceA = Assert.Single((await sharing.OverviewAsync(ownerA)).OwnedSpaces);
        var spaceB = Assert.Single((await sharing.OverviewAsync(ownerB)).OwnedSpaces);
        var oldId = await Invite(ownerA, spaceA, employee);
        var peerId = await Invite(ownerA, spaceA, colleague);
        var otherId = await Invite(ownerB, spaceB, employee);
        await CheckPending(ownerA, employee, oldId);
        await CheckPending(ownerA, colleague, peerId);
        var firstAcceptance = new AnswerInvitation(Guid.NewGuid(), oldId, true);
        await sharing.ApplyAsync(employee, firstAcceptance);
        await sharing.ApplyAsync(colleague, new AnswerInvitation(Guid.NewGuid(), peerId, true));
        await sharing.ApplyAsync(employee, new AnswerInvitation(Guid.NewGuid(), otherId, true));
        var original = Assert.IsType<SpaceAssignment>(await sharing.ResolveAsync(employee, spaceA.SpaceId));
        var peer = Assert.IsType<SpaceAssignment>(await sharing.ResolveAsync(colleague, spaceA.SpaceId));
        var other = Assert.IsType<SpaceAssignment>(await sharing.ResolveAsync(employee, spaceB.SpaceId));
        Assert.Equal(oldId, original.AssignmentId);
        Assert.Equal(a.Source.Organization, original.Member.Organization);
        Assert.Equal(b.Source.Organization, other.Member.Organization);
        await CheckOutgoing(ownerA, oldId, "matched", employeeName);
        await CheckOutgoing(ownerA, peerId, "matched", colleagueName);
        await CheckReceived(employee, oldId, otherId);
        await CheckReceived(colleague, peerId);
        await OthersContinue();

        // Staleness alone does not advance an assignment's generation. Refresh B
        // independently first, so the A deadline cannot masquerade as an outage of both.
        clock.Advance(a.MaximumAge - TimeSpan.FromMinutes(1));
        await ApplyAdReadAsync(importerB, SnapshotB(2));
        await CheckOutgoing(ownerA, oldId, "matched", employeeName);
        clock.Advance(TimeSpan.FromMinutes(1));
        var beforeStale = await CaptureAsync(factory, a.Source);
        var beforeRead = await CaptureInvitations();
        await CheckOutgoing(ownerA, oldId, "unconfirmed", null);
        await CheckOutgoing(ownerA, peerId, "unconfirmed", null);
        await CheckReceived(employee, otherId);
        await CheckReceived(colleague);
        Assert.Null(await sharing.ResolveAsync(employee, spaceA.SpaceId));
        Assert.Null(await sharing.ResolveAsync(colleague, spaceA.SpaceId));
        Assert.Equal(original.Member.Generation, (await ReadStoredAdMemberAsync(factory, a.Source, _employee)).Generation);
        await OtherOrganizationContinues();
        Assert.Equal(beforeStale, await CaptureAsync(factory, a.Source));
        Assert.Equal(beforeRead, await CaptureInvitations());

        await ApplyAdReadAsync(importerA, SnapshotA(2));
        await CheckOutgoing(ownerA, oldId, "matched", employeeName);
        Assert.Equal(original, await sharing.ResolveAsync(employee, spaceA.SpaceId));
        await CheckReceived(employee, oldId, otherId);
        var otherDirectory = await CaptureAsync(factory, b.Source);
        await OthersContinue();

        clock.Advance(TimeSpan.FromMinutes(1));
        await ApplyAdReadAsync(importerA, SnapshotA(3, active: false));
        var disabled = await ReadStoredAdMemberAsync(factory, a.Source, _employee);
        Assert.Equal(MembershipStatus.Suspended, disabled.Status);
        Assert.True(disabled.Generation > original.Member.Generation);
        Assert.Null(await repository.ResolveAsync(original.Member));
        await CheckOutgoing(ownerA, oldId, "unconfirmed", null);
        await CheckReceived(employee, otherId);
        Assert.Null(await sharing.ResolveAsync(employee, spaceA.SpaceId));
        await OthersContinue();

        // The previously active export and original membership cannot restore the old assignment.
        await ApplyAdReadAsync(importerA, initial);
        await CheckOutgoing(ownerA, oldId, "unconfirmed", null);
        Assert.Null(await sharing.ResolveAsync(employee, spaceA.SpaceId));
        await OthersContinue();

        clock.Advance(TimeSpan.FromMinutes(1));
        await ApplyAdReadAsync(importerA, SnapshotA(4));
        var returned = Assert.IsType<OrganizationSession>(await repository.SignInAsync(a.Source.Organization, _employee));
        Assert.True(returned.Generation > disabled.Generation);
        Assert.Null(await repository.ResolveAsync(original.Member));
        await CheckOutgoing(ownerA, oldId, "reinvite", null);
        await CheckReceived(employee, otherId);
        Assert.Null(await sharing.ResolveAsync(employee, spaceA.SpaceId));
        var conflict = await Assert.ThrowsAsync<SharingRejected>(() => Invite(ownerA, spaceA, employee));
        Assert.Equal(SharingFailure.Conflict, conflict.Reason);
        await OthersContinue();

        // An existing assignment is pinned to its login, but a new invitation
        // needs one unambiguous SSO link. Other providers do not participate.
        var secondLogin = new ExternalLogin
        {
            Id = Guid.NewGuid(), UserId = _employee.User, Provider = LoginProvider.KoratSso,
            ProviderUserId = "anna-other", EmailAtLink = "anna-other@example.invalid",
            EmailVerified = true, LinkedAt = clock.GetUtcNow()
        };
        await using (var db = factory.CreateDbContext())
        {
            db.ExternalLogins.Add(secondLogin);
            db.ExternalLogins.Add(secondLogin with { Id = Guid.NewGuid(), Provider = LoginProvider.GitHub });
            await db.SaveChangesAsync();
        }
        var ambiguous = await Assert.ThrowsAsync<SharingRejected>(() => Invite(ownerA, spaceA, employee));
        Assert.Equal(SharingFailure.Unavailable, ambiguous.Reason);
        await CheckOutgoing(ownerA, oldId, "unconfirmed", null);
        await CheckReceived(employee, otherId);
        await OthersContinue();
        await using (var db = factory.CreateDbContext())
        {
            db.ExternalLogins.Remove(secondLogin);
            await db.SaveChangesAsync();
        }
        await CheckOutgoing(ownerA, oldId, "reinvite", null);

        await sharing.ApplyAsync(ownerA, new RevokeInvitation(Guid.NewGuid(), oldId));
        Assert.DoesNotContain((await sharing.OverviewAsync(ownerA)).Sent, invite => invite.Id == oldId);
        Assert.Null(await sharing.ResolveAsync(employee, spaceA.SpaceId));
        await using (var db = factory.CreateDbContext())
        await using (var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead))
        {
            var removed = Assert.Single(await sharing.ReadRemovalsAsync(db, ownerA, a.Source.Organization.Value,
                spaceA.SpaceId, spaceA.BindingId!.Value, oldId, null, 10, CancellationToken.None));
            Assert.Equal(new RemovedAssignment(oldId, null, clock.GetUtcNow(), true), removed);
            await tx.CommitAsync();
        }
        var newId = await Invite(ownerA, spaceA, employee);
        Assert.NotEqual(oldId, newId);
        await CheckPending(ownerA, employee, newId);
        Assert.Null(await sharing.ResolveAsync(employee, spaceA.SpaceId));
        Assert.True((await sharing.ApplyAsync(employee, firstAcceptance)).Replayed);
        var lateAcceptance = await Assert.ThrowsAsync<SharingRejected>(() => sharing.ApplyAsync(employee,
            new AnswerInvitation(Guid.NewGuid(), oldId, true)));
        Assert.Equal(SharingFailure.Conflict, lateAcceptance.Reason);
        Assert.Null(await sharing.ResolveAsync(employee, spaceA.SpaceId));
        await sharing.ApplyAsync(employee, new AnswerInvitation(Guid.NewGuid(), newId, true));
        await CheckOutgoing(ownerA, newId, "matched", employeeName);
        var replacement = Assert.IsType<SpaceAssignment>(await sharing.ResolveAsync(employee, spaceA.SpaceId));
        Assert.Equal(newId, replacement.AssignmentId);
        Assert.Equal(original.BindingId, replacement.BindingId);
        Assert.Equal(returned, replacement.Member);
        await CheckReceived(employee, newId, otherId);
        Assert.Null(await repository.ResolveAsync(original.Member));
        await OthersContinue();
        Assert.Equal(otherDirectory, await CaptureAsync(factory, b.Source));

        async Task<Guid> Invite(SharingActor owner, SharingSpace space, SharingActor recipient) =>
            (await sharing.ApplyAsync(owner, new InviteAccount(Guid.NewGuid(), space.SpaceId,
                space.OrganizationId!.Value, space.BindingId!.Value, recipient.Identity.User.Value))).InvitationId!.Value;

        async Task CheckPending(SharingActor owner, SharingActor recipient, Guid id)
        {
            var sent = Assert.Single((await sharing.OverviewAsync(owner)).Sent, invite => invite.Id == id);
            var received = Assert.Single((await sharing.OverviewAsync(recipient)).Received, invite => invite.Id == id);
            Assert.Equal("pending", sent.Status);
            Assert.Equal("pending", received.Status);
            CheckNoAssignmentCheck(sent);
            CheckNoAssignmentCheck(received);
        }

        async Task CheckOutgoing(SharingActor owner, Guid id, string state, string? name)
        {
            var view = await sharing.OverviewAsync(owner);
            var invite = Assert.Single(view.Sent, invite => invite.Id == id);
            Assert.Equal("accepted", invite.Status);
            Assert.Equal(name, invite.RecipientName);
            Assert.Equal(new SharingAssignmentCheck(state, clock.GetUtcNow()), invite.AssignmentCheck);
            var json = JsonSerializer.SerializeToElement(invite, JsonSerializerOptions.Web);
            AssertJsonProperties(json, "id", "spaceId", "spaceName", "organizationId", "organizationName", "recipientId",
                "status", "expiresAt", "recipientName", "assignmentCheck");
            var check = json.GetProperty("assignmentCheck");
            AssertJsonProperties(check, "state", "checkedAt");
            Assert.Equal(state, check.GetProperty("state").GetString());
            Assert.Equal(clock.GetUtcNow(), check.GetProperty("checkedAt").GetDateTimeOffset());
        }

        async Task CheckReceived(SharingActor recipient, params Guid[] ids)
        {
            var view = await sharing.OverviewAsync(recipient);
            Assert.Equal(ids.Order(), view.Received.Select(invite => invite.Id).Order());
            Assert.Empty(view.Organizations);
            Assert.Empty(view.Sent);
            Assert.All(view.Received, invite =>
            {
                Assert.Equal("accepted", invite.Status);
                CheckNoAssignmentCheck(invite);
            });
        }

        async Task OtherOrganizationContinues()
        {
            await CheckOutgoing(ownerB, otherId, "matched", employeeName);
            Assert.Equal(other, await sharing.ResolveAsync(employee, spaceB.SpaceId));
            Assert.Equal(otherId, Assert.Single((await sharing.OverviewAsync(ownerB)).Sent).Id);
        }

        async Task OthersContinue()
        {
            await CheckOutgoing(ownerA, peerId, "matched", colleagueName);
            await CheckReceived(colleague, peerId);
            Assert.Equal(peer, await sharing.ResolveAsync(colleague, spaceA.SpaceId));
            await OtherOrganizationContinues();
            var privateSpace = Assert.Single((await sharing.OverviewAsync(employee)).OwnedSpaces);
            Assert.Equal("personal", privateSpace.SpaceId);
            Assert.Null(privateSpace.OrganizationId);
            Assert.Null(privateSpace.BindingId);
            await using var db = factory.CreateDbContext();
            var account = await db.Users.SingleAsync(u => u.Id == _employee.User);
            Assert.Equal(UserStatus.Active, account.Status);
            var personal = await db.Spaces.SingleAsync(s => s.Id == "personal");
            Assert.True(personal.IsDefault);
            Assert.Equal(_employee.User.ToString(), personal.OwnerUserId);
            var membership = Assert.Single(await db.SpaceMembers.Where(m => m.SpaceId == "personal").ToListAsync());
            Assert.Equal(SpaceMemberRole.Owner, membership.Role);
            Assert.Equal(_employee.User.ToString(), membership.UserId);
            Assert.Empty(await db.Grants.ToListAsync());
            Assert.Empty(await db.AgentClients.ToListAsync());
        }

        async Task<string> CaptureInvitations()
        {
            await using var db = factory.CreateDbContext();
            var invitations = await db.Set<SharingInvitation>().OrderBy(i => i.Id).ToArrayAsync();
            var changes = await db.Set<SharingChange>().OrderBy(c => c.ActorId).ThenBy(c => c.OperationId).ToArrayAsync();
            return JsonSerializer.Serialize(new { invitations, changes });
        }
    });

    private static void CheckNoAssignmentCheck(SharingInvite invite)
    {
        Assert.Null(invite.AssignmentCheck);
        Assert.Null(invite.RecipientName);
        AssertJsonProperties(JsonSerializer.SerializeToElement(invite, JsonSerializerOptions.Web), "id", "spaceId", "spaceName",
            "organizationId", "organizationName", "recipientId", "status", "expiresAt", "recipientName");
    }
}
