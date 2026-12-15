using Korat.Cloud.Web.Spaces;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Korat.Cloud.Maintenance;

// Cleanup is independent of the sign-in and publication flags. Never infer
// that a session has stopped just because its activation has been retired.
internal sealed class MemberExpiryService(IServiceScopeFactory scopes, TimeProvider clock,
    ILogger<MemberExpiryService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan NextPage = TimeSpan.FromSeconds(1);

    internal static void Register(IServiceCollection services, IConfiguration configuration)
    {
        if (!configuration.GetValue<bool>("Organizations:MemberExpiryEnabled")) return;
        services.TryAddSingleton(TimeProvider.System);
        services.AddHostedService<MemberExpiryService>();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var cursor = new MemberExpiryCursor();
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(cursor.Through is null ? Interval : NextPage, clock, stoppingToken);
            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                budget.CancelAfter(TimeSpan.FromSeconds(15));
                await using var scope = scopes.CreateAsyncScope();
                var publications = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
                var retired = await publications.RetireExpiredActivationsAsync(cursor, 64, budget.Token);
                if (retired > 0)
                    logger.LogInformation("Retired {Count} expired member activations.", retired);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // A later pass revisits failed rows. Do not include database
                // details, identifiers or HTTP data in background logs.
                logger.LogWarning("Member expiry sweep interrupted ({FailureType}). Will retry.", ex.GetType().Name);
            }
        }
    }
}
