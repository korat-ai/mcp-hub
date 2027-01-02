using System.Text.Json;
using Korat.Cloud.Security.Audit;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Orleans;
using Orleans.Core.Internal;
using Orleans.Runtime;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationSharingWebTests
{
    [Fact]
    public Task SharingInvitationActorRejectsBlankSpaceKeysBeforeDispatch() => WithFreshDatabaseAsync(async connection =>
    {
        var probe = new SpaceSharingActivationProbe();
        await using var cluster = SpaceSharingCluster(connection, probe);
        await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await using var app = await Host(connection, bindingCluster: cluster.Client);
        using var owner = await Login(app, "owner");
        using var guest = await Login(app, "guest");
        var manager = await Overview(owner);
        var recipient = await Overview(guest);
        var active = await Enable(owner, manager);
        await using var db = Factory(app).CreateDbContext();
        var before = await SharingAuditCount(db);
        var blank = Spaces("%20");
        Assert.Equal(NotFound, await Send(owner, blank + "/enable",
            new { manager.AccountId, operationId = Guid.NewGuid(), organizationName = "Other" }));
        Assert.Equal(NotFound, await Send(owner, blank + "/disable",
            new { manager.AccountId, operationId = Guid.NewGuid(), active.OrganizationId, active.BindingId }));
        Assert.Equal(NotFound, await Send(owner, blank + "/invite",
            Target(manager.AccountId, active, recipient.AccountId)));
        Assert.Equal(NotFound, await Send(owner, Spaces("%20" + active.SpaceId) + "/invite",
            Target(manager.AccountId, active, recipient.AccountId)));
        Assert.Empty(probe.Activations(" ", nameof(ISpaceSharingGrain.EnableAsync)));
        Assert.Empty(probe.Activations(" ", nameof(ISpaceSharingGrain.DisableAsync)));
        Assert.Empty(probe.Activations(" ", nameof(ISpaceSharingGrain.InviteAsync)));
        Assert.Equal(before, await SharingAuditCount(db));
        Assert.Equal(active, Assert.Single((await Overview(owner)).OwnedSpaces));
        Assert.Empty((await Overview(guest)).Received);
    });

    [Fact]
    public Task SharingInvitationActorRoutesCommandsAndRestoresAcceptedInvitation() => WithFreshDatabaseAsync(async connection =>
    {
        var probe = new SpaceSharingActivationProbe();
        await using var cluster = SpaceSharingCluster(connection, probe);
        await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await using var app = await Host(connection, bindingCluster: cluster.Client);
        using var owner = await Login(app, "owner");
        using var guest = await Login(app, "guest");
        using var other = await Login(app, "other");
        var manager = await Overview(owner);
        var recipient = await Overview(guest);
        var otherRecipient = await Overview(other);
        var space = await Enable(owner, manager);
        var path = Spaces(space.SpaceId) + "/invite";
        var enableActivation = Assert.Single(probe.Activations(space.SpaceId, nameof(ISpaceSharingGrain.EnableAsync)).Distinct());
        var invite = new { manager.AccountId, operationId = Guid.NewGuid(), space.OrganizationId, space.BindingId, RecipientId = recipient.AccountId };
        var otherInvite = invite with { operationId = Guid.NewGuid(), RecipientId = otherRecipient.AccountId };
        var duplicate = await Task.WhenAll(Send(owner, path, invite), Send(owner, path, invite));
        Assert.All(duplicate, status => Assert.Equal(NoContent, status));
        Assert.Equal(NoContent, await Send(owner, path, otherInvite));
        var first = Assert.Single((await Overview(guest)).Received);
        var second = Assert.Single((await Overview(other)).Received);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(recipient.AccountId, first.RecipientId);
        Assert.Equal(otherRecipient.AccountId, second.RecipientId);
        Assert.Equal("pending", first.Status);
        Assert.Equal("pending", second.Status);
        var inviteCalls = probe.Activations(space.SpaceId, nameof(ISpaceSharingGrain.InviteAsync));
        Assert.Equal(3, inviteCalls.Length);
        Assert.All(inviteCalls, id => Assert.Equal(enableActivation, id));

        await using var db = Factory(app).CreateDbContext();
        var binding = space.BindingId!.Value;
        Assert.Equal(binding, Assert.Single(await LiveSpaceBindings(db, space.SpaceId)));
        Assert.Equal(2L, await InvitationCount(db, binding));
        await AssertInvitationState(db, first.Id, binding, accepted: false, closed: false);
        await AssertInvitationState(db, second.Id, binding, accepted: false, closed: false);
        await AssertInvitationChange(db, space, first.Id, manager.AccountId, invite.operationId, "invite", false, true);
        await AssertInvitationChange(db, space, second.Id, manager.AccountId, otherInvite.operationId, "invite", false);

        var guestActor = await Actor(app, guest);
        var otherActor = await Actor(app, other);
        var store = new EfOrganizationSharing(Factory(app), TimeProvider.System);
        Assert.Null(await store.ResolveAsync(guestActor, space.SpaceId));
        Assert.Null(await store.ResolveAsync(otherActor, space.SpaceId));
        var accept = new { recipient.AccountId, operationId = Guid.NewGuid() };
        var decline = new { otherRecipient.AccountId, operationId = Guid.NewGuid() };
        // A valid caller with their own account must not answer another recipient's invitation.
        Assert.Equal(NotFound, await Send(other, Invite(first.Id) + "/accept", decline));
        Assert.Equal(NotFound, await Send(guest, Invite(second.Id) + "/decline", accept));
        Assert.Equal(NoContent, await Send(guest, Invite(first.Id) + "/accept", accept));
        Assert.Equal(NoContent, await Send(other, Invite(second.Id) + "/decline", decline));
        Assert.Equal(NoContent, await Send(other, Invite(second.Id) + "/decline", decline));
        var firstActivation = Assert.Single(probe.Activations(first.Id, nameof(ISharingInvitationGrain.AnswerAsync)).Distinct());
        var secondActivation = Assert.Single(probe.Activations(second.Id, nameof(ISharingInvitationGrain.AnswerAsync)).Distinct());
        Assert.Equal(2, probe.Activations(first.Id, nameof(ISharingInvitationGrain.AnswerAsync)).Length);
        Assert.Equal(3, probe.Activations(second.Id, nameof(ISharingInvitationGrain.AnswerAsync)).Length);
        Assert.NotEqual(firstActivation, secondActivation);
        await AssertInvitationState(db, first.Id, binding, accepted: true, closed: false);
        await AssertInvitationState(db, second.Id, binding, accepted: false, closed: true);
        await AssertInvitationChange(db, space, first.Id, recipient.AccountId, accept.operationId, "accept", false);
        await AssertInvitationChange(db, space, second.Id, otherRecipient.AccountId, decline.operationId, "decline", false, true);
        var assignment = Assert.IsType<SpaceAssignment>(await store.ResolveAsync(guestActor, space.SpaceId));
        Assert.Equal((binding, first.Id), (assignment.BindingId, assignment.AssignmentId));
        Assert.Null(await store.ResolveAsync(otherActor, space.SpaceId));
        Assert.Empty((await Overview(other)).Received);

        // Real retirement in a new activation needs the committed accepted generation.
        var grain = cluster.Client.GetGrain<ISharingInvitationGrain>(first.Id);
        await grain.AsReference<IGrainManagementExtension>().DeactivateOnIdle();
        var revoke = new { manager.AccountId, operationId = Guid.NewGuid() };
        Assert.Equal(NoContent, await Send(owner, Invite(first.Id) + "/revoke", revoke));
        var restored = Assert.Single(probe.Activations(first.Id, nameof(ISharingInvitationGrain.RevokeAsync)));
        Assert.NotEqual(firstActivation, restored);
        await AssertInvitationState(db, first.Id, binding, accepted: true, closed: true);
        Assert.Null(await store.ResolveAsync(guestActor, space.SpaceId));
        await AssertInvitationChange(db, space, first.Id, manager.AccountId, revoke.operationId, "revoke", false);

        var replacement = invite with { operationId = Guid.NewGuid() };
        Assert.Equal(NoContent, await Send(owner, path, replacement));
        var next = Assert.Single((await Overview(guest)).Received);
        Assert.NotEqual(first.Id, next.Id);
        Assert.Equal("pending", next.Status);
        Assert.Equal(NoContent, await Send(owner, path, invite));
        Assert.Equal(NoContent, await Send(guest, Invite(first.Id) + "/accept", accept));
        Assert.Equal(NoContent, await Send(owner, Invite(first.Id) + "/revoke", revoke));
        Assert.Equal(Conflict, await Send(guest, Invite(next.Id) + "/accept", accept));
        Assert.Equal(next, Assert.Single((await Overview(guest)).Received));
        Assert.Null(await store.ResolveAsync(guestActor, space.SpaceId));
        await AssertInvitationState(db, next.Id, binding, accepted: false, closed: false);
        await AssertInvitationState(db, first.Id, binding, accepted: true, closed: true);
        await AssertInvitationChange(db, space, first.Id, manager.AccountId, invite.operationId, "invite", false, true, true);
        await AssertInvitationChange(db, space, first.Id, recipient.AccountId, accept.operationId, "accept", false, true);
        await AssertInvitationChange(db, space, first.Id, manager.AccountId, revoke.operationId, "revoke", false, true);
        await AssertInvitationChange(db, space, next.Id, manager.AccountId, replacement.operationId, "invite", false);
        Assert.Equal(3L, await InvitationCount(db, binding));
        Assert.Equal(1L, await SpaceBindingCount(db, space.SpaceId));
        Assert.Equal(binding, Assert.Single(await LiveSpaceBindings(db, space.SpaceId)));
    });

    [Fact]
    public Task SharingInvitationActorRevokesOnlyTheSelectedAssignment() => WithFreshDatabaseAsync(async connection =>
    {
        var probe = new SpaceSharingActivationProbe();
        await using var cluster = SpaceSharingCluster(connection, probe);
        await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await using var app = await Host(connection, bindingCluster: cluster.Client);
        using var northOwner = await Login(app, "north-owner");
        using var southOwner = await Login(app, "south-owner");
        using var guest = await Login(app, "guest");
        using var peer = await Login(app, "peer");
        var northManager = await Overview(northOwner);
        var southManager = await Overview(southOwner);
        var north = await Enable(northOwner, northManager);
        var south = await Enable(southOwner, southManager);
        Assert.NotEqual(north.OrganizationId, south.OrganizationId);
        var store = new EfOrganizationSharing(Factory(app), TimeProvider.System);
        var guestActor = await Actor(app, guest);
        var peerActor = await Actor(app, peer);

        async Task<SpaceAssignment> Join(HttpClient owner, Guid manager, SharingSpace space, HttpClient recipient)
        {
            var account = (await Overview(recipient)).AccountId;
            Assert.Equal(NoContent, await Send(owner, Spaces(space.SpaceId) + "/invite",
                Target(manager, space, account)));
            var invite = Assert.Single((await Overview(recipient)).Received, i => i.SpaceId == space.SpaceId);
            Assert.Equal(NoContent, await Send(recipient, Invite(invite.Id) + "/accept", Command(account)));
            Assert.Single(probe.Activations(invite.Id, nameof(ISharingInvitationGrain.AnswerAsync)));
            var path = await store.ResolveAsync(await Actor(app, recipient), space.SpaceId);
            Assert.NotNull(path);
            Assert.Equal(invite.Id, path.AssignmentId);
            return path;
        }

        var selected = await Join(northOwner, northManager.AccountId, north, guest);
        var colleague = await Join(northOwner, northManager.AccountId, north, peer);
        var independent = await Join(southOwner, southManager.AccountId, south, guest);
        var revoke = Invite(selected.AssignmentId) + "/revoke";
        Assert.Equal(NotFound, await Send(southOwner, revoke, Command(southManager.AccountId)));
        Assert.Equal(selected, await store.ResolveAsync(guestActor, north.SpaceId));
        Assert.Equal(NoContent, await Send(northOwner, revoke, Command(northManager.AccountId)));
        Assert.Equal(2, probe.Activations(selected.AssignmentId, nameof(ISharingInvitationGrain.RevokeAsync)).Length);
        Assert.Null(await store.ResolveAsync(guestActor, north.SpaceId));
        Assert.Equal(colleague, await store.ResolveAsync(peerActor, north.SpaceId));
        Assert.Equal(independent, await store.ResolveAsync(guestActor, south.SpaceId));
        Assert.Equal(independent.AssignmentId, Assert.Single((await Overview(guest)).Received).Id);
        Assert.Equal(colleague.AssignmentId, Assert.Single((await Overview(peer)).Received).Id);
    });

    [Fact]
    public Task SharingInvitationActorRetriesAnIncompleteInvitationReceipt() => WithFreshDatabaseAsync(async connection =>
    {
        var probe = new SpaceSharingActivationProbe { OmitNewInvitationId = true };
        await using var cluster = SpaceSharingCluster(connection, probe);
        await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await using var app = await Host(connection, bindingCluster: cluster.Client);
        using var owner = await Login(app, "owner");
        using var guest = await Login(app, "guest");
        var manager = await Overview(owner);
        var space = await Enable(owner, manager);
        var invite = new
        {
            manager.AccountId, operationId = Guid.NewGuid(), space.OrganizationId, space.BindingId,
            RecipientId = (await Overview(guest)).AccountId
        };
        var path = Spaces(space.SpaceId) + "/invite";
        await using var db = Factory(app).CreateDbContext();
        Assert.Equal(ServiceUnavailable, await Send(owner, path, invite));
        var pending = Assert.Single((await Overview(guest)).Received);
        await AssertInvitationChange(db, space, pending.Id, manager.AccountId, invite.operationId, "invite");
        Assert.Equal(NoContent, await Send(owner, path, invite));
        Assert.Equal(pending, Assert.Single((await Overview(guest)).Received));
        Assert.Equal(1L, await InvitationCount(db, space.BindingId!.Value));
        await AssertInvitationChange(db, space, pending.Id, manager.AccountId, invite.operationId, "invite", true);
    });

    [Fact]
    public Task SharingInvitationActorKeepsAssignmentClosedWhenAcceptanceRacesWithdrawal() => WithFreshDatabaseAsync(async connection =>
    {
        var probe = new SpaceSharingActivationProbe();
        await using var cluster = SpaceSharingCluster(connection, probe);
        await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await using var app = await Host(connection, bindingCluster: cluster.Client);
        using var owner = await Login(app, "owner");
        using var guest = await Login(app, "guest");
        var manager = await Overview(owner);
        var recipient = await Overview(guest);
        var space = await Enable(owner, manager);
        var actor = await Actor(app, guest);
        var store = new EfOrganizationSharing(Factory(app), TimeProvider.System);
        await using var db = Factory(app).CreateDbContext();
        var binding = space.BindingId!.Value;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            Assert.Equal(NoContent, await Send(owner, Spaces(space.SpaceId) + "/invite", Target(manager.AccountId, space, recipient.AccountId)));
            var id = Assert.Single((await Overview(guest)).Received).Id;
            var accept = new { recipient.AccountId, operationId = Guid.NewGuid() };
            var revoke = new { manager.AccountId, operationId = Guid.NewGuid() };
            var results = await Task.WhenAll(Send(guest, Invite(id) + "/accept", accept), Send(owner, Invite(id) + "/revoke", revoke));
            Assert.Contains(results[0], new[] { NoContent, Conflict });
            Assert.Equal(NoContent, results[1]);
            Assert.Equal(Assert.Single(probe.Activations(id, nameof(ISharingInvitationGrain.AnswerAsync))),
                Assert.Single(probe.Activations(id, nameof(ISharingInvitationGrain.RevokeAsync))));
            var accepted = results[0] == NoContent;
            await AssertInvitationState(db, id, binding, accepted, closed: true);
            Assert.Empty((await Overview(guest)).Received);
            Assert.Null(await store.ResolveAsync(actor, space.SpaceId));
            Assert.Equal(results[0], await Send(guest, Invite(id) + "/accept", accept));
            Assert.Null(await store.ResolveAsync(actor, space.SpaceId));
            await AssertInvitationChange(db, space, id, manager.AccountId, revoke.operationId, "revoke", false);
            if (accepted)
                await AssertInvitationChange(db, space, id, recipient.AccountId, accept.operationId, "accept", false, true);
            else
                await AssertNoInvitationChange(db, space, id, recipient.AccountId, accept.operationId, "accept");
        }
    });

    [Fact]
    public Task SharingInvitationActorRollsBackFailedAnswer() => WithFreshDatabaseAsync(async connection =>
    {
        var probe = new SpaceSharingActivationProbe();
        var fault = new FailNextInvitationAnswerWrite();
        await using var cluster = SpaceSharingCluster(connection, probe, fault);
        await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await using var app = await Host(connection, bindingCluster: cluster.Client);
        using var owner = await Login(app, "owner");
        using var guest = await Login(app, "guest");
        var manager = await Overview(owner);
        var recipient = await Overview(guest);
        var space = await Enable(owner, manager);
        Assert.Equal(NoContent, await Send(owner, Spaces(space.SpaceId) + "/invite", Target(manager.AccountId, space, recipient.AccountId)));
        var pending = Assert.Single((await Overview(guest)).Received);
        var actor = await Actor(app, guest);
        var store = new EfOrganizationSharing(Factory(app), TimeProvider.System);
        var accept = new { recipient.AccountId, operationId = Guid.NewGuid() };
        await using var db = Factory(app).CreateDbContext();
        var binding = space.BindingId!.Value;
        fault.Arm();
        Assert.Equal(ServiceUnavailable, await Send(guest, Invite(pending.Id) + "/accept", accept));
        Assert.Equal(1, fault.Failures);
        var activation = Assert.Single(probe.Activations(pending.Id, nameof(ISharingInvitationGrain.AnswerAsync)));
        await AssertInvitationState(db, pending.Id, binding, accepted: false, closed: false);
        Assert.Equal(pending, Assert.Single((await Overview(guest)).Received));
        Assert.Null(await store.ResolveAsync(actor, space.SpaceId));
        await AssertNoInvitationChange(db, space, pending.Id, recipient.AccountId, accept.operationId, "accept");

        Assert.Equal(NoContent, await Send(guest, Invite(pending.Id) + "/accept", accept));
        var answers = probe.Activations(pending.Id, nameof(ISharingInvitationGrain.AnswerAsync));
        Assert.Equal(2, answers.Length);
        Assert.All(answers, id => Assert.Equal(activation, id));
        await AssertInvitationState(db, pending.Id, binding, accepted: true, closed: false);
        var assignment = Assert.IsType<SpaceAssignment>(await store.ResolveAsync(actor, space.SpaceId));
        Assert.Equal((binding, pending.Id), (assignment.BindingId, assignment.AssignmentId));
        await AssertInvitationChange(db, space, pending.Id, recipient.AccountId, accept.operationId, "accept", false);
        var revoke = new { manager.AccountId, operationId = Guid.NewGuid() };
        Assert.Equal(NoContent, await Send(owner, Invite(pending.Id) + "/revoke", revoke));
        Assert.Equal(activation, Assert.Single(probe.Activations(pending.Id, nameof(ISharingInvitationGrain.RevokeAsync))));
        await AssertInvitationState(db, pending.Id, binding, accepted: true, closed: true);
        Assert.Null(await store.ResolveAsync(actor, space.SpaceId));
        await AssertInvitationChange(db, space, pending.Id, manager.AccountId, revoke.operationId, "revoke", false);
    });

    [Fact]
    public Task SharingInvitationActorReconcilesCommittedAnswerAfterLostReply() => WithFreshDatabaseAsync(async connection =>
    {
        var probe = new SpaceSharingActivationProbe();
        var operationId = Guid.NewGuid();
        var fault = new LoseSpaceBindingCommitReply(operationId);
        await using var cluster = SpaceSharingCluster(connection, probe, fault);
        await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await using var app = await Host(connection, bindingCluster: cluster.Client);
        using var owner = await Login(app, "owner");
        using var guest = await Login(app, "guest");
        var manager = await Overview(owner);
        var recipient = await Overview(guest);
        var space = await Enable(owner, manager);
        Assert.Equal(NoContent, await Send(owner, Spaces(space.SpaceId) + "/invite", Target(manager.AccountId, space, recipient.AccountId)));
        var pending = Assert.Single((await Overview(guest)).Received);
        var actor = await Actor(app, guest);
        var store = new EfOrganizationSharing(Factory(app), TimeProvider.System);
        var accept = new { recipient.AccountId, operationId };
        await using var db = Factory(app).CreateDbContext();
        var binding = space.BindingId!.Value;

        Assert.Equal(ServiceUnavailable, await Send(guest, Invite(pending.Id) + "/accept", accept));
        Assert.Equal(1, fault.LostReplies);
        var activation = Assert.Single(probe.Activations(pending.Id, nameof(ISharingInvitationGrain.AnswerAsync)));
        await AssertInvitationState(db, pending.Id, binding, accepted: true, closed: false);
        var assignment = Assert.IsType<SpaceAssignment>(await store.ResolveAsync(actor, space.SpaceId));
        Assert.Equal((binding, pending.Id), (assignment.BindingId, assignment.AssignmentId));
        Assert.Equal("accepted", Assert.Single((await Overview(guest)).Received).Status);
        await AssertInvitationChange(db, space, pending.Id, recipient.AccountId, operationId, "accept");

        Assert.Equal(NoContent, await Send(guest, Invite(pending.Id) + "/accept", accept));
        Assert.Equal(assignment, await store.ResolveAsync(actor, space.SpaceId));
        await AssertInvitationState(db, pending.Id, binding, accepted: true, closed: false);
        await AssertInvitationChange(db, space, pending.Id, recipient.AccountId, operationId, "accept", true);
        var answers = probe.Activations(pending.Id, nameof(ISharingInvitationGrain.AnswerAsync));
        Assert.Equal(2, answers.Length);
        Assert.All(answers, id => Assert.Equal(activation, id));

        // Replaying the receipt alone does not update stale activation state.
        // A new withdrawal needs the accepted generation and must close it.
        var revoke = new { manager.AccountId, operationId = Guid.NewGuid() };
        Assert.Equal(NoContent, await Send(owner, Invite(pending.Id) + "/revoke", revoke));
        Assert.Equal(activation, Assert.Single(probe.Activations(pending.Id, nameof(ISharingInvitationGrain.RevokeAsync))));
        await AssertInvitationState(db, pending.Id, binding, accepted: true, closed: true);
        Assert.Null(await store.ResolveAsync(actor, space.SpaceId));
        Assert.Empty((await Overview(guest)).Received);
        await AssertInvitationChange(db, space, pending.Id, manager.AccountId, revoke.operationId, "revoke", false);
        Assert.Equal(1, fault.LostReplies);
    });

    private sealed class FailNextInvitationAnswerWrite : SaveChangesInterceptor
    {
        private int armed;
        private int failures;
        public int Failures => Volatile.Read(ref failures);

        public void Arm() => Assert.Equal(0, Interlocked.Exchange(ref armed, 1));

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries().Any(entry =>
                entry.Metadata.GetTableName() == "OrganizationSpaceInvitations" && entry.State == EntityState.Modified &&
                entry.Property("AcceptedAt").IsModified) && Interlocked.Exchange(ref armed, 0) == 1)
            {
                Interlocked.Increment(ref failures);
                throw new DbUpdateException("Synthetic invitation answer write failure.");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed record InvitationState(Guid BindingId, bool Accepted, bool Closed);

    private static async Task AssertInvitationState(KoratDbContext db, Guid invitationId, Guid bindingId,
        bool accepted, bool closed) => Assert.Equal(new InvitationState(bindingId, accepted, closed),
        await db.Database.SqlQuery<InvitationState>($"""
            SELECT "BindingId", "AcceptedAt" IS NOT NULL AS "Accepted", "ClosedAt" IS NOT NULL AS "Closed"
            FROM "OrganizationSpaceInvitations" WHERE "Id" = {invitationId}
            """).SingleAsync());

    private static Task<long> InvitationCount(KoratDbContext db, Guid bindingId) =>
        db.Database.SqlQuery<long>($"""
            SELECT count(*) AS "Value" FROM "OrganizationSpaceInvitations" WHERE "BindingId" = {bindingId}
            """).SingleAsync();

    private sealed record InvitationChange(Guid ActorId, string Action, Guid BindingId, Guid? InvitationId);

    private static async Task AssertInvitationChange(KoratDbContext db, SharingSpace space, Guid invitationId,
        Guid accountId, Guid operationId, string action, params bool[] replays)
    {
        Assert.Equal(new InvitationChange(accountId, action, space.BindingId!.Value, invitationId),
            await db.Database.SqlQuery<InvitationChange>($"""
                SELECT "ActorId", "Action", "BindingId", "InvitationId" FROM "OrganizationSharingChanges"
                WHERE "OperationId" = {operationId}
                """).SingleAsync());
        await AssertInvitationAudit(db, space, invitationId, accountId, operationId, action, replays);
    }

    private static async Task AssertNoInvitationChange(KoratDbContext db, SharingSpace space, Guid invitationId,
        Guid accountId, Guid operationId, string action)
    {
        Assert.Equal(0L, await SpaceChangeCount(db, operationId));
        await AssertInvitationAudit(db, space, invitationId, accountId, operationId, action, []);
    }

    private static async Task AssertInvitationAudit(KoratDbContext db, SharingSpace space, Guid invitationId,
        Guid accountId, Guid operationId, string action, bool[] expectedReplays)
    {
        var audit = await db.AuditEvents.AsNoTracking().Where(e => e.Action == AuditActions.OrganizationSharing)
            .OrderBy(e => e.Seq).ToArrayAsync();
        var replays = new List<bool>();
        foreach (var entry in audit)
        {
            using var details = JsonDocument.Parse(entry.DetailsJson!);
            var data = details.RootElement;
            if (data.GetProperty("operationId").GetGuid() != operationId) continue;
            Assert.Equal(("space_binding", space.BindingId!.Value.ToString("N"), space.SpaceId, "user", accountId.ToString("N"), "sso", "success"),
                (entry.TargetType, entry.TargetId, entry.SpaceId, entry.ActorType, entry.ActorId, entry.AuthKind, entry.Outcome));
            Assert.Equal(action, data.GetProperty("action").GetString());
            Assert.Equal(invitationId, data.GetProperty("invitationId").GetGuid());
            replays.Add(data.GetProperty("replay").GetBoolean());
        }
        Assert.Equal(expectedReplays.Order(), replays.Order());
    }
}
