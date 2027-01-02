using Korat.Persistence;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Korat.Cloud.Web.Spaces;

// Only the target of the protected choice crosses the silo boundary.
// Browser proof, protocol parameters and the pending response stay in the request.
[GenerateSerializer]
internal sealed record MemberConfirmation(
    [property: Id(0)] Guid RequestId,
    [property: Id(1)] Guid ApprovedVersion,
    [property: Id(2)] Guid AttemptId,
    [property: Id(3)] Guid AccountId,
    [property: Id(4)] Guid LoginId,
    [property: Id(5)] Guid PublicationId,
    [property: Id(6)] string ApplicationId,
    [property: Id(7)] string ApplicationVersion,
    [property: Id(8)] string ClientId,
    [property: Id(9)] string Resource,
    [property: Id(10)] string RedirectDigest,
    [property: Id(11)] bool OfflineAccess,
    [property: Id(12)] DateTimeOffset ExpiresAt)
{
    internal static MemberConfirmation From(SharingActor caller, MemberActivationCommand command)
    {
        var consent = command.Consent;
        if (consent.Request is not { } intent || consent.PublicationId is not { } publication ||
            command.RequestId == Guid.Empty || consent.ExpiresAt > caller.ProofExpiresAt)
            throw new SharingRejected(SharingFailure.Invalid);

        return new(command.RequestId, command.ApprovedVersion, consent.AttemptId, caller.Identity.User.Value,
            caller.LoginId, publication, consent.ApplicationId, consent.ApplicationVersion, consent.ClientId,
            intent.Resource, intent.RedirectDigest, intent.OfflineAccess, consent.ExpiresAt);
    }

    public override string ToString() => nameof(MemberConfirmation);
}

// A plan identifies the decision to persist. It is neither a reservation nor proof of a commit.
[GenerateSerializer]
internal sealed record MemberConfirmationPlan(
    [property: Id(0)] Guid RequestId,
    [property: Id(1)] Guid ApprovedVersion,
    [property: Id(2)] Guid AttemptId,
    [property: Id(3)] Guid RequestConsentRevision,
    [property: Id(4)] Guid DecisionRevision,
    [property: Id(5)] Guid ActivationId)
{
    public override string ToString() => nameof(MemberConfirmationPlan);
}

internal interface IMemberConfirmationGrain : IGrainWithGuidKey
{
    Task<MemberConfirmationPlan?> PrepareAsync(MemberConfirmation confirmation, CancellationToken ct);
}

internal delegate Task<MemberConfirmationPlan?> MemberConfirmationCommands(MemberConfirmation confirmation,
    CancellationToken ct);

internal static class MemberConfirmationRegistration
{
    internal static IServiceCollection AddMemberConfirmationCommands(this IServiceCollection services)
    {
        services.TryAddScoped<MemberConfirmationCommands>(sp =>
        {
            var cluster = sp.GetRequiredService<IClusterClient>();
            return (confirmation, ct) => cluster.GetGrain<IMemberConfirmationGrain>(confirmation.RequestId)
                .PrepareAsync(confirmation, ct);
        });
        return services;
    }
}
