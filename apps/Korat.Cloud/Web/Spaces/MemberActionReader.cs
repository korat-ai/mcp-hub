using System.Text.Json;
using System.Text.Json.Serialization;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.GrainInterfaces;

namespace Korat.Cloud.Web.Spaces;

// Server-side inputs from an already authorized request. Unknown enrollment
// never inherits the service-wide compatibility row.
internal enum MemberActionEnrollment { Unknown, Compatible, Restricted }

internal sealed record MemberActionAdmission(MemberServicePin Pin, ConsumerId Consumer, string Handle,
    Guid ReceiverId, string SessionId, string ConnectionId, MemberActionEnrollment Enrollment)
{
    internal bool Matches(MemberToolWitnessKey key) =>
        Pin == key.Pin && Consumer.Value == key.ConsumerId && Handle == key.Handle && ReceiverId == key.ReceiverId &&
        SessionId == key.SessionId && ConnectionId == key.ConnectionId;

    public override string ToString() => nameof(MemberActionAdmission);
}

internal sealed record MemberActionWitness(MemberToolWorkerStamp Stamp, string SnapshotDigest)
{
    public override string ToString() => nameof(MemberActionWitness);
}

// ReadLocal must inspect the installed catalog in this turn. Neither callback
// may consult the owner review endpoint or call back into the same grain.
internal sealed record MemberActionLive(Func<MemberActionAdmission, bool> IsActive,
    Func<MemberToolWitnessKey, MemberActionWitness?> ReadLocal,
    Func<CancellationToken, Task<MemberToolWorkerStamp?>> ReadWorker)
{
    internal static readonly MemberActionLive Unavailable = new(static _ => false, static _ => null,
        static _ => Task.FromResult<MemberToolWorkerStamp?>(null));
    public override string ToString() => nameof(MemberActionLive);
}

// Capture the local state synchronously, before reading the approval. A
// fixed admission from the original reader may narrow the stored choice.
internal sealed class MemberActionBindings
{
    internal MemberActionAdmission Admission { get; }
    private readonly MemberActionLive _live;
    private readonly MemberActionAdmission _restricted;
    private readonly MemberActionLive _restrictedLive;

    internal MemberActionBindings(MemberActionAdmission admission, MemberActionLive live)
    {
        Admission = _restricted = admission;
        _live = _restrictedLive = live;
    }

    internal MemberActionBindings(MemberActionAdmission compatible, Func<MemberActionAdmission, MemberActionLive> bind)
    {
        Admission = compatible;
        _restricted = compatible with { Enrollment = MemberActionEnrollment.Restricted };
        _live = bind(Admission);
        _restrictedLive = bind(_restricted);
    }

    internal bool IsActive() => _live.IsActive(Admission) &&
        (ReferenceEquals(Admission, _restricted) || _restrictedLive.IsActive(_restricted));

    internal (MemberActionAdmission Admission, MemberActionLive Live) For(MemberActionEnrollment enrollment) =>
        enrollment switch
        {
            MemberActionEnrollment.Compatible => (Admission, _live),
            MemberActionEnrollment.Restricted => (_restricted, _restrictedLive),
            _ => throw new InvalidDataException()
        };
}

internal sealed record MemberActionCatalog(MemberActionClient Client, IReadOnlyList<JsonElement> Tools)
{
    internal static readonly MemberActionCatalog Unavailable = new(MemberActionClient.Unavailable, []);
    internal static readonly MemberActionCatalog UseServiceRoute = new(MemberActionClient.UseServiceRoute, []);
    public override string ToString() => nameof(MemberActionCatalog);
}

// Held only by a pending operation. A service-wide selection is also bound
// to its admission, exact original name and revision across waits.
internal sealed record MemberActionTicket(MemberActionAdmission Admission, MemberActionScope Scope,
    string Name, Guid Revision, MemberActionSelection? Selection, MemberToolWitnessKey? Key, MemberActionWitness? Witness)
{
    public override string ToString() => nameof(MemberActionTicket);
}

internal sealed record MemberActionCall(MemberActionClient Client, [property: JsonIgnore] MemberActionTicket? Ticket)
{
    internal static readonly MemberActionCall Unavailable = new(MemberActionClient.Unavailable, null);
    public override string ToString() => nameof(MemberActionCall);
}
