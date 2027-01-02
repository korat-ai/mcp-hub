using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    private sealed record PublicationReplacement
    {
        public Guid RequestId { get; init; }
        public Guid ActivationId { get; init; }
    }

    // Issuance locks the approved publication. Its unique live slot must be freed
    // before reassignment. Match the committed withdrawal to the exact version
    // instead of ordering timestamps from three different web hosts.
    private static IQueryable<PublicationReplacement> WithdrawnPublicationReplacements(
        KoratDbContext db, DateTimeOffset now) =>
        from next in db.Set<MemberServiceRequest>().AsNoTracking()
        join current in db.Set<OrganizationPublication>() on next.PublicationId equals current.Id
        join previous in db.Set<MemberServiceRequest>() on next.AssignmentId equals previous.AssignmentId
        join activation in db.Set<MemberActivation>() on previous.Id equals activation.RequestId
        join publication in db.Set<OrganizationPublication>() on previous.PublicationId equals publication.Id
        join withdrawal in db.Set<OrganizationPublicationChange>()
            on new { PublicationId = publication.Id, publication.Version }
            equals new { withdrawal.PublicationId, withdrawal.Version }
        where previous.Id != next.Id && previous.PublicationId != next.PublicationId &&
            previous.MemberGeneration == next.MemberGeneration &&
            previous.EmployeeId == next.EmployeeId && previous.EmployeeLoginId == next.EmployeeLoginId &&
            previous.OrganizationId == next.OrganizationId && previous.BindingId == next.BindingId &&
            previous.SpaceId == next.SpaceId && previous.ServerId == next.ServerId &&
            previous.OwnerId == next.OwnerId && previous.OwnerLoginId == next.OwnerLoginId &&
            previous.OwnerGeneration == next.OwnerGeneration && previous.AdministrationEpoch == next.AdministrationEpoch &&
            previous.ApplicationId == next.ApplicationId && previous.ClientId == next.ClientId &&
            previous.Status == "approved" && previous.WithdrawnAt == null &&
            previous.DecidedBy == previous.OwnerId && previous.DecidedAt >= previous.SubmittedAt &&
            previous.DecidedAt <= activation.IssuedAt && activation.IssuedAt <= now &&
            activation.ApprovedVersion == previous.Version && activation.RevokedAt == null &&
            activation.AccountId == previous.EmployeeId && activation.AssignmentId == previous.AssignmentId &&
            activation.MemberGeneration == previous.MemberGeneration &&
            (activation.ExpiresAt == MemberActivation.UntilRevoked || activation.ExpiresAt == previous.ExpiresAt) &&
            activation.IssuedAt < activation.ExpiresAt && activation.IssuedAt < activation.PathExpiresAt &&
            publication.BindingId == previous.BindingId && publication.ServerId == previous.ServerId &&
            publication.RecipientId == previous.EmployeeId && publication.RecipientAssignmentId == previous.AssignmentId &&
            publication.RecipientGeneration == previous.MemberGeneration && publication.CandidateId == previous.CandidateId &&
            publication.SourceRevision == previous.SourceRevision && publication.DefinitionDigest == previous.DefinitionDigest &&
            publication.ExecutionBinding == previous.ExecutionBinding && publication.Mode == previous.Mode &&
            publication.PublisherId == previous.PublisherId && publication.PublisherAssignmentId == previous.PublisherAssignmentId &&
            publication.PublisherPermissionId == previous.PublisherPermissionId && publication.PublisherGeneration == previous.PublisherGeneration &&
            publication.ReviewerId == previous.ReviewerId && publication.ReviewerAssignmentId == previous.ReviewerAssignmentId &&
            publication.ReviewerPermissionId == previous.ReviewerPermissionId && publication.ReviewerGeneration == previous.ReviewerGeneration &&
            publication.Approved == true && publication.AssignedAt <= publication.SubmittedAt &&
            publication.SubmittedAt <= publication.DecidedAt && publication.DecidedAt <= previous.SubmittedAt &&
            publication.WithdrawnAt != null && withdrawal.Action == "withdraw" &&
            current.BindingId == next.BindingId && current.ServerId == next.ServerId &&
            current.RecipientId == next.EmployeeId && current.RecipientAssignmentId == next.AssignmentId &&
            current.RecipientGeneration == next.MemberGeneration && current.CandidateId == next.CandidateId &&
            current.SourceRevision == next.SourceRevision && current.DefinitionDigest == next.DefinitionDigest &&
            current.Approved == true && current.WithdrawnAt == null && current.InvalidatedAt == null &&
            current.AssignedAt <= current.SubmittedAt && current.SubmittedAt <= current.DecidedAt &&
            current.DecidedAt <= next.SubmittedAt && next.SubmittedAt <= next.DecidedAt &&
            next.Status == "approved" && next.WithdrawnAt == null && next.DecidedBy == next.OwnerId &&
            next.DecidedAt <= now && next.ExpiresAt > now
        select new PublicationReplacement { RequestId = next.Id, ActivationId = activation.Id };
}
