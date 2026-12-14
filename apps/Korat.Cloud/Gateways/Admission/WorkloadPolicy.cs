using System.Collections.Immutable;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;

namespace Korat.Cloud.Gateways.Admission;

internal enum WorkloadTraffic { Internal = 1, CustomerFacing = 2 }

// Trusted adapter inputs only. No wire binding, raw credentials, employee session fallback,
// traffic class or upstream principal selected by the requester.
internal sealed record VerifiedWorkload(
    OrganizationId Organization, SpaceId Space, Guid Workload, long CredentialGeneration,
    string Audience, ConsumerId Consumer, Guid? Customer, UserId? DelegatedUser);

internal sealed record WorkloadRegistration(
    OrganizationId Organization, SpaceId Space, Guid Workload, long CredentialGeneration,
    string Audience, UserId Owner, WorkloadTraffic Traffic);

internal sealed record WorkloadRoute(VerifiedWorkload Caller, McpServerId Service, long ServiceRevision);

internal sealed record WorkloadGrant(
    WorkloadRoute Route, GrantId Id, long Generation, Guid Binding, Guid UpstreamPrincipal);

// Use the entire key for backend state, including discovery, subscriptions and cached results.
// A policy read has a global watermark. The grant generation fences changes to this route only.
internal sealed record WorkloadPartition(long PolicyRevision, WorkloadRegistration Registration, WorkloadGrant Grant);

internal sealed record WorkloadPolicy(
    OrganizationId Organization, long Revision,
    ImmutableArray<WorkloadRegistration> Registrations, ImmutableArray<WorkloadGrant> Grants)
{
    // Materialize an exact lookup. Multiple possible effective bindings for the same caller
    // and target are ambiguous even if either grant alone would authorize the operation.
    public Dictionary<WorkloadRoute, WorkloadPartition>? Index()
    {
        if (Organization.Value == Guid.Empty || Revision <= 0 || Registrations.IsDefault || Grants.IsDefault)
            return null;

        var registrations = new Dictionary<Guid, WorkloadRegistration>();
        foreach (var registration in Registrations)
        {
            if (registration is null || registration.Organization != Organization
                || registration.Workload == Guid.Empty || registration.Owner.Value == Guid.Empty
                || registration.CredentialGeneration <= 0 || !Valid(registration.Space.Value)
                || !Valid(registration.Audience) || !Enum.IsDefined(registration.Traffic)
                || !registrations.TryAdd(registration.Workload, registration))
                return null;
        }

        var routes = new Dictionary<WorkloadRoute, WorkloadPartition>();
        var ids = new HashSet<GrantId>();
        // No shared service accounts in this slice. A binding and its effective identity
        // must each belong to a single workload/customer/delegation boundary.
        var principals = new Dictionary<Guid, VerifiedWorkload>();
        var bindings = new Dictionary<Guid, VerifiedWorkload>();
        foreach (var grant in Grants)
        {
            if (grant?.Route?.Caller is not { } caller || !Valid(grant.Route.Service.Value)
                || grant.Route.ServiceRevision <= 0 || !Valid(grant.Id.Value) || !ids.Add(grant.Id)
                || grant.Generation <= 0 || grant.Binding == Guid.Empty || grant.UpstreamPrincipal == Guid.Empty
                || !registrations.TryGetValue(caller.Workload, out var registration)
                || caller.Organization != Organization || caller.Space != registration.Space
                || caller.CredentialGeneration != registration.CredentialGeneration
                || caller.Audience != registration.Audience || !Valid(caller.Consumer.Value)
                || caller.Customer == Guid.Empty || caller.DelegatedUser?.Value == Guid.Empty
                || caller.Customer.HasValue != (registration.Traffic == WorkloadTraffic.CustomerFacing)
                || !Unique(principals, grant.UpstreamPrincipal, caller) || !Unique(bindings, grant.Binding, caller)
                || !routes.TryAdd(grant.Route, new(Revision, registration, grant)))
                return null;
        }
        return routes;

        static bool Unique(Dictionary<Guid, VerifiedWorkload> index, Guid id, VerifiedWorkload caller) =>
            index.TryAdd(id, caller) || index[id] == caller;
    }

    private static bool Valid(string? value) => !string.IsNullOrWhiteSpace(value) && value == value.Trim();
}
