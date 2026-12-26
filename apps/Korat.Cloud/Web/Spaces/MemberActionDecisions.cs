using System.Security.Cryptography;
using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using static Korat.Persistence.SharingFailure;

namespace Korat.Cloud.Web.Spaces;

// Internal repository contracts. Never project the basis, snapshot, selection
// or stored rules onto the wire. Only the caller can establish service authority.
internal sealed record MemberActionBasis(MemberActionScope Scope, Guid PolicyRevision,
    MemberToolWitnessKey Witness, Guid ExecutionId, Guid ChangeVersion, string SnapshotDigest)
{
    public override string ToString() => nameof(MemberActionBasis);
}

internal sealed record MemberActionReview(MemberActionBasis Basis, MemberActionObservation Observation,
    MemberActionPolicy Policy, MemberActionEnrollment Enrollment)
{
    internal MemberActionMode Mode => Policy.Mode;
    public override string ToString() => nameof(MemberActionReview);
}

internal sealed record MemberActionSaved(Guid Revision, bool Replayed)
{
    public override string ToString() => nameof(MemberActionSaved);
}

internal sealed record MemberActionChange(MemberActionBasis Expected, Guid OperationId,
    MemberActionMode Mode, IReadOnlyList<MemberActionRule> Rules)
{
    public override string ToString() => nameof(MemberActionChange);
}

// Freeze the complete decision before the first database or witness wait.
// A retry is for this owner login, exact evidence and canonical set of choices.
internal sealed class MemberActionEdit
{
    internal MemberActionBasis Expected { get; }
    internal Guid OperationId { get; }
    internal MemberActionRules Choices { get; }
    internal string Fingerprint { get; }

    internal MemberActionEdit(SharingActor caller, MemberActionChange change)
    {
        if (change is not { Expected: { Scope: { } scope, Witness: { } witness } basis } ||
            change.OperationId == Guid.Empty || basis.PolicyRevision == Guid.Empty ||
            basis.ExecutionId == Guid.Empty || basis.ChangeVersion == Guid.Empty ||
            basis.SnapshotDigest is not { Length: 64 } || !basis.SnapshotDigest.All(char.IsAsciiHexDigitUpper) ||
            !scope.IsWellFormed() || witness.Pin != scope.Pin || witness.ConsumerId != scope.Consumer.Value ||
            MemberActionRules.Create(scope, change.Mode, change.Rules) is not { } choices)
            throw new SharingRejected(Invalid);
        Expected = basis;
        OperationId = change.OperationId;
        Choices = choices;
        var payload = choices.Encode();
        Fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = 1, caller.LoginId, basis, mode = choices.Mode.ToString(),
            selection = payload is null ? null : Convert.ToHexString(SHA256.HashData(payload))
        })));
    }

    internal MemberActionSaved Replayed(MemberActionDecisionReceipt receipt)
    {
        if (receipt.Fingerprint != Fingerprint || receipt.ActivationId != Expected.Scope.Pin.ActivationId ||
            receipt.GrantId != Expected.Scope.Pin.GrantId || receipt.PreviousRevision != Expected.PolicyRevision ||
            receipt.Revision == Guid.Empty) throw new SharingRejected(Conflict);
        return new(receipt.Revision, true);
    }

    public override string ToString() => nameof(MemberActionEdit);
}
