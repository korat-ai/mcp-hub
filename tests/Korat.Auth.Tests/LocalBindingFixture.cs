using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

internal static class LocalBindingFixture
{
    // These isolated HTTP fixtures have no sharing silo. Some supply a
    // deliberately narrow transport double that must still reject stray calls.
    // SpaceActor tests exercise the production registration and real grain.
    internal static void AddLocalBindingFixture(this IServiceCollection services)
    {
        services.AddScoped<SpaceBindingCommands>(sp => sp.GetRequiredService<EfOrganizationSharing>().ApplyAsync);
        services.AddScoped<MemberConsentCommands>(sp =>
        {
            var store = sp.GetRequiredService<OrganizationPublications>();
            return async (caller, command, _, ct) => (await store.SaveConsentAsync(caller, command, ct)).CanReturn;
        });
        services.AddScoped<PublicationCommands>(sp =>
        {
            var store = sp.GetRequiredService<OrganizationPublications>();
            return async (caller, operation, action, id, request, origin, ct) =>
            {
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    var current = id is { } publication
                        ? await store.LoadReviewAsync(publication, ct)
                        : await store.LoadAssignmentAsync(request!.BindingId, ct);
                    if (await store.ApplyAsync(caller, operation, action, id, request, current, origin, ct) != null)
                        return;
                }
                throw new SharingRejected(SharingFailure.Busy);
            };
        });
        services.AddScoped<MemberRequestCommands>(sp =>
        {
            var store = sp.GetRequiredService<OrganizationPublications>();
            return (caller, id, version, action, _, ct) => store.DecideRequestAsync(caller, id, version, action, ct);
        });
        services.AddScoped<MemberAccessCommands>(sp =>
        {
            var store = sp.GetRequiredService<EfOrganizationSharing>();
            var stage = MemberAccessRegistration.Audit(sp.GetRequiredService<IAuditLog>());
            return async (caller, org, member, change, ct) =>
            {
                var current = await store.ReadMemberVersionAsync(org, member, ct);
                _ = await store.SetMemberPauseAsync(caller, current, change.OperationId, change.Version,
                    change.Pause, (db, token) => stage(db, caller.Identity.User.Value, org, member, change, token), ct)
                    ?? throw new SharingRejected(SharingFailure.Busy);
            };
        });
        services.AddScoped<MemberConfirmationCommands>(sp =>
            new MemberConfirmationDecision(sp.GetRequiredService<IDbContextFactory<KoratDbContext>>(),
                sp.GetRequiredService<TimeProvider>()).PrepareAsync);
    }
}
