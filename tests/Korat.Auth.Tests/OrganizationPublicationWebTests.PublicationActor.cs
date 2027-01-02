using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Domain.Auth;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orleans;
using Orleans.Core.Internal;
using Orleans.Runtime;
using Orleans.Serialization;
using Orleans.TestingHost;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task PublicationActorSerializesAssignmentsAndRestoresReview() => WithFreshDatabaseAsync(async connection =>
    {
        var probe = new PublicationActorProbe();
        await using var cluster = PublicationActorCluster(connection, probe);
        await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await using var app = await StartAsync(connection, publicationCluster: cluster.Client);
        using var owner = await SignInAsync(app, "owner");
        using var publisher = await SignInAsync(app, "publisher");
        using var reviewer = await SignInAsync(app, "reviewer");
        using var recipient = await SignInAsync(app, "recipient");
        var space = await EnableAsync(owner);
        var publishing = await InviteAsync(owner, space, publisher);
        var reviewing = await InviteAsync(owner, space, reviewer);
        var audience = await InviteAsync(owner, space, recipient);
        var source = await AddSourceAsync(app, space.SpaceId);
        var otherSource = await AddSourceAsync(app, space.SpaceId, name: "Synthetic onboarding handbook");
        var assign = await AssignmentAsync(owner, reviewing, audience, publishing, source.Id.Value);
        var other = await AssignmentAsync(owner, reviewing, audience, publishing, otherSource.Id.Value);
        var competing = other with { OperationId = Guid.NewGuid() };

        Assert.All(await Task.WhenAll(PostAsync(owner.Client, Services + "/assign", assign),
            PostAsync(owner.Client, Services + "/assign", assign)), status => Assert.Equal(NoContent, status));
        var results = await Task.WhenAll(PostAsync(owner.Client, Services + "/assign", other),
            PostAsync(owner.Client, Services + "/assign", competing));
        Assert.Single(results, status => status == NoContent);
        Assert.Single(results, status => status == Conflict);
        var winner = results[0] == NoContent ? other : competing;
        var loser = results[0] == NoContent ? competing : other;
        var assignmentCalls = probe.Assignments(assign.BindingId);
        Assert.Equal(4, assignmentCalls.Length);
        Assert.Single(assignmentCalls.Distinct());
        Assert.Equal(1, probe.AssignmentLoads);
        Assert.Equal(0, probe.Loads);

        await using var db = Database(app);
        var drafts = await db.Set<OrganizationPublication>().AsNoTracking().ToArrayAsync();
        Assert.Equal(2, drafts.Length);
        var id = Assert.Single(drafts, p => p.ServerId == source.Id.Value).Id;
        var rejected = Assert.Single(drafts, p => p.ServerId == otherSource.Id.Value).Id;
        await AssertChangeAsync(db, owner.Id, assign.OperationId, id, "assign");
        await AssertChangeAsync(db, owner.Id, winner.OperationId, rejected, "assign");
        Assert.False(await db.Set<OrganizationPublicationChange>().AnyAsync(c => c.OperationId == loser.OperationId));
        Assert.Equal(2, (await ReadServicesAsync(publisher)).Work.Length);
        AssertNoServices(await ReadServicesAsync(reviewer));
        AssertNoServices(await ReadServicesAsync(recipient));

        var submit = new Operation(publisher.Id, Guid.NewGuid());
        var submitOther = new Operation(publisher.Id, Guid.NewGuid());
        Assert.Equal(NotFound, await ActAsync(owner, id, "submit"));
        Assert.Equal(NoContent, await ActAsync(publisher, id, "submit", submit));
        Assert.Equal(NoContent, await ActAsync(publisher, rejected, "submit", submitOther));
        Assert.Equal(NotFound, await ActAsync(recipient, id, "approve"));
        Assert.Equal(NotFound, await ActAsync(publisher, id, "approve"));
        Assert.Empty((await ReadServicesAsync(recipient)).Catalog);

        var submittedActivation = probe.PublicationCalls(id, nameof(IPublicationGrain.SubmitAsync))[^1];
        var grain = cluster.Client.GetGrain<IPublicationGrain>(id);
        await grain.AsReference<IGrainManagementExtension>().DeactivateOnIdle();
        var loads = probe.Loads;
        var approve = new Operation(reviewer.Id, Guid.NewGuid());
        Assert.Equal(NoContent, await ActAsync(reviewer, id, "approve", approve));
        var reviewActivation = probe.PublicationCalls(id, nameof(IPublicationGrain.ApproveAsync))[^1];
        Assert.NotEqual(submittedActivation, reviewActivation);
        Assert.Equal(loads + 1, probe.Loads);
        await AssertListingAsync(db, recipient, id, space);
        Assert.Empty((await ReadServicesAsync(reviewer)).Catalog);
        Assert.Empty((await ReadServicesAsync(publisher)).Catalog);

        var reject = new Operation(reviewer.Id, Guid.NewGuid());
        Assert.Equal(NoContent, await ActAsync(reviewer, rejected, "reject", reject));
        Assert.Equal(Assert.Single(probe.PublicationCalls(rejected, nameof(IPublicationGrain.SubmitAsync))),
            Assert.Single(probe.PublicationCalls(rejected, nameof(IPublicationGrain.RejectAsync))));
        Assert.Equal("rejected", Assert.Single((await ReadServicesAsync(reviewer)).Work, row => row.Id == rejected).Status);
        await AssertListingDeniedAsync(recipient.Client, rejected);
        Assert.Equal(id, Assert.Single((await ReadServicesAsync(recipient)).Catalog).Id);

        await grain.AsReference<IGrainManagementExtension>().DeactivateOnIdle();
        loads = probe.Loads;
        var withdraw = new Operation(publisher.Id, Guid.NewGuid());
        Assert.Equal(NoContent, await ActAsync(publisher, id, "withdraw", withdraw));
        var withdrawalActivation = Assert.Single(probe.PublicationCalls(id, nameof(IPublicationGrain.WithdrawAsync)));
        Assert.NotEqual(reviewActivation, withdrawalActivation);
        Assert.Equal(loads + 1, probe.Loads);

        // A historical approval receipt succeeds but leaves the withdrawn state intact.
        Assert.Equal(NoContent, await ActAsync(reviewer, id, "approve", approve));
        Assert.Equal(withdrawalActivation, probe.PublicationCalls(id, nameof(IPublicationGrain.ApproveAsync))[^1]);
        Assert.Equal(Conflict, await ActAsync(reviewer, id, "approve"));
        Assert.Equal(loads + 1, probe.Loads);
        Assert.Equal(NoContent, await PostAsync(owner.Client, Services + "/assign", assign));
        AssertNoServices(await ReadServicesAsync(recipient));
        await AssertListingDeniedAsync(recipient.Client, id);
        Assert.Equal(2, await db.Set<OrganizationPublication>().CountAsync());
        var retired = await db.Set<OrganizationPublication>().AsNoTracking().SingleAsync(p => p.Id == id);
        Assert.NotNull(retired.WithdrawnAt);
        Assert.Equal(4L, retired.Version);
        await AssertChangeAsync(db, publisher.Id, submit.OperationId, id, "submit");
        await AssertChangeAsync(db, publisher.Id, submitOther.OperationId, rejected, "submit");
        await AssertChangeAsync(db, reviewer.Id, approve.OperationId, id, "approve");
        await AssertChangeAsync(db, reviewer.Id, reject.OperationId, rejected, "reject");
        await AssertChangeAsync(db, publisher.Id, withdraw.OperationId, id, "withdraw");
        Assert.Equal(7, await db.Set<OrganizationPublicationChange>().CountAsync());
        await AssertAuditAsync(db, assign.OperationId, winner.OperationId, submit.OperationId, submitOther.OperationId,
            approve.OperationId, reject.OperationId, withdraw.OperationId);
    });

    [Fact]
    public Task PublicationActorRollsBackFailedAudit() => WithFreshDatabaseAsync(async connection =>
    {
        var probe = new PublicationActorProbe();
        await using var cluster = PublicationActorCluster(connection, probe);
        await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await using var app = await StartAsync(connection, publicationCluster: cluster.Client);
        using var owner = await SignInAsync(app, "owner");
        using var reviewer = await SignInAsync(app, "reviewer");
        using var recipient = await SignInAsync(app, "recipient");
        var id = await PendingActorPublicationAsync(app, owner, reviewer, recipient);
        var approve = new Operation(reviewer.Id, Guid.NewGuid());
        var verifier = new AuditVerifier(app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
        var before = await verifier.VerifyAsync();
        Assert.True(before.Ok);
        await using var db = Database(app);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "AuditEvents" ADD CONSTRAINT reject_publication_actor_audit
            CHECK ("Action" <> 'organization.publication') NOT VALID
            """);
        try
        {
            Assert.Equal(ServiceUnavailable, await ActAsync(reviewer, id, "approve", approve));
            Assert.Equal(1, probe.AuditFailures);
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "AuditEvents" DROP CONSTRAINT reject_publication_actor_audit
                """);
        }
        Assert.Equal(before, await verifier.VerifyAsync());
        Assert.Empty((await ReadServicesAsync(recipient)).Catalog);
        Assert.Equal("pending", Assert.Single((await ReadServicesAsync(reviewer)).Work).Status);
        Assert.False(await db.Set<OrganizationPublicationChange>().AnyAsync(c => c.OperationId == approve.OperationId));
        var pending = await db.Set<OrganizationPublication>().AsNoTracking().SingleAsync(p => p.Id == id);
        Assert.Null(pending.Approved);
        Assert.Equal(2L, pending.Version);

        Assert.Equal(NoContent, await ActAsync(reviewer, id, "approve", approve));
        await AssertChangeAsync(db, reviewer.Id, approve.OperationId, id, "approve");
        Assert.Equal(id, Assert.Single((await ReadServicesAsync(recipient)).Catalog).Id);
        var after = await verifier.VerifyAsync();
        Assert.True(after.Ok);
        Assert.Equal(before.CheckedCount + 1, after.CheckedCount);
        Assert.Equal(2, probe.PublicationCalls(id, nameof(IPublicationGrain.ApproveAsync)).Length);
        Assert.Equal(NoContent, await ActAsync(owner, id, "withdraw"));
        await AssertListingDeniedAsync(recipient.Client, id);
    });

    [Fact]
    public Task PublicationActorKeepsOriginalAuditAfterLostReply() => WithFreshDatabaseAsync(async connection =>
    {
        var probe = new PublicationActorProbe();
        var operationId = Guid.NewGuid();
        var lost = new LosePublicationCommitReply(operationId);
        await using var cluster = PublicationActorCluster(connection, probe, lost);
        await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await using var app = await StartAsync(connection, publicationCluster: cluster.Client);
        using var owner = await SignInAsync(app, "owner");
        using var reviewer = await SignInAsync(app, "reviewer");
        using var recipient = await SignInAsync(app, "recipient");
        var id = await PendingActorPublicationAsync(app, owner, reviewer, recipient);
        var approve = new Operation(reviewer.Id, operationId);
        var verifier = new AuditVerifier(app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
        var before = await verifier.VerifyAsync();
        Assert.True(before.Ok);
        using var first = new HttpClient(app.GetTestServer().CreateHandler(ctx =>
        {
            ctx.TraceIdentifier = "publication-approval-first";
            ctx.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.28");
        })) { BaseAddress = reviewer.Client.BaseAddress };
        foreach (var header in reviewer.Client.DefaultRequestHeaders)
            first.DefaultRequestHeaders.Add(header.Key, header.Value);

        Assert.Equal(ServiceUnavailable, await PostAsync(first, Services + $"/{id}/approve", approve));
        Assert.Equal(1, lost.LostReplies);
        Assert.Equal(id, Assert.Single((await ReadServicesAsync(recipient)).Catalog).Id);
        await using var db = Database(app);
        var committed = await db.Set<OrganizationPublication>().AsNoTracking().SingleAsync(p => p.Id == id);
        Assert.True(committed.Approved);
        Assert.Equal(3L, committed.Version);
        var after = await verifier.VerifyAsync();
        Assert.True(after.Ok);
        Assert.Equal(before.CheckedCount + 1, after.CheckedCount);

        var loads = probe.Loads;
        Assert.Equal(NoContent, await ActAsync(reviewer, id, "approve", approve));
        Assert.Equal(loads + 1, probe.Loads);
        Assert.Equal(after, await verifier.VerifyAsync());
        await AssertChangeAsync(db, reviewer.Id, operationId, id, "approve");
        var events = await db.AuditEvents.AsNoTracking().Where(e => e.Action == AuditActions.OrganizationPublication).ToArrayAsync();
        var audit = Assert.Single(events, e => e.DetailsJson!.Contains(operationId.ToString(), StringComparison.Ordinal));
        Assert.Equal(3, events.Length);
        Assert.Equal("publication-approval-first", audit.TraceId);
        Assert.Equal("192.0.2.28", audit.SourceIp);
        Assert.Equal(reviewer.Id.ToString("N"), audit.ActorId);
        Assert.Equal(2, probe.PublicationCalls(id, nameof(IPublicationGrain.ApproveAsync)).Length);
        Assert.Equal(NoContent, await ActAsync(owner, id, "withdraw"));
        await AssertListingDeniedAsync(recipient.Client, id);
    });

    [Fact]
    public Task PublicationActorChecksCurrentSource() => WithFreshDatabaseAsync(async connection =>
    {
        var probe = new PublicationActorProbe();
        await using var cluster = PublicationActorCluster(connection, probe);
        await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await using var app = await StartAsync(connection, publicationCluster: cluster.Client);
        using var owner = await SignInAsync(app, "owner");
        using var reviewer = await SignInAsync(app, "reviewer");
        using var recipient = await SignInAsync(app, "recipient");
        var space = await EnableAsync(owner);
        var reviewing = await InviteAsync(owner, space, reviewer);
        var audience = await InviteAsync(owner, space, recipient);
        var server = await AddSourceAsync(app, space.SpaceId);
        var assign = await AssignmentAsync(owner, reviewing, audience);
        var id = await SubmitAsync(owner, owner, assign);
        var activation = Assert.Single(probe.PublicationCalls(id, nameof(IPublicationGrain.SubmitAsync)));
        var repository = new EfMetadataRepository(app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
        server.RemoteUrl = SourceUrl + "-edited";
        await repository.UpsertMcpServerAsync(server);
        var approve = new Operation(reviewer.Id, Guid.NewGuid());
        Assert.Equal(Conflict, await ActAsync(reviewer, id, "approve", approve));
        Assert.Equal(activation, Assert.Single(probe.PublicationCalls(id, nameof(IPublicationGrain.ApproveAsync))));
        await using var db = Database(app);
        Assert.False(await db.Set<OrganizationPublicationChange>().AnyAsync(c => c.OperationId == approve.OperationId));
        await AssertListingDeniedAsync(recipient.Client, id);
        Assert.Equal(NoContent, await ActAsync(owner, id, "withdraw"));
        var next = await SubmitAsync(owner, owner, await AssignmentAsync(owner, reviewing, audience));
        Assert.Equal(NoContent, await ActAsync(reviewer, next, "approve"));
        Assert.Equal(next, Assert.Single((await ReadServicesAsync(recipient)).Catalog).Id);
        await AssertListingDeniedAsync(recipient.Client, id);

        // A local pause changes eligibility without touching the publication.
        var live = Assert.Single(probe.PublicationCalls(next, nameof(IPublicationGrain.ApproveAsync)));
        var before = await db.Set<OrganizationPublication>().AsNoTracking().SingleAsync(p => p.Id == next);
        Assert.Null(before.InvalidatedAt);
        var member = await ReadMemberPauseViewAsync(owner, space, recipient, false);
        Assert.Equal(NoContent, await PostAsync(owner.Client, MemberPausePath(space, recipient) + "/pause",
            new { AccountId = owner.Id, OperationId = Guid.NewGuid(), Version = member.GetProperty("version").GetString() }));
        await AssertListingDeniedAsync(recipient.Client, next);
        var paused = await db.Set<OrganizationPublication>().AsNoTracking().SingleAsync(p => p.Id == next);
        Assert.Null(paused.InvalidatedAt);
        Assert.Equal(before.Version, paused.Version);

        // A reviewer account status change triggers durable invalidation without
        // advancing the publication version. The active writer must reload once.
        var account = db.Users.Where(u => u.Id == new UserId(reviewer.Id));
        Assert.Equal(1, await account.ExecuteUpdateAsync(x => x.SetProperty(u => u.Status, UserStatus.Suspended)));
        Assert.Equal(1, await account.ExecuteUpdateAsync(x => x.SetProperty(u => u.Status, UserStatus.Active)));
        var stale = await db.Set<OrganizationPublication>().AsNoTracking().SingleAsync(p => p.Id == next);
        Assert.NotNull(stale.InvalidatedAt);
        Assert.Equal(before.Version, stale.Version);
        var loads = probe.Loads;
        var withdraw = new Operation(owner.Id, Guid.NewGuid());
        Assert.Equal(NoContent, await ActAsync(owner, next, "withdraw", withdraw));
        Assert.Equal(live, Assert.Single(probe.PublicationCalls(next, nameof(IPublicationGrain.WithdrawAsync))));
        Assert.Equal(loads + 1, probe.Loads);
        await AssertChangeAsync(db, owner.Id, withdraw.OperationId, next, "withdraw");
    });

    private static async Task<Guid> PendingActorPublicationAsync(WebApplication app, Account owner, Account reviewer, Account recipient)
    {
        var space = await EnableAsync(owner);
        var reviewing = await InviteAsync(owner, space, reviewer);
        var audience = await InviteAsync(owner, space, recipient);
        await AddSourceAsync(app, space.SpaceId);
        return await SubmitAsync(owner, owner, await AssignmentAsync(owner, reviewing, audience));
    }

    private static InProcessTestCluster PublicationActorCluster(string connection, PublicationActorProbe probe,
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
            services.AddScoped<OrganizationPublications>();
        }));
        return builder.Build();
    }

    private sealed class PublicationActorProbe : DbCommandInterceptor, IIncomingGrainCallFilter
    {
        private readonly ConcurrentQueue<(Guid Key, ActivationId Activation)> assignmentCalls = new();
        private readonly ConcurrentQueue<(Guid Key, string Method, ActivationId Activation)> publicationCalls = new();
        private int loads;
        private int assignmentLoads;
        private int auditFailures;
        public int Loads => Volatile.Read(ref loads);
        public int AssignmentLoads => Volatile.Read(ref assignmentLoads);
        public int AuditFailures => Volatile.Read(ref auditFailures);
        public ActivationId[] Assignments(Guid binding) => assignmentCalls.Where(c => c.Key == binding)
            .Select(c => c.Activation).ToArray();
        public ActivationId[] PublicationCalls(Guid publication, string method) => publicationCalls
            .Where(c => c.Key == publication && c.Method == method).Select(c => c.Activation).ToArray();

        public Task Invoke(IIncomingGrainCallContext context)
        {
            if (context.Grain is IPublicationAssignmentGrain assignments &&
                context.InterfaceMethod?.Name == nameof(IPublicationAssignmentGrain.AssignAsync))
                assignmentCalls.Enqueue((assignments.GetPrimaryKey(), context.TargetContext.ActivationId));
            if (context.Grain is IPublicationGrain grain && context.InterfaceMethod is { } method)
                publicationCalls.Enqueue((grain.GetPrimaryKey(), method.Name, context.TargetContext.ActivationId));
            return context.Invoke();
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            // Only the silo's standalone publication state read counts. Assignment,
            // transactional publication reads and HTTP projections do not count.
            if (command.Transaction is null && command.CommandText.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
            {
                if (command.CommandText.Contains("\"OrganizationPublications\"", StringComparison.Ordinal))
                    Interlocked.Increment(ref loads);
                if (command.CommandText.Contains("\"OrganizationSpaceBindings\"", StringComparison.Ordinal))
                    Interlocked.Increment(ref assignmentLoads);
            }
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Exception is PostgresException
                { SqlState: PostgresErrorCodes.CheckViolation, ConstraintName: "reject_publication_actor_audit" })
                Interlocked.Increment(ref auditFailures);
            return base.CommandFailedAsync(command, eventData, cancellationToken);
        }
    }

    private sealed class LosePublicationCommitReply(Guid operationId) : DbTransactionInterceptor
    {
        private int lostReplies;
        public int LostReplies => Volatile.Read(ref lostReplies);

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context is { } db && db.ChangeTracker.Entries<OrganizationPublicationChange>()
                    .Any(entry => entry.Entity.OperationId == operationId) &&
                Interlocked.CompareExchange(ref lostReplies, 1, 0) == 0)
                throw new TimeoutException("Synthetic loss of the publication commit acknowledgement.");
            return Task.CompletedTask;
        }
    }
}
