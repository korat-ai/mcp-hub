using System.Data.Common;
using Korat.Domain;
using Korat.Domain.Organizations;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Korat.Grains;

// Resolved on the silo. Neither a database context nor a callback crosses Orleans.
public delegate Task<Action> StageMemberAccessAudit(KoratDbContext db, Guid actorId, Guid organizationId,
    Guid memberId, MemberAccessChange change, CancellationToken ct);

public sealed class MemberAccessGrain(EfOrganizationSharing store, StageMemberAccessAudit stage,
    ILogger<MemberAccessGrain> logger) : Grain, IMemberAccessGrain
{
    private MemberAccessVersion? _current;

    private Task<MemberAccessVersion> LoadAsync(CancellationToken ct)
    {
        var organizationId = this.GetPrimaryKey(out var key);
        if (organizationId == Guid.Empty || !Guid.TryParseExact(key, "N", out var memberId) ||
            memberId == Guid.Empty || key != memberId.ToString("N"))
            throw new InvalidDataException("Invalid member access key.");
        return store.ReadMemberVersionAsync(organizationId, memberId, ct);
    }

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        try
        {
            _current = await LoadAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsStorageFailure(ex))
        {
            logger.LogWarning("Member access load failed ({FailureType})", ex.GetBaseException().GetType().Name);
            throw new KoratDomainException(KoratErrorCode.DataStoreUnavailable);
        }
        await base.OnActivateAsync(cancellationToken);
    }

    public async Task<SpaceSharingStatus> SetPauseAsync(SpaceSharingCaller proof, MemberAccessChange change,
        CancellationToken cancellationToken)
    {
        var caller = new SharingActor(new LinkedIdentity(new(proof.AccountId), proof.Issuer, proof.Subject),
            proof.LoginId, proof.SessionId, proof.ProofExpiresAt);
        try
        {
            // A directory update may advance this member outside the activation.
            // Reconcile at most once, and only when no write has been attempted.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var expected = _current ??= await LoadAsync(cancellationToken);
                var receipt = await store.SetMemberPauseAsync(caller, expected, change.OperationId,
                    change.Version, change.Pause, (db, ct) => stage(db, proof.AccountId, expected.OrganizationId,
                        expected.MemberId, change, ct), cancellationToken);
                // A replay carries today's reviewed state, never the old pause flag.
                _current = receipt?.Current;
                if (receipt != null)
                    return receipt.Replayed ? SpaceSharingStatus.Replayed : SpaceSharingStatus.Applied;
            }
            return SpaceSharingStatus.Busy;
        }
        catch (SharingRejected ex)
        {
            if (ex.Reason == SharingFailure.Busy) _current = null;
            return ex.Reason switch
            {
                SharingFailure.Invalid => SpaceSharingStatus.Invalid,
                SharingFailure.Unauthenticated => SpaceSharingStatus.Unauthenticated,
                SharingFailure.Conflict => SpaceSharingStatus.Conflict,
                SharingFailure.Busy => SpaceSharingStatus.Busy,
                _ => SpaceSharingStatus.Unavailable
            };
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsStorageFailure(ex))
        {
            _current = null;
            logger.LogWarning("Member access unavailable ({FailureType})", ex.GetBaseException().GetType().Name);
            return SpaceSharingStatus.Busy;
        }
        catch
        {
            // The database may have committed before the reply was lost.
            _current = null;
            throw;
        }
    }

    private static bool IsStorageFailure(Exception error)
    {
        while (error is InvalidOperationException { InnerException: { } inner }) error = inner;
        return error is DbException or DbUpdateException or TimeoutException or InvalidDataException
            or System.Text.Json.JsonException;
    }
}
