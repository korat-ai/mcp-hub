using System.Collections.Immutable;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Entities;
using Korat.Domain.Organizations;

namespace Korat.Cloud.Mcp.Space;

// These are trusted, server-resolved inputs. Never accept a view, assignment,
// consent or approval from the calling application. A view is per operation.
internal sealed record MemberClient(OrganizationSession Session, SpaceId Space, string Application)
{
    public ConsumerId Consumer => SpaceMcpConsumerIdentity.DeriveOAuth(Application, Session.User, Space);
}

internal sealed record ClientConsent(MemberClient Client, Guid Revision, DateTimeOffset ExpiresAt);

// Each assignment has a new, never recycled ID, including after an edit.
// The control plane restricts assignments to one service within one Space.
internal abstract record ServiceAudience;
internal sealed record AssignedAccount(UserId Account, long MembershipGeneration) : ServiceAudience;
internal sealed record AssignedGroup(Guid Group) : ServiceAudience;
internal sealed record AssignedDepartment(Guid Department) : ServiceAudience;

internal sealed record SharedService(OrganizationId Organization, SpaceId Space, McpServerId Server);
internal sealed record ServiceAssignment(Guid Id, SharedService Service, ServiceAudience Audience, DateTimeOffset ExpiresAt);
internal sealed record ReviewedPublication(SharedService Service, Guid Revision, string ApprovedDigest);
internal sealed record AssignmentPath(Guid Id, ServiceAudience Audience, long Generation, DateTimeOffset ExpiresAt);

// Stored alongside the existing grant after the trusted access manager approves it.
// A new path never silently enlarges a grant. A removed and recreated edge
// always has a different generation, even when its directory group ID is reused.
internal sealed record MemberGrantBinding(
    GrantId Grant, MemberClient Client, Guid ConsentRevision, ReviewedPublication Publication,
    ImmutableHashSet<AssignmentPath> ApprovedPaths);

internal sealed record ServicePolicyView(
    McpServer Server, ReviewedPublication? Review, bool Online, ImmutableArray<ServiceAssignment> Assignments,
    ClientConsent? Consent, Grant? Grant, MemberGrantBinding? Binding);

internal enum ServiceVisibility { Hidden, Requestable, Granted }

// A delivery must still have the same approval. A newly issued grant for the
// same deterministic OAuth consumer cannot receive an earlier in-flight result.
internal sealed record DeliveryApproval(GrantId Grant, MemberClient Client, Guid ConsentRevision, ReviewedPublication Publication);

internal readonly record struct ServiceDecision(ServiceVisibility Visibility, bool Online, DeliveryApproval? Approval)
{
    public bool MayDispatch => Visibility == ServiceVisibility.Granted && Online && Approval is not null;
    public bool MayDeliver(DeliveryApproval dispatched) => MayDispatch && Approval == dispatched;
}

/// <summary>
/// Additional gate for reviewed services in organization Spaces. Requires
/// fresh directory and policy reads for discovery, dispatch and delivery.
/// The existing OAuth audience, scope, grant, admission and per-tool rules
/// remain mandatory. Personal Spaces never enter this policy.
/// </summary>
internal sealed class SharedServiceAccess(IOrganizationMembershipReader directory, TimeProvider clock)
{
    public async Task<ServiceDecision> EvaluateAsync(MemberClient client, ServicePolicyView view,
        CancellationToken ct = default)
    {
        var current = await ReadAsync(client, view, ct);
        if (current is null) return default;
        var (review, paths, now) = current.Value;
        var request = new ServiceDecision(ServiceVisibility.Requestable, view.Online, null);
        if (!MatchesConsentAndGrant(client, view, review, now)) return request;

        var binding = view.Binding;
        if (binding is null || binding.Client != client || binding.Grant != view.Grant!.Id ||
            binding.Publication != review || binding.ConsentRevision != view.Consent!.Revision ||
            binding.ApprovedPaths is null || !paths.Overlaps(binding.ApprovedPaths))
            return request;

        return new(ServiceVisibility.Granted, view.Online,
            new DeliveryApproval(binding.Grant, client, binding.ConsentRevision, review));
    }

    // Only the trusted grant-writing operation may capture eligibility.
    // Do not call this method to fill in a missing binding during access.
    public async Task<MemberGrantBinding?> CaptureApprovalAsync(MemberClient client, ServicePolicyView view,
        CancellationToken ct = default)
    {
        var current = await ReadAsync(client, view, ct);
        if (current is not { } eligible || view.Binding is not null ||
            !MatchesConsentAndGrant(client, view, eligible.Review, eligible.Now)) return null;
        return new(view.Grant!.Id, client, view.Consent!.Revision, eligible.Review, eligible.Paths);
    }

    // Catalog eligibility precedes client selection and cannot authorize execution.
    public async Task<bool> MayRequestAsync(OrganizationSession session, SpaceId space,
        ServicePolicyView view, CancellationToken ct = default) =>
        await ReadAsync(session, space, view, ct) is not null;

    private async Task<(ReviewedPublication Review, ImmutableHashSet<AssignmentPath> Paths, DateTimeOffset Now)?> ReadAsync(
        MemberClient client, ServicePolicyView view, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(client.Application)
            ? null
            : await ReadAsync(client.Session, client.Space, view, ct);

    private async Task<(ReviewedPublication Review, ImmutableHashSet<AssignmentPath> Paths, DateTimeOffset Now)?> ReadAsync(
        OrganizationSession session, SpaceId space, ServicePolicyView view, CancellationToken ct)
    {
        if (session.Organization.Value == Guid.Empty || session.User.Value == Guid.Empty ||
            session.Generation <= 0 ||
            string.IsNullOrWhiteSpace(space.Value) || string.IsNullOrWhiteSpace(view.Server.Id.Value) ||
            view.Server.SpaceId != space || view.Server.Status != McpServerStatus.Published ||
            !view.Server.IsAsserted || view.Assignments.IsDefaultOrEmpty ||
            view.Review is not { } review || review.Revision == Guid.Empty ||
            review.Service != new SharedService(session.Organization, space, view.Server.Id) ||
            review.ApprovedDigest != McpServerDefinition.Digest(view.Server))
            return null;

        var member = await directory.ResolveAsync(session, ct);
        ct.ThrowIfCancellationRequested();
        if (member is not { IsActive: true } || member.Identity.User != session.User ||
            member.Generation != session.Generation)
            return null;

        var now = clock.GetUtcNow();
        var paths = ImmutableHashSet.CreateBuilder<AssignmentPath>();
        var ids = new HashSet<Guid>();
        foreach (var assignment in view.Assignments)
        {
            if (assignment.Service != review.Service || assignment.Id == Guid.Empty || !ids.Add(assignment.Id))
                return null;
            if (assignment.ExpiresAt <= now) continue;
            var generation = assignment.Audience switch
            {
                AssignedAccount a when a.Account == session.User &&
                    a.MembershipGeneration == member.Generation => member.Generation,
                AssignedGroup g when g.Group != Guid.Empty => member.GroupGenerations.GetValueOrDefault(g.Group),
                AssignedDepartment d when d.Department != Guid.Empty && d.Department == member.Department
                    => member.DepartmentGeneration,
                _ => 0
            };
            if (generation > 0)
                paths.Add(new(assignment.Id, assignment.Audience, generation, assignment.ExpiresAt));
        }
        return paths.Count == 0 ? null : (review, paths.ToImmutable(), now);
    }

    private static bool MatchesConsentAndGrant(MemberClient client, ServicePolicyView view,
        ReviewedPublication review, DateTimeOffset now) =>
        view.Consent is { } consent && consent.Revision != Guid.Empty &&
        consent.Client == client && consent.ExpiresAt > now &&
        view.Grant is { Status: GrantStatus.Active, RevokedAt: null } grant &&
        !string.IsNullOrWhiteSpace(grant.Id.Value) && grant.ApprovedByUserId.Value != Guid.Empty &&
        grant.SpaceId == client.Space && grant.McpServerId == review.Service.Server &&
        grant.ConsumerId == client.Consumer && grant.ApprovedDefinitionDigest == review.ApprovedDigest;
}
