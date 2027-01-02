using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.Extensions.Logging;

namespace Korat.Grains;

// One non-reentrant writer per invitation. The store validates the binding,
// invitation and current caller authority on every command.
public sealed class SharingInvitationGrain(EfOrganizationSharing store, ILogger<SharingInvitationGrain> logger)
    : Grain, ISharingInvitationGrain
{
    private SharingCommandState<SharingInvitationVersion> _commands = null!;

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        var invitationId = this.GetPrimaryKey();
        _commands = new(logger, "Sharing invitation", ct => store.ReadInvitationVersionAsync(invitationId, ct),
            store.ApplyInvitationAsync, AdvanceVersion);
        await _commands.LoadAsync(cancellationToken);
        await base.OnActivateAsync(cancellationToken);
    }

    public Task<SpaceSharingResult> AnswerAsync(SpaceSharingCaller caller, Guid operationId, bool accept,
        CancellationToken cancellationToken) =>
        _commands.ApplyAsync(caller, new AnswerInvitation(operationId, this.GetPrimaryKey(), accept), cancellationToken);

    public Task<SpaceSharingResult> RevokeAsync(SpaceSharingCaller caller, Guid operationId,
        CancellationToken cancellationToken) =>
        _commands.ApplyAsync(caller, new RevokeInvitation(operationId, this.GetPrimaryKey()), cancellationToken);

    private static SharingInvitationVersion AdvanceVersion(SharingInvitationVersion current, SharingOperation command,
        SharingReceipt receipt) => command switch
    {
        AnswerInvitation { Accept: true } => current with { Accepted = true },
        AnswerInvitation { Accept: false } or RevokeInvitation => current with { Closed = true },
        _ => current
    };
}
