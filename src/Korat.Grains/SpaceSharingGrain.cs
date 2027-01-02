using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.Extensions.Logging;

namespace Korat.Grains;

// One non-reentrant writer per Space. Keep just the binding generation here.
// Invitation state, session validity and administrative roles can change
// outside this activation and are always checked inside the transaction.
public sealed class SpaceSharingGrain(EfOrganizationSharing store, ILogger<SpaceSharingGrain> logger)
    : Grain, ISpaceSharingGrain
{
    private SharingCommandState<SpaceBindingVersion> _commands = null!;

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        var spaceId = this.GetPrimaryKeyString();
        _commands = new(logger, "Space binding", ct => store.ReadBindingVersionAsync(spaceId, ct),
            store.ApplyBindingAsync, AdvanceVersion);
        await _commands.LoadAsync(cancellationToken);
        await base.OnActivateAsync(cancellationToken);
    }

    public Task<SpaceSharingResult> EnableAsync(SpaceSharingCaller caller, Guid operationId,
        Guid? organizationId, string? organizationName, CancellationToken cancellationToken) =>
        _commands.ApplyAsync(caller, new EnableSharing(operationId, this.GetPrimaryKeyString(), organizationId, organizationName),
            cancellationToken);

    public Task<SpaceSharingResult> DisableAsync(SpaceSharingCaller caller, Guid operationId,
        Guid organizationId, Guid bindingId, CancellationToken cancellationToken) =>
        _commands.ApplyAsync(caller, new DisableSharing(operationId, this.GetPrimaryKeyString(), organizationId, bindingId),
            cancellationToken);

    public Task<SpaceSharingResult> InviteAsync(SpaceSharingCaller caller, Guid operationId,
        Guid organizationId, Guid bindingId, Guid recipientId, CancellationToken cancellationToken) =>
        _commands.ApplyAsync(caller, new InviteAccount(operationId, this.GetPrimaryKeyString(), organizationId,
            bindingId, recipientId), cancellationToken);

    private static SpaceBindingVersion AdvanceVersion(SpaceBindingVersion current, SharingOperation command,
        SharingReceipt receipt) => command switch
    {
        EnableSharing => current with { BindingId = receipt.BindingId },
        DisableSharing => current with { BindingId = null },
        _ => current
    };
}
