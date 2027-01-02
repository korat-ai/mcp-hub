using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Domain.Organizations;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.AspNetCore.TestHost;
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
    public Task MemberAccessActorSerializesAndRestores() => WithFreshDatabaseAsync(async connection =>
    {
        var probe = new MemberAccessActivationProbe();
        await using var cluster = MemberAccessCluster(connection, probe);
        await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await using var app = await Host(connection, bindingCluster: cluster.Client);
        using var owner = await Login(app, "owner");
        using var employee = await Login(app, "employee");
        var manager = await Overview(owner);
        var space = await Enable(owner, manager);
        var organization = space.OrganizationId!.Value;
        var employeeActor = await Actor(app, employee);
        var member = employeeActor.Identity.User.Value;
        var store = new EfOrganizationSharing(Factory(app), TimeProvider.System);
        await Assign(store, owner, manager.AccountId, space, employee, employeeActor);

        var path = Access(organization, member);
        var version = await ReadAccess(owner, manager.AccountId, organization, member, false);
        var pause = new { manager.AccountId, operationId = Guid.NewGuid(), version };
        await using var db = Factory(app).CreateDbContext();
        var loadsBefore = probe.Loads;
        probe.FailNextLoad();
        Assert.Equal(ServiceUnavailable, await Send(owner, path + "/pause", pause));
        Assert.Equal(loadsBefore + 1, probe.Loads);
        await AssertMemberAccessChanges(db, organization, member);
        Assert.Equal(version, await ReadAccess(owner, manager.AccountId, organization, member, false));

        var callsBefore = probe.Activations(organization, member).Length;
        Assert.All(await Task.WhenAll(Send(owner, path + "/pause", pause), Send(owner, path + "/pause", pause)),
            status => Assert.Equal(NoContent, status));
        var calls = probe.Activations(organization, member).Skip(callsBefore).ToArray();
        Assert.Equal(2, calls.Length);
        var activation = Assert.Single(calls.Distinct());
        Assert.Equal(loadsBefore + 2, probe.Loads);
        await AssertMemberAccessChanges(db, organization, member, (pause.operationId, "pause"));

        var paused = await ReadAccess(owner, manager.AccountId, organization, member, true);
        var grain = cluster.Client.GetGrain<IMemberAccessGrain>(organization, member.ToString("N"));
        await grain.AsReference<IGrainManagementExtension>().DeactivateOnIdle();
        var resume = new { manager.AccountId, operationId = Guid.NewGuid(), version = paused };
        Assert.Equal(NoContent, await Send(owner, path + "/resume", resume));
        var restored = probe.Activations(organization, member)[^1];
        Assert.NotEqual(activation, restored);
        Assert.Equal(loadsBefore + 3, probe.Loads);

        var current = await ReadAccess(owner, manager.AccountId, organization, member, false);
        Assert.NotEqual(version, current);
        Assert.Equal(NoContent, await Send(owner, path + "/pause", pause));
        Assert.Equal(current, await ReadAccess(owner, manager.AccountId, organization, member, false));
        await AssertMemberAccessChanges(db, organization, member, (pause.operationId, "pause"), (resume.operationId, "resume"));

        // Replaying a historical receipt cannot rewind the cached member generation.
        var next = pause with { operationId = Guid.NewGuid(), version = current };
        Assert.Equal(NoContent, await Send(owner, path + "/pause", next));
        await ReadAccess(owner, manager.AccountId, organization, member, true);
        Assert.Equal(loadsBefore + 3, probe.Loads);
        var restoredCalls = probe.Activations(organization, member).Skip(callsBefore + 2).ToArray();
        Assert.Equal(3, restoredCalls.Length);
        Assert.All(restoredCalls, id => Assert.Equal(restored, id));
        await AssertMemberAccessChanges(db, organization, member, (pause.operationId, "pause"),
            (resume.operationId, "resume"), (next.operationId, "pause"));
    });

    [Fact]
    public Task MemberAccessActorRollsBackFailedWrites() => WithFreshDatabaseAsync(async connection =>
    {
        var probe = new MemberAccessActivationProbe();
        var fault = new FailNextMemberAccessWrite();
        await using var cluster = MemberAccessCluster(connection, probe, fault);
        await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await using var app = await Host(connection, bindingCluster: cluster.Client);
        using var owner = await Login(app, "owner");
        using var employee = await Login(app, "employee");
        var manager = await Overview(owner);
        var space = await Enable(owner, manager);
        var organization = space.OrganizationId!.Value;
        var employeeActor = await Actor(app, employee);
        var member = employeeActor.Identity.User.Value;
        var factory = Factory(app);
        var store = new EfOrganizationSharing(factory, TimeProvider.System);
        var original = await Assign(store, owner, manager.AccountId, space, employee, employeeActor);

        var path = Access(organization, member);
        var version = await ReadAccess(owner, manager.AccountId, organization, member, false);
        var pause = new { manager.AccountId, operationId = Guid.NewGuid(), version };
        var verifier = new AuditVerifier(factory);
        var before = await verifier.VerifyAsync();
        Assert.True(before.Ok);
        await using var db = factory.CreateDbContext();
        fault.Arm();
        Assert.Equal(ServiceUnavailable, await Send(owner, path + "/pause", pause));
        Assert.Equal(1, fault.Failures);
        Assert.Equal(before, await verifier.VerifyAsync());
        await AssertMemberAccessChanges(db, organization, member);
        Assert.Equal(version, await ReadAccess(owner, manager.AccountId, organization, member, false));
        Assert.Equal(original, await store.ResolveAsync(employeeActor, space.SpaceId));

        Assert.Equal(NoContent, await Send(owner, path + "/pause", pause));
        Assert.Null(await store.ResolveAsync(employeeActor, space.SpaceId));
        var paused = await ReadAccess(owner, manager.AccountId, organization, member, true);
        var resume = new { manager.AccountId, operationId = Guid.NewGuid(), version = paused };
        var afterPause = await verifier.VerifyAsync();
        Assert.True(afterPause.Ok);
        Assert.Equal(before.CheckedCount + 1, afterPause.CheckedCount);

        // This fails inside the real database write of the staged audit event.
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "AuditEvents" ADD CONSTRAINT reject_member_actor_audit
            CHECK ("Action" <> 'organization.member_access') NOT VALID
            """);
        try
        {
            Assert.Equal(ServiceUnavailable, await Send(owner, path + "/resume", resume));
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "AuditEvents" DROP CONSTRAINT reject_member_actor_audit""");
        }
        Assert.Equal(afterPause, await verifier.VerifyAsync());
        await AssertMemberAccessChanges(db, organization, member, (pause.operationId, "pause"));
        Assert.Equal(paused, await ReadAccess(owner, manager.AccountId, organization, member, true));

        Assert.Equal(NoContent, await Send(owner, path + "/resume", resume));
        await ReadAccess(owner, manager.AccountId, organization, member, false);
        await AssertMemberAccessChanges(db, organization, member, (pause.operationId, "pause"), (resume.operationId, "resume"));
        var after = await verifier.VerifyAsync();
        Assert.True(after.Ok);
        Assert.Equal(before.CheckedCount + 2, after.CheckedCount);
        var calls = probe.Activations(organization, member);
        Assert.Equal(4, calls.Length);
        Assert.Single(calls.Distinct());
    });

    [Fact]
    public Task MemberAccessActorKeepsOriginalAuditAfterLostReply() => WithFreshDatabaseAsync(async connection =>
    {
        var probe = new MemberAccessActivationProbe();
        var operationId = Guid.NewGuid();
        var lost = new LoseSpaceBindingCommitReply(operationId, "DirectoryReceipts");
        await using var cluster = MemberAccessCluster(connection, probe, lost);
        await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await using var app = await Host(connection, bindingCluster: cluster.Client);
        using var owner = await Login(app, "owner");
        using var employee = await Login(app, "employee");
        var manager = await Overview(owner);
        var space = await Enable(owner, manager);
        var org = space.OrganizationId!.Value;
        var actor = await Actor(app, employee);
        var member = actor.Identity.User.Value;
        var factory = Factory(app);
        var store = new EfOrganizationSharing(factory, TimeProvider.System);
        await Assign(store, owner, manager.AccountId, space, employee, actor);
        var version = await ReadAccess(owner, manager.AccountId, org, member, false);
        var pause = new { manager.AccountId, operationId, version };
        var path = Access(org, member);
        // Give the first request a distinct server-assigned identity. The
        // ordinary retry below has neither this trace nor this client address.
        using var first = new HttpClient(app.GetTestServer().CreateHandler(ctx =>
        {
            ctx.TraceIdentifier = "member-pause-first";
            ctx.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("192.0.2.28");
        })) { BaseAddress = owner.BaseAddress };
        foreach (var header in owner.DefaultRequestHeaders)
            first.DefaultRequestHeaders.Add(header.Key, header.Value);

        Assert.Equal(ServiceUnavailable, await Send(first, path + "/pause", pause));
        Assert.Equal(1, lost.LostReplies);
        Assert.Null(await store.ResolveAsync(actor, space.SpaceId));
        var current = await ReadAccess(owner, manager.AccountId, org, member, true);
        var loads = probe.Loads;
        Assert.Equal(NoContent, await Send(owner, path + "/pause", pause));
        Assert.Equal(loads + 1, probe.Loads);
        await using var db = factory.CreateDbContext();
        await AssertMemberAccessChanges(db, org, member, (operationId, "pause"));
        var audit = await db.AuditEvents.AsNoTracking().SingleAsync(e => e.Action == AuditActions.OrganizationMemberAccess);
        Assert.Equal("member-pause-first", audit.TraceId);
        Assert.Equal("192.0.2.28", audit.SourceIp);
        Assert.Equal(manager.AccountId.ToString("N"), audit.ActorId);
        Assert.True((await new AuditVerifier(factory).VerifyAsync()).Ok);

        Assert.Equal(NoContent, await Send(owner, path + "/resume",
            new { manager.AccountId, operationId = Guid.NewGuid(), version = current }));
        await ReadAccess(owner, manager.AccountId, org, member, false);
        Assert.Null(await store.ResolveAsync(actor, space.SpaceId));
        Assert.Single(probe.Activations(org, member).Distinct());
    });

    [Fact]
    public Task MemberAccessActorChecksCurrentAuthority() => WithFreshDatabaseAsync(async connection =>
    {
        var probe = new MemberAccessActivationProbe();
        await using var cluster = MemberAccessCluster(connection, probe);
        await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await using var app = await Host(connection, bindingCluster: cluster.Client);
        using var owner = await Login(app, "owner");
        using var employee = await Login(app, "employee");
        using var successor = await Login(app, "successor");
        var manager = await Overview(owner);
        var space = await Enable(owner, manager);
        var organization = space.OrganizationId!.Value;
        var employeeActor = await Actor(app, employee);
        var member = employeeActor.Identity.User.Value;
        var factory = Factory(app);
        var store = new EfOrganizationSharing(factory, TimeProvider.System);
        var assignment = await Assign(store, owner, manager.AccountId, space, employee, employeeActor);
        var next = await Assign(store, owner, manager.AccountId, space, successor, await Actor(app, successor));

        var path = Access(organization, member);
        var version = await ReadAccess(owner, manager.AccountId, organization, member, false);
        var pause = new { manager.AccountId, operationId = Guid.NewGuid(), version };
        Assert.Equal(NoContent, await Send(owner, path + "/pause", pause));

        // A directory writer can advance membership independently of an active grain.
        // The next HTTP decision must reconcile its cached generation with storage.
        var directory = new EfOrganizationDirectory(factory, TimeProvider.System);
        var admin = (await directory.SignInAsync(new(organization), (await Actor(app, owner)).Identity))!;
        await using var db = factory.CreateDbContext();
        var pausedGeneration = await db.Database.SqlQuery<long>($"""
            SELECT "PolicyRevision" AS "Value" FROM "DirectoryReceipts"
            WHERE "OrganizationId" = {organization} AND "OperationId" = {pause.operationId}
            """).SingleAsync();
        await directory.ApplyAsync(Guid.NewGuid(),
            new SetLocalSuspension(admin, assignment.Member.User, pausedGeneration, false));
        var loads = probe.Loads;
        var refreshed = await ReadAccess(owner, manager.AccountId, organization, member, false);
        var newPause = pause with { operationId = Guid.NewGuid(), version = refreshed };
        Assert.Equal(NoContent, await Send(owner, path + "/pause", newPause));
        Assert.Equal(loads + 1, probe.Loads);

        // Replay must still be authorized by the administrator's current term.
        await directory.ApplyAsync(Guid.NewGuid(), new SetAdministrator(admin, next.Member.User, next.Member.Generation, true));
        await directory.ApplyAsync(Guid.NewGuid(), new SetAdministrator(next.Member, admin.User, admin.Generation, false));
        Assert.Equal(NotFound, await Send(owner, path + "/pause", newPause));

        var nextAccount = next.Member.User.Value;
        var paused = await ReadAccess(successor, nextAccount, organization, member, true);
        Assert.Equal(NoContent, await Send(successor, path + "/resume",
            new { accountId = nextAccount, operationId = Guid.NewGuid(), version = paused }));
        await ReadAccess(successor, nextAccount, organization, member, false);
        var calls = probe.Activations(organization, member);
        Assert.Equal(4, calls.Length);
        Assert.Single(calls.Distinct());
        Assert.Equal(3, await db.AuditEvents.CountAsync(e => e.Action == AuditActions.OrganizationMemberAccess));
    });

    private static InProcessTestCluster MemberAccessCluster(string connection, MemberAccessActivationProbe probe,
        IInterceptor? fault = null)
    {
        var builder = new InProcessTestClusterBuilder(1);
        builder.Options.ConfigureFileLogging = false;
        builder.ConfigureHost(host => host.Services.AddSerializer(serializers =>
            serializers.AddJsonSerializer(isSupported: t => t.Namespace?.StartsWith("Korat") == true)));
        builder.ConfigureSilo((_, silo) => silo.ConfigureServices(services =>
        {
            services.AddSingleton<IIncomingGrainCallFilter>(probe);
            services.AddDbContextFactory<KoratDbContext>(options =>
            {
                options.UseNpgsql(connection).AddInterceptors(probe);
                if (fault != null) options.AddInterceptors(fault);
            });
            services.AddSingleton(TimeProvider.System);
            services.AddHttpContextAccessor();
            services.AddSingleton<IAuditLog, AuditLogger>();
            services.AddScoped<EfOrganizationSharing>();
            services.AddMemberAccessCommands();
        }));
        return builder.Build();
    }

    private sealed class MemberAccessActivationProbe : DbCommandInterceptor, IIncomingGrainCallFilter
    {
        private readonly ConcurrentQueue<(Guid Organization, string? Member, ActivationId Activation)> calls = new();
        private int loads;
        private int failLoad;
        public int Loads => Volatile.Read(ref loads);

        public void FailNextLoad() => Assert.Equal(0, Interlocked.Exchange(ref failLoad, 1));

        public ActivationId[] Activations(Guid organization, Guid member) => calls
            .Where(call => call.Organization == organization && call.Member == member.ToString("N"))
            .Select(call => call.Activation).ToArray();

        public Task Invoke(IIncomingGrainCallContext context)
        {
            if (context.Grain is IMemberAccessGrain grain && context.InterfaceMethod?.Name == nameof(IMemberAccessGrain.SetPauseAsync))
                calls.Enqueue((grain.GetPrimaryKey(out var member), member, context.TargetContext.ActivationId));
            return context.Invoke();
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.Transaction is null && command.CommandText.Contains("\"OrganizationMembers\"", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref loads);
                if (Interlocked.Exchange(ref failLoad, 0) == 1)
                    throw new TimeoutException("Synthetic member load failure.");
            }
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class FailNextMemberAccessWrite : SaveChangesInterceptor
    {
        private int armed;
        private int failures;
        public int Failures => Volatile.Read(ref failures);

        public void Arm() => Assert.Equal(0, Interlocked.Exchange(ref armed, 1));

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries().Any(e =>
                    e.Metadata.GetTableName() == "OrganizationMembers" && e.State == EntityState.Modified) &&
                Interlocked.Exchange(ref armed, 0) == 1)
            {
                Interlocked.Increment(ref failures);
                throw new DbUpdateException("Synthetic member write failure.");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private static async Task AssertMemberAccessChanges(KoratDbContext db, Guid organization, Guid member,
        params (Guid OperationId, string Action)[] expected)
    {
        var receipts = await db.Database.SqlQuery<Guid>($"""
            SELECT "OperationId" AS "Value" FROM "DirectoryReceipts"
            WHERE "OrganizationId" = {organization} AND "Action" = 'SetLocalSuspension' AND "TargetUserId" = {member}
            ORDER BY "PolicyRevision"
            """).ToArrayAsync();
        Assert.Equal(expected.Select(e => e.OperationId), receipts);
        var audit = await db.AuditEvents.AsNoTracking().Where(e => e.Action == AuditActions.OrganizationMemberAccess)
            .OrderBy(e => e.Seq).ToArrayAsync();
        Assert.Equal(expected.Length, audit.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.False(string.IsNullOrWhiteSpace(audit[i].TraceId));
            Assert.Equal(organization.ToString("N"), audit[i].TargetId);
            using var details = JsonDocument.Parse(audit[i].DetailsJson!);
            var data = details.RootElement;
            Assert.Equal(member, data.GetProperty("memberId").GetGuid());
            Assert.Equal(expected[i].OperationId, data.GetProperty("operationId").GetGuid());
            Assert.Equal(expected[i].Action, data.GetProperty("action").GetString());
        }
    }
}
