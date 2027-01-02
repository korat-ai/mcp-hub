using System.Data;
using System.Security.Cryptography;
using Korat.Cloud.Maintenance;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static Task WithActivationStoreAsync(
        Func<KoratDbContext, OrganizationPublications, SharingActor, SharingActor, MemberConsentCommand,
            ReviewClock, IServiceProvider, IServiceProvider, Task> test, bool secondService = false, bool directoryExpiry = false) =>
        WithRequestStoreAsync(async (db, service, owner, member, consent, clock) =>
        {
            // Separate from the HTTP host and from each other. The same registration
            // selects the scoped context used by OpenIddict in the production host.
            var connection = db.Database.GetConnectionString()!;
            await using var first = BuildActivationProvider(connection, clock);
            await using var second = BuildActivationProvider(connection, clock);
            await test(db, service, owner, member, consent, clock, first, second);
        }, directoryExpiry: directoryExpiry, expectNoCredentials: false, secondService: secondService);

    private static ServiceProvider BuildActivationProvider(string connection, TimeProvider clock,
        IConfiguration? configuration = null)
    {
        var services = new ServiceCollection();
        configuration ??= new ConfigurationBuilder().Build();
        services.AddSingleton(clock);
        services.AddSingleton(configuration);
        services.AddLogging();
        services.AddHttpContextAccessor();
        services.AddDbContextFactory<KoratDbContext>(options => options.UseNpgsql(connection));
        services.AddOpenIddict().AddCore(options => options.UseEntityFrameworkCore().UseDbContext<KoratDbContext>());
        services.AddSingleton<IAuditLog, AuditLogger>();
        services.AddScoped<EfOrganizationSharing>();
        services.AddScoped<OrganizationPublications>();
        MemberExpiryService.Register(services, configuration);
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static async Task<MemberActivationCommand> ApproveForActivationAsync(KoratDbContext db,
        OrganizationPublications service, SharingActor owner, SharingActor member, MemberConsentCommand consent,
        ReviewClock clock, bool restricted = false)
    {
        var revision = await service.DecideConsentAsync(member, consent with { Proof = SyntheticRequestProof() }, default);
        var pending = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(r => r.ConsentRevision == revision);
        if (restricted) await service.ApproveRestrictedRequestAsync(owner, pending.Id, pending.Version, default);
        else await service.DecideRequestAsync(owner, pending.Id, pending.Version, "approve", default);
        var approved = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(r => r.Id == pending.Id);
        Assert.Equal("approved", approved.Status);
        return new(approved.Id, approved.Version, FreshActivationConsent(consent, clock));
    }

    private static MemberRequestProof SyntheticRequestProof() =>
        new(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));

    private static MemberConsentCommand FreshActivationConsent(MemberConsentCommand consent, ReviewClock clock) =>
        consent with
        {
            AttemptId = Guid.NewGuid(),
            Proof = SyntheticRequestProof(),
            RequestDigest = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
            ExpiresAt = clock.Now.AddMinutes(5),
        };

    private static async Task<StagedMemberActivation> StageActivationAsync(IServiceProvider scopedServices,
        SharingActor member, MemberActivationCommand command, CancellationToken ct = default)
    {
        // Exercise the transaction even when the current choice would be rejected
        // by the silo. A previously prepared plan must never replace these checks.
        var db = scopedServices.GetRequiredService<KoratDbContext>();
        var revision = await db.Set<MemberServiceRequest>().Where(r => r.Id == command.RequestId)
            .Select(r => r.ConsentRevision).SingleOrDefaultAsync(ct);
        var plan = new MemberConfirmationPlan(command.RequestId, command.ApprovedVersion, command.Consent.AttemptId,
            revision, Guid.NewGuid(), Guid.NewGuid());
        return await scopedServices.GetRequiredService<OrganizationPublications>().StageMemberActivationAsync(
            db, member, command, plan, ct);
    }

    private static async Task<StagedMemberActivation> CommitActivationAsync(IServiceProvider root,
        SharingActor member, MemberActivationCommand command, CancellationToken ct = default)
    {
        await using var scope = root.CreateAsyncScope();
        var scopedServices = scope.ServiceProvider;
        var db = scopedServices.GetRequiredService<KoratDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var staged = await StageActivationAsync(scopedServices, member, command, ct);
        await db.SaveChangesAsync(ct);
        await staged.ValidateAsync(ct);
        await tx.CommitAsync(ct);
        staged.Mirror();
        return staged;
    }

    private static async Task WaitForActivationLockAsync(KoratDbContext blocker, int count, CancellationToken ct,
        params Task[] blockedTasks)
    {
        while (await blocker.Database.SqlQueryRaw<int>("""
            SELECT count(*)::int AS "Value" FROM pg_stat_activity
            WHERE datname = current_database()
              AND EXISTS (SELECT 1 FROM unnest(pg_blocking_pids(pid)))
            """).SingleAsync(ct) < count)
        {
            foreach (var task in blockedTasks)
            {
                if (task.IsCompleted) await task;
                Assert.False(task.IsCompleted, "Activation finished before PostgreSQL reported the lock wait.");
            }
            await Task.Delay(10, ct);
            await blocker.Database.ExecuteSqlRawAsync("SELECT pg_stat_clear_snapshot()", ct);
        }
    }
}
