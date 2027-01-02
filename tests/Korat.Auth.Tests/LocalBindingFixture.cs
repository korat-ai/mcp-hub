using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

internal static class LocalBindingFixture
{
    // These isolated HTTP fixtures have no sharing silo. Some supply a
    // deliberately narrow transport double that must still reject stray calls.
    // SpaceActor tests exercise the production registration and real grain.
    internal static void AddLocalBindingFixture(this IServiceCollection services) =>
        services.AddScoped<SpaceBindingCommands>(sp => sp.GetRequiredService<EfOrganizationSharing>().ApplyAsync);
}
