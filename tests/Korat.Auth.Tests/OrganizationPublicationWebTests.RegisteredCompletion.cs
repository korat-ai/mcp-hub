using Korat.Cloud.Gateways;
using Korat.Cloud.Maintenance;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InvalidationCompletionHostedRequiresExplicitOptInAfterOwnerClosesAssignment(bool enabled) =>
        WithRegisteredEntryAsync(async (writer, reader, _, businessClock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var client = CreateRenewalClient(reader);
            var (organization, _, approval, unaffected) = await ApproveRegisteredRunbooksAsync(
                writer, reader, client, owner, reviewer, employee, colleague, businessClock);
            var opening = approval.Opening;
            var activationId = opening.Pin.ActivationId;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = deadline.Token;
            await using var db = await opening.Databases.CreateDbContextAsync(ct);
            var activations = db.Set<MemberActivation>().AsNoTracking();
            var progress = db.Set<MemberInvalidationProgress>().AsNoTracking();
            var audits = db.AuditEvents.AsNoTracking().Where(e => e.Action == AuditActions.MemberInvalidationCompleted);
            Task<MemberActivation> ActivationAsync() => activations.SingleAsync(a => a.Id == activationId, ct);

            var coverage = await db.Set<MemberOpeningCoverage>().AsNoTracking()
                .SingleAsync(c => c.ActivationId == activationId, ct);
            Assert.Equal((opening.Pin.GrantId, (await ActivationAsync()).Version, 0L),
                (coverage.GrantId, coverage.ActivationVersion, coverage.HandleCount));
            await opening.Withdraw();
            Assert.False(await approval.Principal.CanDeliverAsync(ct));
            var beforeRecovery = await ActivationAsync();
            Assert.Null(beforeRecovery.RevokedAt);
            Assert.Null(beforeRecovery.InvalidationCompletedAt);
            var queued = await progress.SingleAsync(ct);
            Assert.Equal((organization, activationId), (queued.OrganizationId, queued.ActivationId));

            var registry = RecoveryRegistry();
            var registryReads = 0;
            var cluster = InvalidationFake<IClusterClient>((method, args) =>
            {
                if (method.Name == "GetGrain" && method.IsGenericMethod &&
                    method.GetGenericArguments().Single() == typeof(ISpaceMcpConsumerSessionsGrain) &&
                    Equals(args![0], opening.Consumer.Value))
                {
                    Interlocked.Increment(ref registryReads);
                    return registry;
                }
                throw new NotSupportedException(method.Name);
            });
            var clock = new IdleNotificationClock(businessClock.Now.AddSeconds(1));
            using var worker = RegisteredCompletionHost(opening.Databases, clock, cluster, enabled);
            using var turns = new RecoveryMeasurements();
            using var openings = new RecoveryMeasurements(name: "korat.member.recovery.openings");
            await worker.StartAsync(ct);
            try
            {
                await AdvanceRecoveryAsync(clock, RecoveryPoll, RecoveryContinue, ct);
                var retired = await ActivationAsync();
                Assert.NotNull(retired.RevokedAt);
                Assert.Equal("assignment_closed", retired.RevocationReason);
                Assert.Null(retired.InvalidationCompletedAt);
                Assert.False(await audits.AnyAsync(ct));
                Assert.Equal(1, Volatile.Read(ref registryReads));
                Assert.True((await progress.SingleAsync(ct)).RegistryDone);

                await AdvanceRecoveryAsync(clock, RecoveryContinue, RecoveryContinue, ct);
                openings.AssertOutcomes("no_openings");
                var settled = await ActivationAsync();
                Assert.Equal(retired.RevokedAt, settled.RevokedAt);
                if (enabled)
                {
                    Assert.NotNull(settled.InvalidationCompletedAt);
                    Assert.True(settled.InvalidationCompletedAt.Value >= retired.RevokedAt!.Value);
                    Assert.False(await progress.AnyAsync(ct));
                    var audit = await audits.SingleAsync(ct);
                    Assert.Equal(("member_activation", activationId.ToString("N"), opening.Pin.SpaceId),
                        (audit.TargetType, audit.TargetId, audit.SpaceId));
                    Assert.Equal((AuditActorTypes.System, "member-recovery", AuditOutcomes.Success),
                        (audit.ActorType, audit.ActorId, audit.Outcome));
                }
                else
                {
                    Assert.Null(settled.InvalidationCompletedAt);
                    Assert.False(await audits.AnyAsync(ct));
                    var pending = await progress.SingleAsync(ct);
                    Assert.Null(pending.ClaimId);
                    Assert.True(pending.DueAt > queued.DueAt);
                }

                await AdvanceRecoveryAsync(clock, RecoveryContinue, RecoveryPoll, ct);
                turns.AssertOutcomes("checkpointed", enabled ? "completed" : "checkpointed", "idle");
                Assert.Equal(settled.InvalidationCompletedAt, (await ActivationAsync()).InvalidationCompletedAt);
                Assert.Equal(enabled ? 1 : 0, await audits.CountAsync(ct));
                Assert.False(await approval.Principal.CanDeliverAsync(ct));
                Assert.True(await unaffected.Principal.CanDeliverAsync(ct));
                Assert.Null((await activations.SingleAsync(a => a.Id == unaffected.Opening.Pin.ActivationId, ct))
                    .InvalidationCompletedAt);
            }
            finally { await worker.StopAsync(ct); }
        });

    private static IHost RegisteredCompletionHost(IDbContextFactory<KoratDbContext> databases,
        TimeProvider clock, IClusterClient cluster, bool enabled) =>
        new HostBuilder().UseDefaultServiceProvider(options =>
            {
                options.ValidateOnBuild = true;
                options.ValidateScopes = true;
            })
            .ConfigureServices((context, services) =>
            {
                context.Configuration["Organizations:MemberRecoveryEnabled"] = "true";
                if (enabled)
                    context.Configuration["Organizations:MemberCompletionEnabled"] = "true";
                services.AddSingleton(databases);
                services.AddSingleton(clock);
                services.AddHttpContextAccessor();
                services.AddSingleton<IAuditLog, AuditLogger>();
                services.AddScoped<EfOrganizationSharing>();
                services.AddScoped<OrganizationPublications>();
                services.AddSingleton(cluster);
                services.AddSingleton<IMetadataRepository, EfMetadataRepository>();
                services.AddSingleton<IRelayBackplane, NullRelayBackplane>();
                services.AddSingleton<ISessionRouteResolver, OrleansSessionRouteResolver>();
                services.AddSingleton<IMcpToolCallSink, OpenTelemetryToolCallSink>();
                services.AddSingleton<McpToolCallInspector>();
                services.AddSingleton<SessionRoutingTable>();
                services.AddSingleton<SessionTerminator>();
                MemberInvalidationService.Register(services, context.Configuration);
            }).Build();
}
