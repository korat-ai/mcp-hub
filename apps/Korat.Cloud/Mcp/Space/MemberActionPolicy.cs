using System.Text;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;

namespace Korat.Cloud.Mcp.Space;

// A trusted adapter must establish current service authority independently of
// both the stored policy and the observation. Equality alone cannot establish it.
internal sealed record MemberActionScope(MemberServicePin Pin, ConsumerId Consumer, OrganizationId Organization,
    Guid ActivationVersion, Guid PublicationId, Guid SourceRevision, Guid ExecutionBinding)
{
    internal bool IsWellFormed() =>
        Pin is { ActivationId: var activation, AccountId: var account, OwnerId: var owner } &&
        activation != Guid.Empty && account != Guid.Empty && owner != Guid.Empty && owner != account &&
        !string.IsNullOrWhiteSpace(Pin.AuthorizationId) && !string.IsNullOrWhiteSpace(Pin.ApplicationId) &&
        !string.IsNullOrWhiteSpace(Pin.ClientId) && !string.IsNullOrWhiteSpace(Pin.SpaceId) &&
        !string.IsNullOrWhiteSpace(Pin.ServerId) && !string.IsNullOrWhiteSpace(Pin.GrantId) &&
        Pin.Stamp is { Length: 64 } && Pin.Stamp.All(char.IsAsciiHexDigitUpper) &&
        Organization.Value != Guid.Empty && ActivationVersion != Guid.Empty && PublicationId != Guid.Empty &&
        SourceRevision != Guid.Empty && ExecutionBinding != Guid.Empty &&
        Consumer == SpaceMcpConsumerIdentity.DeriveOAuth(Pin.ClientId, new UserId(account), new SpaceId(Pin.SpaceId));

    public override string ToString() => nameof(MemberActionScope);
}

// The adapter must attest that Reading belongs to Scope and is still current.
internal sealed record MemberActionObservation(MemberActionScope Scope, MemberToolReading Reading)
{
    public override string ToString() => nameof(MemberActionObservation);
}

internal sealed record MemberActionRule(string Name, Guid Generation)
{
    public override string ToString() => nameof(MemberActionRule);
}

internal enum MemberActionMode { Unavailable, ServiceWide, Restricted }
internal enum MemberActionClient { Unavailable, UseServiceRoute, Selected }
internal enum MemberActionReason
{
    ServiceUnavailable, PolicyUnavailable, ScopeMismatch, InvalidName, ObservationUnavailable,
    NotSelected, DefinitionMissing, GenerationChanged, PolicyChanged, ServiceWide, Selected
}

internal sealed record MemberActionSelection(MemberActionScope Scope, string Name, Guid PolicyRevision, Guid Generation)
{
    public override string ToString() => nameof(MemberActionSelection);
}

// Only Client is for employee-facing projections. Reason is for a verified
// owner; Selection stays with the pending operation through its final recheck.
internal readonly record struct MemberActionDecision(MemberActionClient Client, MemberActionReason Reason,
    MemberActionSelection? Selection = null)
{
    public override string ToString() => Reason.ToString();
}

internal sealed class MemberActionPolicy
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly MemberActionScope? _scope;
    private readonly Guid _revision;
    private readonly MemberActionMode _mode;
    private readonly Dictionary<string, Guid> _rules;

    internal MemberActionMode Mode => _mode;

    private MemberActionPolicy(MemberActionScope? scope, Guid revision, MemberActionMode mode,
        Dictionary<string, Guid> rules) => (_scope, _revision, _mode, _rules) = (scope, revision, mode, rules);

    private static readonly MemberActionPolicy Unavailable = new(null, default, MemberActionMode.Unavailable, []);

    internal static MemberActionPolicy Compile(MemberActionScope? scope, Guid revision, MemberActionMode mode,
        IEnumerable<MemberActionRule>? rules)
    {
        if (scope is null || !scope.IsWellFormed() || revision == Guid.Empty || rules is null ||
            mode is not (MemberActionMode.ServiceWide or MemberActionMode.Restricted))
            return Unavailable;

        var byName = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var generations = new HashSet<Guid>();
        var remainingBytes = MemberToolSnapshot.MaxListingBytes;
        foreach (var rule in rules)
        {
            if (mode == MemberActionMode.ServiceWide || byName.Count >= MemberToolSnapshot.MaxTools || rule is null ||
                !AcceptName(rule.Name, ref remainingBytes) || rule.Generation == Guid.Empty ||
                !byName.TryAdd(rule.Name, rule.Generation) || !generations.Add(rule.Generation))
                return Unavailable;
        }
        return new(scope, revision, mode, byName);
    }

    // Bound all keys together. The snapshot separately validates the full
    // JSON listing. Never replace malformed UTF-16 with a different key.
    private static bool AcceptName(string? name, ref int remainingBytes)
    {
        if (name is null || name.Length > remainingBytes || string.IsNullOrWhiteSpace(name)) return false;
        try
        {
            remainingBytes -= StrictUtf8.GetByteCount(name);
            return remainingBytes >= 0;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    // Discovery supplies each original name; direct invocation supplies the
    // original name from its resolved route. Neither passes an alias or title.
    internal static MemberActionDecision Evaluate(MemberActionScope? currentService, MemberActionPolicy? policy,
        MemberActionObservation? observation, string? name)
    {
        if (currentService is null) return Deny(MemberActionReason.ServiceUnavailable);
        if (policy is null || policy._mode == MemberActionMode.Unavailable) return Deny(MemberActionReason.PolicyUnavailable);
        if (policy._scope != currentService) return Deny(MemberActionReason.ScopeMismatch);
        if (string.IsNullOrWhiteSpace(name)) return Deny(MemberActionReason.InvalidName);
        if (policy._mode == MemberActionMode.ServiceWide)
            return new(MemberActionClient.UseServiceRoute, MemberActionReason.ServiceWide);

        if (observation?.Scope != currentService || observation.Reading is not
            { Status: MemberToolStatus.Current, Revision: var revision, SnapshotId: Guid id, Snapshot: { } snapshot } ||
            revision == Guid.Empty || id == Guid.Empty)
            return Deny(MemberActionReason.ObservationUnavailable);
        if (!policy._rules.TryGetValue(name, out var selected)) return Deny(MemberActionReason.NotSelected);
        if (snapshot.GenerationOf(name) is not Guid generation) return Deny(MemberActionReason.DefinitionMissing);
        if (selected != generation) return Deny(MemberActionReason.GenerationChanged);
        return new(MemberActionClient.Selected, MemberActionReason.Selected, new(currentService, name, policy._revision, generation));
    }

    internal static MemberActionDecision Recheck(MemberActionSelection? selection, MemberActionScope? currentService,
        MemberActionPolicy? policy, MemberActionObservation? observation, string? actualName)
    {
        if (currentService is null) return Deny(MemberActionReason.ServiceUnavailable);
        if (selection is null || policy is null || policy._mode == MemberActionMode.Unavailable)
            return Deny(MemberActionReason.PolicyUnavailable);
        if (selection.Scope != currentService || policy._scope != currentService) return Deny(MemberActionReason.ScopeMismatch);
        if (!string.Equals(selection.Name, actualName, StringComparison.Ordinal)) return Deny(MemberActionReason.InvalidName);
        if (selection.PolicyRevision != policy._revision || policy._mode != MemberActionMode.Restricted)
            return Deny(MemberActionReason.PolicyChanged);

        var current = Evaluate(currentService, policy, observation, actualName);
        return current.Selection is { } fresh && selection.Generation != fresh.Generation
            ? Deny(MemberActionReason.GenerationChanged)
            : current;
    }

    private static MemberActionDecision Deny(MemberActionReason reason) => new(MemberActionClient.Unavailable, reason);
}
