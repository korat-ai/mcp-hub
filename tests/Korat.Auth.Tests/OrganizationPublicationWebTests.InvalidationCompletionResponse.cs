using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReceiverHistory = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.ReceiverHistory;
using RegistrationHistory = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.RegistrationHistory;
using ResponseHistory = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.ResponseHistory;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData("response")]
    [InlineData("receiver")]
    [InlineData("registration")]
    public Task InvalidationCompletionResponseRequiresEveryConfirmationForAnOpeningWithoutABackend(string last) =>
        WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var client = CreateRenewalClient(reader);
            var (organization, _, member, peer) = await ApproveRegisteredRunbooksAsync(
                writer, reader, client, owner, reviewer, employee, colleague, clock);
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            var ct = deadline.Token;

            async Task<(string Handle, MemberReceiverReservation Receiver, MemberResponseAdmission Response)> AdmitAsync(
                RegisteredRunbookApproval approval)
            {
                var handle = MintIntentHandle();
                var receiver = await ReserveReceiverAsync(approval.Opening, handle, ct);
                Assert.True(await receiver.StartAsync(ct));
                var admit = approval.Principal.AdmitResponse;
                Assert.NotNull(admit);
                var response = Assert.IsType<MemberResponseAdmission>(await admit(handle, ct));
                return (handle, receiver, response);
            }

            var reply = await AdmitAsync(member);
            var other = await AdmitAsync(peer);
            var opening = member.Opening;
            await opening.Withdraw();
            Assert.Null(await member.Principal.AdmitResponse!(reply.Handle, ct));
            var claim = Assert.IsType<MemberInvalidationProgress>(await new MemberInvalidationQueue(opening.Databases)
                .ClaimAsync(TimeSpan.FromMinutes(2), ct));
            Assert.Equal((organization, opening.Pin.ActivationId), (claim.OrganizationId, claim.ActivationId));
            await using var scope = reader.Services.CreateAsyncScope();
            var publications = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            Assert.True(await publications.PrepareMemberInvalidationAsync(claim, ct));

            var confirmations = new (string Name, Func<CancellationToken, Task> Apply)[]
            {
                ("response", reply.Response.ConfirmAsync),
                ("receiver", reply.Receiver.ConfirmAsync),
                ("registration", reply.Receiver.CloseIndexAsync)
            };
            foreach (var confirmation in confirmations.Where(step => step.Name != last))
                await confirmation.Apply(ct);

            // A real receipt for another employee cannot settle this employee's response.
            await other.Response.ConfirmAsync(ct);
            await using var db = Database(reader);
            var writes = db.Set<MemberResponseWrite>().AsNoTracking();
            Assert.NotNull((await writes.SingleAsync(w => w.Handle == other.Handle, ct)).ConfirmedAt);
            var history = Assert.IsType<MemberOpeningRecovery.Page>(await new MemberOpeningRecovery(opening.Databases)
                .ReadAsync(organization, opening.Pin.ActivationId, opening.Pin.GrantId, ct: ct));
            var item = Assert.Single(history.Items);
            Assert.Equal(reply.Handle, item.Handle);
            Assert.Null(item.Backend);
            Assert.False(await db.Set<MemberBackendIntent>().AnyAsync(ct));
            Assert.False(await db.Sessions.AnyAsync(ct));
            Assert.Equal(last == "response" ? ResponseHistory.Pending : ResponseHistory.AllReturned, item.ResponseWrites);
            Assert.Equal(last == "receiver" ? ReceiverHistory.Started : ReceiverHistory.Drained, item.Receiver);
            Assert.Equal(last == "registration" ? RegistrationHistory.Open : RegistrationHistory.Closed, item.Registration);
            Assert.False(await publications.TryCompleteMemberInvalidationAsync(claim, ct));
            var activation = db.Set<MemberActivation>().AsNoTracking().Where(a => a.Id == claim.ActivationId);
            Assert.Null(await activation.Select(a => a.InvalidationCompletedAt).SingleAsync(ct));
            Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.MemberInvalidationCompleted, ct));

            clock.Now = clock.Now.AddSeconds(1);
            await confirmations.Single(step => step.Name == last).Apply(ct);
            Assert.True(await publications.TryCompleteMemberInvalidationAsync(claim, ct));
            await AssertInvalidationCompletionAsync(db, claim.ActivationId, ct);
            var confirmed = await writes.SingleAsync(w => w.Handle == reply.Handle, ct);
            Assert.Equal(opening.Pin.ActivationId, confirmed.ActivationId);
            Assert.NotNull(confirmed.ConfirmedAt);
            Assert.False(await member.Principal.CanDeliverAsync(ct));
            Assert.True(await peer.Principal.CanDeliverAsync(ct));
            Assert.True(await other.Receiver.IsIndexedAsync(ct));
        });
}
