using System.Data.Common;
using Korat.Domain;
using Korat.Domain.Organizations;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Korat.Grains;

// One non-reentrant writer per Space. Keep just the binding generation here.
// Invitation state, session validity and administrative roles can change
// outside this activation and are always checked inside the transaction.
public sealed class SpaceSharingGrain(EfOrganizationSharing store, ILogger<SpaceSharingGrain> logger)
    : Grain, ISpaceSharingGrain
{
    // No snapshot means the result of a previous write may be unknown.
    // A known detached Space has a snapshot with a null BindingId.
    private SpaceBindingVersion? _current;

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        try
        {
            _current = await store.ReadBindingVersionAsync(this.GetPrimaryKeyString(), cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsStorageFailure(ex))
        {
            // Activation precedes the ordinary call filter. Keep database
            // details out of the activation failure sent to the client.
            logger.LogWarning("Space binding load failed ({FailureType})", ex.GetBaseException().GetType().Name);
            throw new KoratDomainException(KoratErrorCode.DataStoreUnavailable);
        }
        await base.OnActivateAsync(cancellationToken);
    }

    public Task<SpaceSharingResult> EnableAsync(SpaceSharingCaller caller, Guid operationId,
        Guid? organizationId, string? organizationName, CancellationToken cancellationToken) =>
        ApplyAsync(caller, new EnableSharing(operationId, this.GetPrimaryKeyString(), organizationId, organizationName),
            cancellationToken);

    public Task<SpaceSharingResult> DisableAsync(SpaceSharingCaller caller, Guid operationId,
        Guid organizationId, Guid bindingId, CancellationToken cancellationToken) =>
        ApplyAsync(caller, new DisableSharing(operationId, this.GetPrimaryKeyString(), organizationId, bindingId),
            cancellationToken);

    private async Task<SpaceSharingResult> ApplyAsync(SpaceSharingCaller proof, SharingOperation command,
        CancellationToken ct)
    {
        var caller = new SharingActor(new LinkedIdentity(new(proof.AccountId), proof.Issuer, proof.Subject),
            proof.LoginId, proof.SessionId, proof.ProofExpiresAt);
        try
        {
            // A lost commit reply can leave the outcome unknown even if this
            // activation survives. Reconcile before accepting another command.
            _current ??= await store.ReadBindingVersionAsync(this.GetPrimaryKeyString(), ct);
            var receipt = await store.ApplyBindingAsync(caller, command, _current, ct);
            // A replay can refer to an older, already detached generation.
            if (receipt.Replayed) return new(SpaceSharingStatus.Replayed, receipt.BindingId);
            _current = _current with { BindingId = command is EnableSharing ? receipt.BindingId : null };
            return new(SpaceSharingStatus.Applied, receipt.BindingId);
        }
        catch (SharingRejected ex)
        {
            if (ex.Reason == SharingFailure.Busy) _current = null;
            return new(ex.Reason switch
            {
                SharingFailure.Invalid => SpaceSharingStatus.Invalid,
                SharingFailure.Unauthenticated => SpaceSharingStatus.Unauthenticated,
                SharingFailure.Conflict => SpaceSharingStatus.Conflict,
                SharingFailure.Busy => SpaceSharingStatus.Busy,
                _ => SpaceSharingStatus.Unavailable
            });
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && IsStorageFailure(ex))
        {
            _current = null;
            logger.LogWarning("Space binding command unavailable ({FailureType})", ex.GetBaseException().GetType().Name);
            return new(SpaceSharingStatus.Busy);
        }
        catch
        {
            _current = null;
            throw;
        }
    }

    private static bool IsStorageFailure(Exception error)
    {
        // EF can wrap a transient database error even without a retry policy.
        while (error is InvalidOperationException { InnerException: { } inner }) error = inner;
        return error is DbException or DbUpdateException or TimeoutException;
    }
}
