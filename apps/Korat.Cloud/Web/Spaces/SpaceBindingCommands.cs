using Korat.Domain;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Orleans.Runtime;

namespace Korat.Cloud.Web.Spaces;

// Only the two Space binding commands cross this boundary. The web host must
// never retry against a local store when the actor is unavailable.
internal delegate Task<SharingReceipt> SpaceBindingCommands(SharingActor caller, SharingOperation command,
    CancellationToken ct);

internal static class SpaceBindingRegistration
{
    internal static void AddSpaceBindingCommands(this IServiceCollection services) =>
        services.AddScoped<SpaceBindingCommands>(sp =>
        {
            var client = sp.GetRequiredService<IClusterClient>();
            return (caller, command, ct) => ApplyAsync(client, caller, command, ct);
        });

    private static async Task<SharingReceipt> ApplyAsync(IClusterClient client, SharingActor caller,
        SharingOperation command, CancellationToken ct)
    {
        var proof = new SpaceSharingCaller(caller.Identity.User.Value, caller.Identity.Issuer, caller.Identity.Subject,
            caller.LoginId, caller.SessionId, caller.ProofExpiresAt);
        (string action, string spaceId, SpaceSharingResult result) reply;
        try
        {
            reply = command switch
            {
                EnableSharing e => ("enable", e.SpaceId, await client.GetGrain<ISpaceSharingGrain>(e.SpaceId)
                    .EnableAsync(proof, e.OperationId, e.OrganizationId, e.OrganizationName, ct)),
                DisableSharing d => ("disable", d.SpaceId, await client.GetGrain<ISpaceSharingGrain>(d.SpaceId)
                    .DisableAsync(proof, d.OperationId, d.OrganizationId, d.BindingId, ct)),
                _ => throw new SharingRejected(SharingFailure.Invalid)
            };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            (ex is TimeoutException or SiloUnavailableException or OrleansMessageRejectionException ||
             GrainExceptionUnwrap.Find(ex)?.Code == KoratErrorCode.DataStoreUnavailable))
        {
            throw new SharingRejected(SharingFailure.Busy);
        }
        var (action, spaceId, result) = reply;
        return result.Status switch
        {
            SpaceSharingStatus.Applied or SpaceSharingStatus.Replayed when result.BindingId != Guid.Empty =>
                new(action, spaceId, result.BindingId, null, result.Status == SpaceSharingStatus.Replayed),
            SpaceSharingStatus.Invalid => throw new SharingRejected(SharingFailure.Invalid),
            SpaceSharingStatus.Unauthenticated => throw new SharingRejected(SharingFailure.Unauthenticated),
            SpaceSharingStatus.Conflict => throw new SharingRejected(SharingFailure.Conflict),
            SpaceSharingStatus.Busy => throw new SharingRejected(SharingFailure.Busy),
            _ => throw new SharingRejected(SharingFailure.Unavailable)
        };
    }
}
