using System.Data.Common;
using Korat.Cloud.Security.Audit;
using Korat.Domain;
using Korat.Domain.Organizations;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal sealed record MemberRequestSnapshot(Guid Version, Guid? ReviewedVersion, string Status)
{
    // Absence is also a snapshot. Only the transaction can decide a result,
    // and it must validate the caller before reporting an unavailable request.
    public static MemberRequestSnapshot Missing { get; } = new(Guid.Empty, null, string.Empty);

    public static MemberRequestSnapshot From(MemberServiceRequest row) =>
        new(row.Version, row.ReviewedVersion, row.Status);

    public bool Allows(string action, Guid version) => action switch
    {
        "approve" or "deny" => Status == "pending" && Version == version,
        "revoke" => Status == "approved" && Version == version,
        // The employee can still withdraw the very request an owner just approved.
        "withdraw" => Status is "pending" or "approved" && (Version == version || ReviewedVersion == version),
        _ => false
    };
}

// A single non-reentrant writer for this request. Neither the actor's memory
// nor a version from the form is evidence of current permission.
internal sealed class MemberRequestGrain(OrganizationPublications store, ILogger<MemberRequestGrain> logger)
    : Grain, IMemberRequestGrain
{
    private MemberRequestSnapshot? _current;

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        try
        {
            _current = await store.LoadRequestAsync(this.GetPrimaryKey(), cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsStorageFailure(ex))
        {
            logger.LogWarning("Request load unavailable ({FailureType})", ex.GetBaseException().GetType().Name);
            throw new KoratDomainException(KoratErrorCode.DataStoreUnavailable);
        }
        await base.OnActivateAsync(cancellationToken);
    }

    public async Task<MemberRequestResult> DecideAsync(SpaceSharingCaller caller, Guid version, string action,
        string traceId, string sourceIp, CancellationToken ct)
    {
        var id = this.GetPrimaryKey();
        var actor = new SharingActor(new LinkedIdentity(new(caller.AccountId), caller.Issuer, caller.Subject),
            caller.LoginId, caller.SessionId, caller.ProofExpiresAt);
        try
        {
            // Other transactions may expire or invalidate this request. Only
            // retry a snapshot mismatch detected before any write.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                _current ??= await store.LoadRequestAsync(id, ct);
                _current = await store.ApplyRequestAsync(actor, id, version, action, _current, (traceId, sourceIp), ct);
                if (_current != null) return new(true);
            }
            return new(false, SharingFailure.Busy);
        }
        catch (SharingRejected ex)
        {
            if (ex.Reason == SharingFailure.Busy) _current = null;
            return new(false, ex.Reason);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && IsStorageFailure(ex))
        {
            _current = null;
            logger.LogWarning("Request write unavailable ({FailureType})", ex.GetBaseException().GetType().Name);
            return new(false, SharingFailure.Busy);
        }
        catch
        {
            _current = null;
            throw;
        }
    }

    private static bool IsStorageFailure(Exception error)
    {
        if (error is AuditWriteException) return true;
        while (error is InvalidOperationException { InnerException: { } inner }) error = inner;
        return error is DbException or DbUpdateException or TimeoutException;
    }
}
