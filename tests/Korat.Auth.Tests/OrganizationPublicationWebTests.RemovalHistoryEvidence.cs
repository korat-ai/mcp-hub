using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore.Models;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData("candidate")]
    [InlineData("consent")]
    [InlineData("registration")]
    [InlineData("client-name")]
    public Task RemovalHistoryKeepsAnAttributableIssuanceWhenDisplayOrReviewEvidenceChanges(string changed) =>
        WithRegisteredEntryAsync(async (writer, reader, _, _) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(reader, "employee");
            using var browser = ConsentBrowser(reader, employee);
            using var exchange = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var source = await AddSourceAsync(writer, space.SpaceId);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
            var activation = await IssueOwnerTransactionActivationAsync(reader, owner, employee, browser, exchange, publication);
            await CloseRegisteredAssignmentAsync(owner, assignment);
            var before = await IssuedRemovalReadAsync<IssuedRemovalDetail>(owner, space, assignment);
            var row = Assert.Single(before.Items);
            Assert.Equal("pending", before.Summary.Status);
            Assert.NotNull(row.ClientName);
            Assert.NotNull(row.ServiceName);
            await using var db = Database(reader);
            var original = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == activation.Id);
            var apps = db.Set<OpenIddictEntityFrameworkCoreApplication>().Where(a => a.ClientId == ConsentClientId);
            switch (changed)
            {
                case "candidate":
                    Assert.Equal(1, await db.Set<OrganizationPublication>().Where(p => p.Id == publication)
                        .ExecuteUpdateAsync(s => s.SetProperty(p => p.CandidateId, Guid.NewGuid())));
                    break;
                case "consent":
                    Assert.Equal(1, await db.Set<MemberConsentDecision>().Where(c => c.Revision == original.ConsentRevision)
                        .ExecuteUpdateAsync(s => s.SetProperty(c => c.CandidateId, Guid.NewGuid())));
                    break;
                case "registration":
                    var properties = await apps.AsNoTracking().Select(a => a.Properties).SingleAsync();
                    Assert.Equal(1, await apps.ExecuteUpdateAsync(s => s.SetProperty(a => a.Properties, """{"changed":true}""")));
                    Assert.Equal(1, await apps.ExecuteUpdateAsync(s => s.SetProperty(a => a.Properties, properties)
                        .SetProperty(a => a.DisplayName, "Different registration")));
                    Assert.NotNull((await db.Set<MemberServiceRequest>().SingleAsync()).RegistrationInvalidatedAt);
                    break;
                case "client-name":
                    Assert.Equal(1, await apps.ExecuteUpdateAsync(s => s.SetProperty(a => a.DisplayName, ConsentClientId)));
                    break;
            }
            var detail = await IssuedRemovalReadAsync<IssuedRemovalDetail>(owner, space, assignment);
            Assert.Equal(1, detail.Summary.IssuanceCount);
            Assert.Equal(1, detail.Summary.ServiceCount);
            Assert.Equal(detail.Summary, Assert.Single((await IssuedRemovalReadAsync<IssuedRemovalList>(owner, space)).Items));
            var entry = Assert.Single(detail.Items);
            if (changed is "candidate" or "consent")
            {
                Assert.Equal("incomplete", detail.Summary.Status);
                Assert.Null(detail.Summary.CompletedAt);
                Assert.Equal(new IssuedRemovalEntry(null, null, original.IssuedAt, "incomplete", null, null, "history"), entry);
            }
            else
            {
                Assert.Equal(before.Summary, detail.Summary);
                Assert.Equal(row with { ClientName = null }, entry);
            }
        });
}
