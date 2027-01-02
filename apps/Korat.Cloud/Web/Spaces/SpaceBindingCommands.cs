using Korat.Domain;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Orleans.Runtime;

namespace Korat.Cloud.Web.Spaces;

// Creation is addressed to the Space. Decisions are addressed to the invitation
// itself, so a caller cannot select a different Space for an existing invitation.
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
        (string action, SpaceSharingResult result) reply;
        try
        {
            reply = command switch
            {
                EnableSharing e => ("enable", await Space(client, e.SpaceId)
                    .EnableAsync(proof, e.OperationId, e.OrganizationId, e.OrganizationName, ct)),
                DisableSharing d => ("disable", await Space(client, d.SpaceId)
                    .DisableAsync(proof, d.OperationId, d.OrganizationId, d.BindingId, ct)),
                InviteAccount i => ("invite", await Space(client, i.SpaceId)
                    .InviteAsync(proof, i.OperationId, i.OrganizationId, i.BindingId, i.RecipientId, ct)),
                AnswerInvitation a => (a.Accept ? "accept" : "decline",
                    await client.GetGrain<ISharingInvitationGrain>(a.InvitationId)
                        .AnswerAsync(proof, a.OperationId, a.Accept, ct)),
                RevokeInvitation r => ("revoke", await client.GetGrain<ISharingInvitationGrain>(r.InvitationId)
                    .RevokeAsync(proof, r.OperationId, ct)),
                _ => throw new SharingRejected(SharingFailure.Invalid)
            };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            (ex is TimeoutException or SiloUnavailableException or OrleansMessageRejectionException ||
             GrainExceptionUnwrap.Find(ex)?.Code == KoratErrorCode.DataStoreUnavailable))
        {
            throw new SharingRejected(SharingFailure.Busy);
        }
        var (action, result) = reply;
        return result.Status switch
        {
            SpaceSharingStatus.Applied or SpaceSharingStatus.Replayed
                when result.SpaceId is { Length: > 0 } spaceId && result.BindingId != Guid.Empty && Matches(command, result) =>
                new(action, spaceId, result.BindingId, result.InvitationId, result.Status == SpaceSharingStatus.Replayed),
            // A committed command with an incomplete acknowledgement is retryable
            // with the same operation ID. Never confirm or audit a partial receipt.
            SpaceSharingStatus.Applied or SpaceSharingStatus.Replayed => throw new SharingRejected(SharingFailure.Busy),
            SpaceSharingStatus.Invalid => throw new SharingRejected(SharingFailure.Invalid),
            SpaceSharingStatus.Unauthenticated => throw new SharingRejected(SharingFailure.Unauthenticated),
            SpaceSharingStatus.Conflict => throw new SharingRejected(SharingFailure.Conflict),
            SpaceSharingStatus.Busy => throw new SharingRejected(SharingFailure.Busy),
            _ => throw new SharingRejected(SharingFailure.Unavailable)
        };
    }

    // A blank route segment cannot identify a Space. Preserve the existing
    // not-found response before Orleans validates its key. Never trim a real ID.
    private static ISpaceSharingGrain Space(IClusterClient client, string spaceId) =>
        string.IsNullOrWhiteSpace(spaceId)
            ? throw new SharingRejected(SharingFailure.Unavailable)
            : client.GetGrain<ISpaceSharingGrain>(spaceId);

    // Only an exact receipt may be used for the required audit event.
    private static bool Matches(SharingOperation command, SpaceSharingResult result) => command switch
    {
        EnableSharing e => result.SpaceId == e.SpaceId && result.InvitationId is null,
        DisableSharing d => result.SpaceId == d.SpaceId && result.BindingId == d.BindingId && result.InvitationId is null,
        InviteAccount i => result.SpaceId == i.SpaceId && result.BindingId == i.BindingId &&
            result.InvitationId is { } id && id != Guid.Empty,
        AnswerInvitation a => result.InvitationId == a.InvitationId,
        RevokeInvitation r => result.InvitationId == r.InvitationId,
        _ => false
    };
}
