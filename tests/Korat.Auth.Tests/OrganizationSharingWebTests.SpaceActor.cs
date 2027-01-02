using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using Korat.Cloud.Security.Audit;
using Korat.Domain.Organizations;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Core.Internal;
using Orleans.Runtime;
using Orleans.Serialization;
using Orleans.TestingHost;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationSharingWebTests
{
    [Fact]
    public Task SpaceSharingActorSerializesOwnerCommandsAndRestoresBinding() => WithFreshDatabaseAsync(async connection =>
    {
        var probe = new SpaceSharingActivationProbe();
        await using var cluster = SpaceSharingCluster(connection, probe);
        await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await using var app = await Host(connection, bindingCluster: cluster.Client);
        using var owner = await Login(app, "first-owner");
        using var otherOwner = await Login(app, "second-owner");
        var first = await Overview(owner);
        var second = await Overview(otherOwner);
        var spaceId = Assert.Single(first.OwnedSpaces).SpaceId;
        var otherSpaceId = Assert.Single(second.OwnedSpaces).SpaceId;
        var path = Spaces(spaceId);
        var otherPath = Spaces(otherSpaceId);
        var enable = new { first.AccountId, operationId = Guid.NewGuid(), organizationName = "Support" };
        var otherEnable = new { second.AccountId, operationId = Guid.NewGuid(), organizationName = "Support" };
        Assert.All(await Task.WhenAll(
            Send(owner, path + "/enable", enable), Send(owner, path + "/enable", enable),
            Send(otherOwner, otherPath + "/enable", otherEnable), Send(otherOwner, otherPath + "/enable", otherEnable)),
            status => Assert.Equal(NoContent, status));
        var originalActivation = Assert.Single(probe.Activations(spaceId, nameof(ISpaceSharingGrain.EnableAsync)).Distinct());
        var otherActivation = Assert.Single(probe.Activations(otherSpaceId, nameof(ISpaceSharingGrain.EnableAsync)).Distinct());
        Assert.Equal(2, probe.Activations(spaceId, nameof(ISpaceSharingGrain.EnableAsync)).Length);
        Assert.Equal(2, probe.Activations(otherSpaceId, nameof(ISpaceSharingGrain.EnableAsync)).Length);
        Assert.NotEqual(originalActivation, otherActivation);

        var original = Assert.Single((await Overview(owner)).OwnedSpaces);
        var independent = Assert.Single((await Overview(otherOwner)).OwnedSpaces);
        Assert.NotNull(original.BindingId);
        Assert.NotNull(original.OrganizationId);
        Assert.NotNull(independent.BindingId);
        Assert.NotNull(independent.OrganizationId);
        Assert.NotEqual(original.BindingId, independent.BindingId);
        Assert.NotEqual(original.OrganizationId, independent.OrganizationId);
        Assert.Equal(original.OrganizationId, Assert.Single((await Overview(owner)).Organizations).Id);
        Assert.Equal(independent.OrganizationId, Assert.Single((await Overview(otherOwner)).Organizations).Id);
        Assert.Equal(Conflict, await Send(owner, path + "/enable", enable with { organizationName = "Different" }));
        Assert.Equal(Conflict, await Send(owner, path + "/enable", enable with { operationId = Guid.NewGuid() }));

        await using var db = Factory(app).CreateDbContext();
        Assert.Equal(2L, await SpaceOrganizationCount(db));
        Assert.Equal(1L, await SpaceBindingCount(db, spaceId));
        Assert.Equal(1L, await SpaceBindingCount(db, otherSpaceId));
        Assert.Equal(original.BindingId!.Value, await SpaceChangeBinding(db, enable.operationId, "enable"));
        Assert.Equal(independent.BindingId!.Value, await SpaceChangeBinding(db, otherEnable.operationId, "enable"));

        var grain = cluster.Client.GetGrain<ISpaceSharingGrain>(spaceId);
        await grain.AsReference<IGrainManagementExtension>().DeactivateOnIdle();
        Assert.Equal(original, Assert.Single((await Overview(owner)).OwnedSpaces));
        // A real disable must use the binding restored into a new activation.
        var disable = new { first.AccountId, operationId = Guid.NewGuid(), original.OrganizationId, original.BindingId };
        Assert.Equal(NoContent, await Send(owner, path + "/disable", disable));
        var restoredActivation = Assert.Single(probe.Activations(spaceId, nameof(ISpaceSharingGrain.DisableAsync)));
        Assert.NotEqual(originalActivation, restoredActivation);
        Assert.Null(Assert.Single((await Overview(owner)).OwnedSpaces).BindingId);
        Assert.Equal(original.BindingId!.Value, await SpaceChangeBinding(db, disable.operationId, "disable"));
        Assert.Empty(await LiveSpaceBindings(db, spaceId));
        Assert.Equal(NoContent, await Send(owner, path + "/enable", enable));
        Assert.Null(Assert.Single((await Overview(owner)).OwnedSpaces).BindingId);
        Assert.Equal(1L, await SpaceBindingCount(db, spaceId));
        Assert.Equal(independent, Assert.Single((await Overview(otherOwner)).OwnedSpaces));

        var reattach = new { first.AccountId, operationId = Guid.NewGuid(), original.OrganizationId };
        Assert.Equal(NotFound, await Send(owner, path + "/enable", reattach with { OrganizationId = independent.OrganizationId }));
        Assert.Equal(NoContent, await Send(owner, path + "/enable", reattach));
        var attached = Assert.Single((await Overview(owner)).OwnedSpaces);
        Assert.Equal(original.OrganizationId, attached.OrganizationId);
        Assert.NotNull(attached.BindingId);
        Assert.NotEqual(original.BindingId, attached.BindingId);
        Assert.Equal(original.OrganizationId, Assert.Single((await Overview(owner)).Organizations).Id);
        Assert.Equal(NoContent, await Send(owner, path + "/disable", disable));
        Assert.Equal(attached, Assert.Single((await Overview(owner)).OwnedSpaces));
        Assert.Equal(2L, await SpaceOrganizationCount(db));
        Assert.Equal(2L, await SpaceBindingCount(db, spaceId));
        Assert.Equal(attached.BindingId!.Value, Assert.Single(await LiveSpaceBindings(db, spaceId)));
        Assert.Equal(attached.BindingId!.Value, await SpaceChangeBinding(db, reattach.operationId, "enable"));
        Assert.Equal(independent, Assert.Single((await Overview(otherOwner)).OwnedSpaces));
    });

    [Fact]
    public Task SpaceSharingActorReadsCurrentOwnerAndInvitations() => WithFreshDatabaseAsync(async connection =>
    {
        var probe = new SpaceSharingActivationProbe();
        await using var cluster = SpaceSharingCluster(connection, probe);
        await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await using var app = await Host(connection, bindingCluster: cluster.Client);
        using var owner = await Login(app, "owner");
        using var guest = await Login(app, "guest");
        var manager = await Overview(owner);
        var colleague = await Overview(guest);
        var space = await Enable(owner, manager);
        var path = Spaces(space.SpaceId);
        var activation = Assert.Single(probe.Activations(space.SpaceId, nameof(ISpaceSharingGrain.EnableAsync)).Distinct());
        var disable = new { manager.AccountId, operationId = Guid.NewGuid(), space.OrganizationId, space.BindingId };

        Assert.Equal(NoContent, await Send(owner, path + "/invite", Target(manager.AccountId, space, colleague.AccountId)));
        var invitation = Assert.Single((await Overview(guest)).Received);
        Assert.Equal(Conflict, await Send(owner, path + "/disable", disable));
        Assert.Equal(NoContent, await Send(guest, Invite(invitation.Id) + "/accept", Command(colleague.AccountId)));
        Assert.Equal(Conflict, await Send(owner, path + "/disable", disable));
        Assert.Equal(NotFound, await Send(guest, path + "/disable", disable with { AccountId = colleague.AccountId }));
        Assert.Equal(NoContent, await Send(owner, Invite(invitation.Id) + "/revoke", Command(manager.AccountId)));
        Assert.Empty((await Overview(guest)).Received);

        // Directory decisions are made outside the actor. Transfer authority
        // while it stays active, then restore it and retire the old binding.
        var organization = new OrganizationId(space.OrganizationId!.Value);
        var directory = new EfOrganizationDirectory(Factory(app), TimeProvider.System);
        var ownerIdentity = (await Actor(app, owner)).Identity;
        var guestIdentity = (await Actor(app, guest)).Identity;
        var admin = (await directory.SignInAsync(organization, ownerIdentity))!;
        await directory.ApplyAsync(Guid.NewGuid(), new TransferLocalAdministration(admin, guestIdentity));
        Assert.Equal(NotFound, await Send(owner, path + "/disable", disable));
        var nextAdmin = (await directory.SignInAsync(organization, guestIdentity))!;
        await directory.ApplyAsync(Guid.NewGuid(), new TransferLocalAdministration(nextAdmin, ownerIdentity));
        Assert.True(Assert.Single((await Overview(owner)).OwnedSpaces).NeedsReset);
        Assert.Equal(NoContent, await Send(owner, path + "/disable", disable));
        Assert.Null(Assert.Single((await Overview(owner)).OwnedSpaces).BindingId);
        var calls = probe.Activations(space.SpaceId, nameof(ISpaceSharingGrain.DisableAsync));
        Assert.Equal(5, calls.Length);
        Assert.All(calls, id => Assert.Equal(activation, id));
        await using var db = Factory(app).CreateDbContext();
        Assert.Equal(space.BindingId!.Value, await SpaceChangeBinding(db, disable.operationId, "disable"));
    });

    [Fact]
    public Task SpaceSharingActorRollsBackFailedBindingWrites() => WithFreshDatabaseAsync(async connection =>
    {
        var probe = new SpaceSharingActivationProbe();
        var fault = new FailNextSpaceBindingWrite();
        await using var cluster = SpaceSharingCluster(connection, probe, fault);
        await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await using var app = await Host(connection, bindingCluster: cluster.Client);
        using var owner = await Login(app, "owner");
        var account = await Overview(owner);
        var spaceId = Assert.Single(account.OwnedSpaces).SpaceId;
        var path = Spaces(spaceId);
        var enable = new { account.AccountId, operationId = Guid.NewGuid(), organizationName = "Support" };
        await using var db = Factory(app).CreateDbContext();
        var auditBefore = await SharingAuditCount(db);
        fault.Arm();
        Assert.Equal(ServiceUnavailable, await Send(owner, path + "/enable", enable));
        Assert.Equal(1, fault.Failures);
        Assert.Empty((await Overview(owner)).Organizations);
        Assert.Null(Assert.Single((await Overview(owner)).OwnedSpaces).BindingId);
        Assert.Equal(0L, await SpaceBindingCount(db, spaceId));
        Assert.Equal(0L, await SpaceOrganizationCount(db));
        Assert.Equal(auditBefore, await SharingAuditCount(db));
        Assert.Equal(0L, await SpaceChangeCount(db, enable.operationId));

        Assert.Equal(NoContent, await Send(owner, path + "/enable", enable));
        var enabled = Assert.Single((await Overview(owner)).OwnedSpaces);
        Assert.NotNull(enabled.BindingId);
        Assert.Equal(enabled.OrganizationId, Assert.Single((await Overview(owner)).Organizations).Id);
        Assert.Equal(1L, await SpaceBindingCount(db, spaceId));
        Assert.Equal(1L, await SpaceOrganizationCount(db));
        Assert.Equal(1L, await SpaceChangeCount(db, enable.operationId));
        Assert.Equal(enabled.BindingId!.Value, await SpaceChangeBinding(db, enable.operationId, "enable"));
        Assert.Equal(Conflict, await Send(owner, path + "/enable", enable with { organizationName = "Different" }));
        Assert.Equal(auditBefore + 1, await SharingAuditCount(db));

        // The second fault hits an update to an existing binding in the same
        // activation. A failed retirement must not change the in-memory state.
        var disable = new { account.AccountId, operationId = Guid.NewGuid(), enabled.OrganizationId, enabled.BindingId };
        fault.Arm();
        Assert.Equal(ServiceUnavailable, await Send(owner, path + "/disable", disable));
        Assert.Equal(2, fault.Failures);
        Assert.Equal(enabled, Assert.Single((await Overview(owner)).OwnedSpaces));
        Assert.Equal(enabled.BindingId!.Value, Assert.Single(await LiveSpaceBindings(db, spaceId)));
        Assert.Equal(0L, await SpaceChangeCount(db, disable.operationId));
        Assert.Equal(auditBefore + 1, await SharingAuditCount(db));

        Assert.Equal(NoContent, await Send(owner, path + "/disable", disable));
        Assert.Null(Assert.Single((await Overview(owner)).OwnedSpaces).BindingId);
        Assert.Equal(1L, await SpaceBindingCount(db, spaceId));
        Assert.Empty(await LiveSpaceBindings(db, spaceId));
        Assert.Equal(1L, await SpaceChangeCount(db, disable.operationId));
        Assert.Equal(enabled.BindingId!.Value, await SpaceChangeBinding(db, disable.operationId, "disable"));
        Assert.Equal(auditBefore + 2, await SharingAuditCount(db));
        Assert.Equal(Conflict, await Send(owner, path + "/disable", disable with { BindingId = Guid.NewGuid() }));
        var enableCalls = probe.Activations(spaceId, nameof(ISpaceSharingGrain.EnableAsync));
        var disableCalls = probe.Activations(spaceId, nameof(ISpaceSharingGrain.DisableAsync));
        Assert.Equal(3, enableCalls.Length);
        Assert.Equal(3, disableCalls.Length);
        Assert.Single(enableCalls.Concat(disableCalls).Distinct());
    });

    [Fact]
    public Task SpaceSharingActorReconcilesCommittedBindingAfterLostReply() => WithFreshDatabaseAsync(async connection =>
    {
        var probe = new SpaceSharingActivationProbe();
        var operationId = Guid.NewGuid();
        var fault = new LoseSpaceBindingCommitReply(operationId);
        await using var cluster = SpaceSharingCluster(connection, probe, fault);
        await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await using var app = await Host(connection, bindingCluster: cluster.Client);
        using var owner = await Login(app, "owner");
        var account = await Overview(owner);
        var spaceId = Assert.Single(account.OwnedSpaces).SpaceId;
        var path = Spaces(spaceId);
        var enable = new { account.AccountId, operationId, organizationName = "Support" };
        await using var db = Factory(app).CreateDbContext();
        var auditBefore = await SharingAuditCount(db);

        Assert.Equal(ServiceUnavailable, await Send(owner, path + "/enable", enable));
        Assert.Equal(1, fault.LostReplies);
        var activation = Assert.Single(probe.Activations(spaceId, nameof(ISpaceSharingGrain.EnableAsync)));
        var committed = Assert.Single((await Overview(owner)).OwnedSpaces);
        var binding = Assert.Single(await LiveSpaceBindings(db, spaceId));
        Assert.NotNull(committed.OrganizationId);
        Assert.Equal(binding, committed.BindingId);
        Assert.Equal(1L, await SpaceOrganizationCount(db));
        Assert.Equal(1L, await SpaceBindingCount(db, spaceId));
        Assert.Equal(1L, await SpaceChangeCount(db, operationId));
        Assert.Equal(binding, await SpaceChangeBinding(db, operationId, "enable"));
        Assert.Equal(auditBefore, await SharingAuditCount(db));

        Assert.Equal(NoContent, await Send(owner, path + "/enable", enable));
        Assert.Equal(committed, Assert.Single((await Overview(owner)).OwnedSpaces));
        Assert.Equal(1L, await SpaceOrganizationCount(db));
        Assert.Equal(1L, await SpaceBindingCount(db, spaceId));
        Assert.Equal(1L, await SpaceChangeCount(db, operationId));
        Assert.Equal(binding, await SpaceChangeBinding(db, operationId, "enable"));
        Assert.Equal(auditBefore + 1, await SharingAuditCount(db));
        var audit = await db.AuditEvents.AsNoTracking().SingleAsync(e =>
            e.Action == AuditActions.OrganizationSharing && e.SpaceId == spaceId);
        Assert.Equal(binding.ToString("N"), audit.TargetId);
        using (var details = JsonDocument.Parse(audit.DetailsJson!))
        {
            Assert.Equal(operationId, details.RootElement.GetProperty("operationId").GetGuid());
            Assert.Equal("enable", details.RootElement.GetProperty("action").GetString());
            Assert.True(details.RootElement.GetProperty("replay").GetBoolean());
        }
        var enables = probe.Activations(spaceId, nameof(ISpaceSharingGrain.EnableAsync));
        Assert.Equal(2, enables.Length);
        Assert.All(enables, id => Assert.Equal(activation, id));

        // A replay can succeed even when the cached binding is still detached.
        // A new disable in the same activation must use the committed binding.
        var disable = new { account.AccountId, operationId = Guid.NewGuid(), committed.OrganizationId, BindingId = binding };
        Assert.Equal(NoContent, await Send(owner, path + "/disable", disable));
        Assert.Equal(activation, Assert.Single(probe.Activations(spaceId, nameof(ISpaceSharingGrain.DisableAsync))));
        Assert.Null(Assert.Single((await Overview(owner)).OwnedSpaces).BindingId);
        Assert.Empty(await LiveSpaceBindings(db, spaceId));
        Assert.Equal(1L, await SpaceBindingCount(db, spaceId));
        Assert.Equal(1L, await SpaceChangeCount(db, disable.operationId));
        Assert.Equal(binding, await SpaceChangeBinding(db, disable.operationId, "disable"));
        Assert.Equal(auditBefore + 2, await SharingAuditCount(db));
        Assert.Equal(1, fault.LostReplies);
    });

    [Fact]
    public Task SpaceSharingActorRetriesAnUnavailableFirstLoadWithoutDirectWrite() => WithFreshDatabaseAsync(async connection =>
    {
        var probe = new SpaceSharingActivationProbe();
        var fault = new FailFirstSpaceLoad();
        await using var cluster = SpaceSharingCluster(connection, probe, fault);
        await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await using var app = await Host(connection, bindingCluster: cluster.Client);
        using var owner = await Login(app, "owner");
        var account = await Overview(owner);
        var spaceId = Assert.Single(account.OwnedSpaces).SpaceId;
        var path = Spaces(spaceId) + "/enable";
        var request = new { account.AccountId, operationId = Guid.NewGuid(), organizationName = "Support" };
        await using var db = Factory(app).CreateDbContext();
        Assert.Equal(ServiceUnavailable, await Send(owner, path, request));
        Assert.Equal(1, fault.Attempts);
        Assert.Equal(0L, await SpaceOrganizationCount(db));
        Assert.Equal(0L, await SpaceChangeCount(db, request.operationId));
        Assert.Empty(probe.Activations(spaceId, nameof(ISpaceSharingGrain.EnableAsync)));

        Assert.Equal(NoContent, await Send(owner, path, request));
        Assert.Equal(2, fault.Attempts);
        Assert.Single(probe.Activations(spaceId, nameof(ISpaceSharingGrain.EnableAsync)));
        Assert.Equal(1L, await SpaceOrganizationCount(db));
        Assert.Equal(Assert.Single(await LiveSpaceBindings(db, spaceId)),
            await SpaceChangeBinding(db, request.operationId, "enable"));
    });

    private sealed class FailFirstSpaceLoad : DbCommandInterceptor
    {
        private int attempts;
        public int Attempts => Volatile.Read(ref attempts);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.Transaction is null && command.CommandText.Contains("OrganizationSpaceBindings") &&
                Interlocked.Increment(ref attempts) == 1)
                throw new TimeoutException("Synthetic first load timeout.");
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static InProcessTestCluster SpaceSharingCluster(string connection, SpaceSharingActivationProbe probe,
        IInterceptor? fault = null)
    {
        var builder = new InProcessTestClusterBuilder(1);
        builder.Options.ConfigureFileLogging = false;
        builder.ConfigureHost(host => host.Services.AddSerializer(serializers =>
            serializers.AddJsonSerializer(isSupported: t => t.Namespace?.StartsWith("Korat") == true)));
        builder.ConfigureSilo((_, silo) => silo.ConfigureServices(services => services
            .AddSingleton<IIncomingGrainCallFilter>(probe)
            .AddDbContextFactory<KoratDbContext>(options =>
            {
                options.UseNpgsql(connection);
                if (fault != null) options.AddInterceptors(fault);
            })
            .AddSingleton(TimeProvider.System)
            .AddScoped<EfOrganizationSharing>()));
        return builder.Build();
    }

    private sealed class SpaceSharingActivationProbe : IIncomingGrainCallFilter
    {
        private readonly ConcurrentQueue<(string SpaceId, string Method, ActivationId Activation)> calls = new();
        public bool OmitNewInvitationId { get; init; }

        public ActivationId[] Activations(string spaceId, string method) => calls
            .Where(call => call.SpaceId == spaceId && call.Method == method)
            .Select(call => call.Activation).ToArray();

        public ActivationId[] Activations(Guid invitationId, string method) =>
            Activations(invitationId.ToString("N"), method);

        public async Task Invoke(IIncomingGrainCallContext context)
        {
            if (context.Grain is ISpaceSharingGrain space && context.InterfaceMethod is { } method)
                calls.Enqueue((space.GetPrimaryKeyString(), method.Name, context.TargetContext.ActivationId));
            if (context.Grain is ISharingInvitationGrain invitation && context.InterfaceMethod is { } answer)
                calls.Enqueue((invitation.GetPrimaryKey().ToString("N"), answer.Name, context.TargetContext.ActivationId));
            await context.Invoke();
            if (OmitNewInvitationId && context.InterfaceMethod?.Name == nameof(ISpaceSharingGrain.InviteAsync) &&
                context.Result is SpaceSharingResult { Status: SpaceSharingStatus.Applied } result)
                context.Result = result with { InvitationId = null };
        }
    }

    private sealed class FailNextSpaceBindingWrite : SaveChangesInterceptor
    {
        private int armed;
        private int failures;
        public int Failures => Volatile.Read(ref failures);

        public void Arm() => Assert.Equal(0, Interlocked.Exchange(ref armed, 1));

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries().Any(entry =>
                entry.Metadata.GetTableName() == "OrganizationSpaceBindings" &&
                entry.State is EntityState.Added or EntityState.Modified) &&
                Interlocked.Exchange(ref armed, 0) == 1)
            {
                Interlocked.Increment(ref failures);
                throw new DbUpdateException("Synthetic binding write failure.");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class LoseSpaceBindingCommitReply(Guid operationId, string receiptTable = "OrganizationSharingChanges")
        : DbTransactionInterceptor
    {
        private int lostReplies;
        public int LostReplies => Volatile.Read(ref lostReplies);

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context is { } db && db.ChangeTracker.Entries().Any(entry =>
                entry.Metadata.GetTableName() == receiptTable &&
                entry.Property("OperationId").CurrentValue is Guid committed && committed == operationId) &&
                Interlocked.CompareExchange(ref lostReplies, 1, 0) == 0)
                throw new TimeoutException("Synthetic loss of the commit acknowledgement.");

            return Task.CompletedTask;
        }
    }

    private static Task<long> SpaceBindingCount(KoratDbContext db, string spaceId) =>
        db.Database.SqlQuery<long>($"""
            SELECT count(*) AS "Value" FROM "OrganizationSpaceBindings" WHERE "SpaceId" = {spaceId}
            """).SingleAsync();

    private static Task<Guid[]> LiveSpaceBindings(KoratDbContext db, string spaceId) =>
        db.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM "OrganizationSpaceBindings"
            WHERE "SpaceId" = {spaceId} AND "DetachedAt" IS NULL
            """).ToArrayAsync();

    private static Task<long> SpaceOrganizationCount(KoratDbContext db) =>
        db.Database.SqlQuery<long>($"""
            SELECT count(*) AS "Value" FROM "Organizations" WHERE "DisplayName" IS NOT NULL
            """).SingleAsync();

    private static Task<Guid> SpaceChangeBinding(KoratDbContext db, Guid operationId, string action) =>
        db.Database.SqlQuery<Guid>($"""
            SELECT "BindingId" AS "Value" FROM "OrganizationSharingChanges"
            WHERE "OperationId" = {operationId} AND "Action" = {action}
            """).SingleAsync();

    private static Task<long> SpaceChangeCount(KoratDbContext db, Guid operationId) =>
        db.Database.SqlQuery<long>($"""
            SELECT count(*) AS "Value" FROM "OrganizationSharingChanges" WHERE "OperationId" = {operationId}
            """).SingleAsync();

    private static Task<int> SharingAuditCount(KoratDbContext db) =>
        db.AuditEvents.CountAsync(e => e.Action == AuditActions.OrganizationSharing);
}
