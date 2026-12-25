using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RegisteredEntryRecoveryRequiresOriginalAssignmentClosureEvidence(bool wrongRecipientLogin) =>
        WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var member = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, member);
            using var client = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var organization = space.OrganizationId!.Value;
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, member);
            var source = await AddSourceAsync(writer, space.SpaceId, name: AdmissionSourceName);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
            var approval = await RequestRenewalApprovalAsync(browser, owner, member, publication, offline: true);
            var tokens = await ExchangeRenewalCodeAsync(client, await ConfirmRenewalAsync(browser, approval));
            AssertRenewalSuccess(tokens, offline: true);
            var binding = await ValidateRenewalMemberAsync(reader, tokens.Access!, approval, accessOffline: true);
            var principal = await AssertMemberEntryAsync(reader, tokens.Access!, binding, owner.Id);
            var original = await RegisteredOwnerRecoveryOpeningAsync(reader, principal, clock,
                () => CloseRegisteredAssignmentAsync(owner, assignment));
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = budget.Token;
            var (_, unopenedId) = await ReserveSessionOrderAsync(original, ct);

            await using (var arrange = Database(reader))
            {
                if (wrongRecipientLogin)
                {
                    await CloseRegisteredAssignmentAsync(owner, assignment);
                    Assert.Equal(1, await arrange.Database.ExecuteSqlAsync($"""
                        UPDATE "OrganizationSpaceInvitations" SET "RecipientLoginId" = {Guid.NewGuid()}
                        WHERE "Id" = {assignment} AND "ClosedAt" IS NOT NULL
                        """, ct));
                }
                else
                {
                    // A stale or misdirected work row cannot authorize a close while the assignment is open.
                    arrange.Add(new MemberInvalidationSchedule { OrganizationId = organization, DueAt = DateTimeOffset.UnixEpoch });
                    arrange.Add(new MemberInvalidationProgress
                    {
                        OrganizationId = organization, ActivationId = original.Pin.ActivationId, DueAt = DateTimeOffset.UnixEpoch
                    });
                    await arrange.SaveChangesAsync(ct);
                }
            }

            await using var committed = Database(reader);
            var closed = await committed.Database.SqlQuery<bool>($"""
                SELECT "ClosedAt" IS NOT NULL AS "Value" FROM "OrganizationSpaceInvitations"
                WHERE "Id" = {assignment} AND "AcceptedAt" IS NOT NULL
                """).SingleAsync(ct);
            Assert.Equal(wrongRecipientLogin, closed);
            var queued = await committed.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync(ct);
            Assert.Equal(original.Pin.ActivationId, queued.ActivationId);
            if (!wrongRecipientLogin) Assert.True(await principal.CanDeliverAsync(ct));

            var recovery = new MemberOpeningRecovery(original.Databases);
            Assert.Null(await recovery.ReadAsync(organization, original.Pin.ActivationId, original.Pin.GrantId, ct: ct));
            var contacts = 0;
            T Unexpected<T>()
            {
                contacts++;
                throw new InvalidOperationException("Invalid recovery evidence must stop before contacting a receiver.");
            }
            var runner = new MemberInvalidationRunner(new(original.Databases), new(original.Databases,
                _ => Unexpected<ISpaceMcpConsumerSessionsGrain>(), _ => Unexpected<ISpaceMcpAggregatorGrain>(),
                (_, _) => Unexpected<Task>()), RecoveryPublications(original.Databases, original.Clock));
            var turn = Assert.IsType<MemberInvalidationRunner.Turn>(await runner.RunOnceAsync(ct));
            Assert.Equal((organization, queued.ActivationId), (turn.OrganizationId, turn.ActivationId));
            Assert.True(turn.Saved);
            Assert.Equal(1, turn.Page.Unknown);
            Assert.Equal(0, contacts);
            Assert.False(await committed.Set<MemberSessionReceipt>().AnyAsync(r => r.SessionId == unopenedId.Value, ct));
            Assert.False(await committed.Sessions.AnyAsync(ct));
            Assert.True(await committed.Set<MemberInvalidationProgress>().AnyAsync(i => i.ActivationId == queued.ActivationId, ct));
            var activation = await committed.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == queued.ActivationId, ct);
            Assert.Null(activation.RevokedAt);
            Assert.Null(activation.InvalidationCompletedAt);
            await AssertRenewalGrantStatusAsync(reader, queued.ActivationId, GrantStatus.Active);
        });
}
