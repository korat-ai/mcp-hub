using System.Data.Common;
using Korat.Domain;
using Korat.Domain.Organizations;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal sealed class PublicationAssignmentGrain(OrganizationPublications store, ILogger<PublicationAssignmentGrain> logger)
    : PublicationWriterGrain(store, logger), IPublicationAssignmentGrain
{
    protected override Task<PublicationStamp> ReadAsync(CancellationToken ct) =>
        Store.LoadAssignmentAsync(this.GetPrimaryKey(), ct);

    public Task<SpaceSharingStatus> AssignAsync(PublicationCall call, AssignPublication request, CancellationToken ct) =>
        request.BindingId == this.GetPrimaryKey() && request.AccountId == call.Caller.AccountId &&
        request.OperationId == call.OperationId
            ? WriteAsync(call, "assign", null, request, ct)
            : Task.FromResult(SpaceSharingStatus.Invalid);
}

internal sealed class PublicationGrain(OrganizationPublications store, ILogger<PublicationGrain> logger)
    : PublicationWriterGrain(store, logger), IPublicationGrain
{
    protected override Task<PublicationStamp> ReadAsync(CancellationToken ct) =>
        Store.LoadReviewAsync(this.GetPrimaryKey(), ct);

    public Task<SpaceSharingStatus> SubmitAsync(PublicationCall call, CancellationToken ct) =>
        WriteAsync(call, "submit", this.GetPrimaryKey(), null, ct);

    public Task<SpaceSharingStatus> ApproveAsync(PublicationCall call, CancellationToken ct) =>
        WriteAsync(call, "approve", this.GetPrimaryKey(), null, ct);

    public Task<SpaceSharingStatus> RejectAsync(PublicationCall call, CancellationToken ct) =>
        WriteAsync(call, "reject", this.GetPrimaryKey(), null, ct);

    public Task<SpaceSharingStatus> WithdrawAsync(PublicationCall call, CancellationToken ct) =>
        WriteAsync(call, "withdraw", this.GetPrimaryKey(), null, ct);
}

// Both writers are non-reentrant. The binding scopes creation; every existing
// publication has an independent writer. A snapshot never authorizes a change.
internal abstract class PublicationWriterGrain(OrganizationPublications store, ILogger logger) : Grain
{
    protected OrganizationPublications Store { get; } = store;
    private PublicationStamp? _current;

    protected abstract Task<PublicationStamp> ReadAsync(CancellationToken ct);

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        try
        {
            _current = await ReadAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsStorageFailure(ex))
        {
            logger.LogWarning("Publication load failed ({FailureType})", ex.GetBaseException().GetType().Name);
            throw new KoratDomainException(KoratErrorCode.DataStoreUnavailable);
        }
        await base.OnActivateAsync(cancellationToken);
    }

    protected async Task<SpaceSharingStatus> WriteAsync(PublicationCall call, string action, Guid? id,
        AssignPublication? request, CancellationToken ct)
    {
        var proof = call.Caller;
        var caller = new SharingActor(new LinkedIdentity(new(proof.AccountId), proof.Issuer, proof.Subject),
            proof.LoginId, proof.SessionId, proof.ProofExpiresAt);
        try
        {
            // A separate identity change can invalidate a publication even
            // without advancing its version. Re-read on pre-write drift only.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                _current ??= await ReadAsync(ct);
                var receipt = await Store.ApplyAsync(caller, call.OperationId, action, id, request, _current,
                    (call.TraceId, call.SourceIp), ct);
                if (receipt != null)
                {
                    if (receipt.Replayed) return SpaceSharingStatus.Replayed;
                    _current = receipt.Current;
                    return SpaceSharingStatus.Applied;
                }
                _current = null;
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
        catch (Exception ex) when (!ct.IsCancellationRequested && IsStorageFailure(ex))
        {
            _current = null;
            logger.LogWarning("Publication write unavailable ({FailureType})", ex.GetBaseException().GetType().Name);
            return SpaceSharingStatus.Busy;
        }
        catch
        {
            _current = null;
            throw;
        }
    }

    private static bool IsStorageFailure(Exception error)
    {
        while (error is InvalidOperationException { InnerException: { } inner }) error = inner;
        return error is DbException or DbUpdateException or TimeoutException;
    }
}
