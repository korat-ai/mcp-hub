using System.Data.Common;
using Korat.Domain;
using Korat.Domain.Organizations;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Korat.Grains;

// Shared by the non-reentrant sharing actors. The snapshot contains only the
// expected version for the store; each transaction validates current authority.
internal sealed class SharingCommandState<TVersion>(ILogger logger, string scope,
    Func<CancellationToken, Task<TVersion>> read,
    Func<SharingActor, SharingOperation, TVersion, CancellationToken, Task<SharingReceipt>> apply,
    Func<TVersion, SharingOperation, SharingReceipt, TVersion> advance) where TVersion : class
{
    // No snapshot means the result of a previous write may be unknown.
    private TVersion? _current;

    public async Task LoadAsync(CancellationToken ct)
    {
        try
        {
            _current = await read(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && IsStorageFailure(ex))
        {
            // Activation precedes the ordinary call filter. Keep database
            // details out of the activation failure sent to the client.
            logger.LogWarning("{Scope} load failed ({FailureType})", scope, ex.GetBaseException().GetType().Name);
            throw new KoratDomainException(KoratErrorCode.DataStoreUnavailable);
        }
    }

    public async Task<SpaceSharingResult> ApplyAsync(SpaceSharingCaller proof, SharingOperation command,
        CancellationToken ct)
    {
        var caller = new SharingActor(new LinkedIdentity(new(proof.AccountId), proof.Issuer, proof.Subject),
            proof.LoginId, proof.SessionId, proof.ProofExpiresAt);
        try
        {
            // A lost commit reply can leave the outcome unknown even if this
            // activation survives. Reconcile before accepting another command.
            _current ??= await read(ct);
            var receipt = await apply(caller, command, _current, ct);
            // A replay can refer to an older generation or invitation state.
            if (!receipt.Replayed) _current = advance(_current, command, receipt);
            return new(receipt.Replayed ? SpaceSharingStatus.Replayed : SpaceSharingStatus.Applied,
                receipt.BindingId, receipt.InvitationId, receipt.SpaceId);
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
            logger.LogWarning("{Scope} command unavailable ({FailureType})", scope, ex.GetBaseException().GetType().Name);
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
