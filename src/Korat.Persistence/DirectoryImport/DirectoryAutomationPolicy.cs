using Korat.Domain.Organizations;

namespace Korat.Persistence.DirectoryImport;

/// <summary>Bound by the host. The export cannot select its organization, connector or installation.</summary>
public sealed record DirectoryAutomationTarget(DirectorySource Source, Guid Installation)
{
    internal bool IsValid => Source is not null && Source.Organization.Value != Guid.Empty
        && Source.Connector != Guid.Empty && Installation != Guid.Empty;
}

public enum DirectoryAutomationState { Unavailable, NotIncluded, NotYetActive, Expired, Revoked, Enabled }

public sealed record DirectoryAutomationDecision(
    DirectoryAutomationTarget Target, DirectoryAutomationState State, DateTimeOffset ValidUntil)
{
    public DateTimeOffset ValidFrom { get; init; }
}

/// <summary>
/// Read the current trusted local agreement. Do no network I/O on the write path.
/// This checks only the commercial prerequisite for managed scheduling.
/// </summary>
public interface IDirectoryAutomationPolicy
{
    DirectoryAutomationDecision Evaluate(DirectoryAutomationTarget target);
}

/// <summary>A server-confirmed hosted subscription. Both the contract and the confirmation expire.</summary>
public sealed record HostedDirectoryAgreement(DirectoryAutomationTarget Target,
    DateTimeOffset StartsAt, DateTimeOffset EndsAt, DateTimeOffset ConfirmedAt, DateTimeOffset ConfirmedUntil,
    bool Included, bool Revoked);

public sealed class HostedDirectoryAutomationPolicy(
    Func<DirectoryAutomationTarget, HostedDirectoryAgreement?> read, TimeProvider clock) : IDirectoryAutomationPolicy
{
    public DirectoryAutomationDecision Evaluate(DirectoryAutomationTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!target.IsValid) return new(target, DirectoryAutomationState.Unavailable, default);
        var agreement = read(target);
        var now = clock.GetUtcNow();
        if (agreement is null || agreement.Target != target || agreement.ConfirmedAt == default
            || agreement.StartsAt == default || agreement.StartsAt >= agreement.EndsAt
            || agreement.ConfirmedAt > now || now >= agreement.ConfirmedUntil)
            return new(target, DirectoryAutomationState.Unavailable, default);

        var state = agreement switch
        {
            { Revoked: true } => DirectoryAutomationState.Revoked,
            { Included: false } => DirectoryAutomationState.NotIncluded,
            _ when now < agreement.StartsAt => DirectoryAutomationState.NotYetActive,
            _ when now >= agreement.EndsAt => DirectoryAutomationState.Expired,
            _ => DirectoryAutomationState.Enabled
        };
        var end = agreement.EndsAt < agreement.ConfirmedUntil ? agreement.EndsAt : agreement.ConfirmedUntil;
        return new(target, state, end)
        {
            ValidFrom = agreement.StartsAt > agreement.ConfirmedAt ? agreement.StartsAt : agreement.ConfirmedAt
        };
    }
}
