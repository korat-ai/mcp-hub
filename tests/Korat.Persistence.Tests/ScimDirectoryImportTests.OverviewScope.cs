using System.Collections.Immutable;
using System.Text.Json;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;
using Korat.Persistence.DirectoryImport;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Korat.Persistence.Tests;

public sealed partial class ScimDirectoryImportTests
{
    [SkippableFact]
    public Task FirstLocalInvitationRequiresAnUnclaimedSubjectInThatOrganization() => WithPostgresAsync(async factory =>
    {
        var clock = new Clock(InitialTime);
        await SeedAccountsAsync(factory);
        var ownerA = await SeedStatusActorAsync(factory, _ownerA);
        var ownerB = await SeedStatusActorAsync(factory, _ownerB);
        var employee = await SeedStatusActorAsync(factory, _employee);
        var sharing = new EfOrganizationSharing(factory, clock);
        var a = await EnableNamedDirectoryAsync(factory, clock, ownerA, "Same company");
        await EnableNamedDirectoryAsync(factory, clock, ownerB, "Same company");
        var invitationA = await Invite(ownerA);
        var invitationB = await Invite(ownerB);
        Assert.Equal(new[] { invitationA, invitationB }.Order(),
            (await sharing.OverviewAsync(employee)).Received.Select(i => i.Id).Order());

        // A retained directory record for another user can reserve the same
        // subject even though the invited account is not yet a member.
        var prior = new OrganizationMember(_colleague with { Subject = _employee.Subject },
            null, MembershipStatus.Removed, false, false, 1, null, 1, ImmutableDictionary<Guid, long>.Empty);
        await using (var db = factory.CreateDbContext())
        {
            db.Add(new OrganizationMemberRecord
            {
                OrganizationId = a.Source.Organization.Value, UserId = prior.Identity.User,
                Subject = prior.Identity.Subject, MemberJson = JsonSerializer.Serialize(prior)
            });
            await db.SaveChangesAsync();
        }
        var available = Assert.Single((await sharing.OverviewAsync(employee)).Received);
        Assert.Equal(invitationB, available.Id);
        var rejected = await Assert.ThrowsAsync<SharingRejected>(() => sharing.ApplyAsync(employee,
            new AnswerInvitation(Guid.NewGuid(), invitationA, true)));
        Assert.Equal(SharingFailure.Unavailable, rejected.Reason);
        await sharing.ApplyAsync(employee, new AnswerInvitation(Guid.NewGuid(), invitationB, true));
        Assert.Equal("accepted", Assert.Single((await sharing.OverviewAsync(employee)).Received).Status);

        async Task<Guid> Invite(SharingActor owner)
        {
            var space = Assert.Single((await sharing.OverviewAsync(owner)).OwnedSpaces);
            return (await sharing.ApplyAsync(owner, new InviteAccount(Guid.NewGuid(), space.SpaceId,
                space.OrganizationId!.Value, space.BindingId!.Value, _employee.User.Value))).InvitationId!.Value;
        }
    });

    [SkippableFact]
    public Task OwnerOverviewMaterializesOnlyRelevantOrganizationMembers() => WithPostgresAsync(async factory =>
    {
        var clock = new Clock(InitialTime);
        await SeedAccountsAsync(factory);
        var ownerA = await SeedStatusActorAsync(factory, _ownerA);
        var ownerB = await SeedStatusActorAsync(factory, _ownerB);
        var employee = await SeedStatusActorAsync(factory, _employee);
        var colleague = await SeedStatusActorAsync(factory, _colleague);
        var a = await EnableNamedDirectoryAsync(factory, clock, ownerA, "Same company");
        var b = await EnableNamedDirectoryAsync(factory, clock, ownerB, "Same company");
        var orgA = a.Source.Organization.Value;
        var orgB = b.Source.Organization.Value;
        Assert.NotEqual(orgA, orgB);

        // Each owner is an ordinary imported employee in the other organization. A
        // global list of user IDs combined with organization IDs would load wrong pairs.
        var repository = new EfOrganizationDirectory(factory, clock);
        await Import(a, _ownerB, _employee, _colleague);
        await Import(b, _ownerA, _employee, _colleague);
        var sharing = new EfOrganizationSharing(factory, clock);
        var spaceA = Assert.Single((await sharing.OverviewAsync(ownerA)).OwnedSpaces);
        var spaceB = Assert.Single((await sharing.OverviewAsync(ownerB)).OwnedSpaces);
        var invitationA = await Invite(ownerA, spaceA, employee);
        var invitationB = await Invite(ownerB, spaceB, employee);

        var counter = new OverviewMemberMaterialization();
        var measured = new EfOrganizationSharing(factory.WithInterceptor(counter), clock);
        var ownerAMembers = new[] { (orgA, _ownerA.User), (orgB, _ownerA.User) };
        var ownerBMembers = new[] { (orgA, _ownerB.User), (orgB, _ownerB.User) };
        var employeeMembers = new[] { (orgA, _employee.User), (orgB, _employee.User), (orgA, _ownerA.User), (orgB, _ownerB.User) };
        var colleagueMembers = new[] { (orgA, _colleague.User), (orgB, _colleague.User) };

        CheckOwner(await View(ownerA, "owner A, pending", ownerAMembers), spaceA, (invitationA, employee, "pending"));
        CheckOwner(await View(ownerB, "owner B, pending", ownerBMembers), spaceB, (invitationB, employee, "pending"));
        CheckRecipient(await View(employee, "employee, both pending", employeeMembers),
            (invitationA, spaceA, "pending"), (invitationB, spaceB, "pending"));
        CheckRecipient(await View(colleague, "colleague, no invitations", colleagueMembers));

        await sharing.ApplyAsync(employee, new AnswerInvitation(Guid.NewGuid(), invitationA, true));
        var colleagueInvitation = await Invite(ownerA, spaceA, colleague);
        CheckOwner(await View(ownerA, "owner A, accepted and pending", [.. ownerAMembers, (orgA, _employee.User)]),
            spaceA, (invitationA, employee, "accepted"), (colleagueInvitation, colleague, "pending"));
        CheckOwner(await View(ownerB, "owner B, still pending", ownerBMembers), spaceB, (invitationB, employee, "pending"));
        CheckRecipient(await View(employee, "employee, one accepted", employeeMembers),
            (invitationA, spaceA, "accepted"), (invitationB, spaceB, "pending"));
        CheckRecipient(await View(colleague, "colleague, pending in A", [.. colleagueMembers, (orgA, _ownerA.User)]),
            (colleagueInvitation, spaceA, "pending"));

        await sharing.ApplyAsync(employee, new AnswerInvitation(Guid.NewGuid(), invitationB, true));
        CheckOwner(await View(ownerA, "owner A, another organization accepted", [.. ownerAMembers, (orgA, _employee.User)]),
            spaceA, (invitationA, employee, "accepted"), (colleagueInvitation, colleague, "pending"));
        CheckOwner(await View(ownerB, "owner B, accepted", [.. ownerBMembers, (orgB, _employee.User)]),
            spaceB, (invitationB, employee, "accepted"));
        CheckRecipient(await View(employee, "employee, both accepted", employeeMembers),
            (invitationA, spaceA, "accepted"), (invitationB, spaceB, "accepted"));
        CheckRecipient(await View(colleague, "colleague, still pending in A", [.. colleagueMembers, (orgA, _ownerA.User)]),
            (colleagueInvitation, spaceA, "pending"));

        async Task Import(DirectoryConfiguration config, params LinkedIdentity[] identities)
        {
            var people = identities.Select((identity, i) => new AdUser(Guid.NewGuid(), identity,
                $"CN=Person{i},DC=example,DC=test", "engineering")).ToArray();
            var group = new AdGroup(Guid.NewGuid(), "Staff", people.Select(person => person.Dn).ToArray());
            await ApplyAdReadAsync(new ScimDirectoryImporter(repository, config),
                AdRead(config.Source, 1, InitialTime, people, DepartmentTree(), [group]));
        }

        async Task<Guid> Invite(SharingActor owner, SharingSpace space, SharingActor recipient) =>
            (await sharing.ApplyAsync(owner, new InviteAccount(Guid.NewGuid(), space.SpaceId,
                space.OrganizationId!.Value, space.BindingId!.Value, recipient.Identity.User.Value))).InvitationId!.Value;

        async Task<SharingOverview> View(SharingActor actor, string label, (Guid Organization, UserId User)[] expected)
        {
            counter.Pairs.Clear();
            var view = await measured.OverviewAsync(actor);
            Assert.Equal(actor.Identity.User.Value, view.AccountId);
            // Assert both directions using fixture identities, regardless of SQL shape/order.
            Assert.NotEmpty(counter.Pairs);
            Assert.True(counter.Pairs.SetEquals(expected),
                $"{label}: loaded membership pairs differ (expected {expected.Length}, actual {counter.Pairs.Count}).");
            return view;
        }

        void CheckOwner(SharingOverview view, SharingSpace space, params (Guid Id, SharingActor Recipient, string Status)[] expected)
        {
            var organization = Assert.Single(view.Organizations);
            Assert.Equal(space.OrganizationId, organization.Id);
            Assert.Equal("Same company", organization.Name);
            Assert.Equal(space, Assert.Single(view.OwnedSpaces));
            Assert.Empty(view.Received);
            Assert.Equal(expected.Length, view.Sent.Count);
            foreach (var entry in expected)
            {
                var sent = Assert.Single(view.Sent, invite => invite.Id == entry.Id);
                Assert.Equal(space.OrganizationId, sent.OrganizationId);
                Assert.Equal(space.SpaceId, sent.SpaceId);
                Assert.Equal(entry.Recipient.Identity.User.Value, sent.RecipientId);
                Assert.Equal(entry.Status, sent.Status);
                if (entry.Status == "accepted")
                    Assert.Equal(new SharingAssignmentCheck("matched", InitialTime), sent.AssignmentCheck);
                else
                    CheckNoAssignmentCheck(sent);
            }
        }

        void CheckRecipient(SharingOverview view, params (Guid Id, SharingSpace Space, string Status)[] expected)
        {
            Assert.Empty(view.Organizations);
            Assert.Empty(view.Sent);
            Assert.Equal(expected.Length, view.Received.Count);
            foreach (var entry in expected)
            {
                var received = Assert.Single(view.Received, invite => invite.Id == entry.Id);
                Assert.Equal(entry.Space.OrganizationId, received.OrganizationId);
                Assert.Equal(entry.Space.SpaceId, received.SpaceId);
                Assert.Equal(view.AccountId, received.RecipientId);
                Assert.Equal(entry.Status, received.Status);
                CheckNoAssignmentCheck(received);
            }
        }
    });

    private sealed class OverviewMemberMaterialization : IMaterializationInterceptor
    {
        public HashSet<(Guid Organization, UserId User)> Pairs { get; } = [];

        public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
        {
            if (entity is OrganizationMemberRecord member)
                Pairs.Add((member.OrganizationId, member.UserId));
            return entity;
        }
    }
}
