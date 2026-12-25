using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ServiceOpeningRecoveryUsesTheReviewedPublisherEvenAfterProfileReplacement() =>
        WithLocalProfileActivationAsync(async (db, services, clock, key, _, withdraw) =>
        {
            var databases = services.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            var policy = new MemberServicePolicy(services.GetRequiredService<IServiceScopeFactory>(), clock);
            await using var scope = services.CreateAsyncScope();
            var publications = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var snapshot = Assert.IsType<MemberServiceSnapshot>(await publications.ResolveServiceAsync(key, null, default));
            var pin = Assert.IsType<MemberServicePin>(MemberServicePolicy.Pin(snapshot));
            var client = snapshot.Binding.Approval.Client;
            var server = snapshot.Target.Server;
            var publisher = server.PublisherNodeId;
            var handle = MintIntentHandle();
            Assert.True(await policy.ReserveHandleAsync(pin, client.Consumer, handle, default));

            var calls = new List<string>();
            async Task<MemberBackendIntent> CommittedAttemptAsync()
            {
                await using var observer = await databases.CreateDbContextAsync();
                var saved = await observer.Set<MemberBackendIntent>().SingleAsync();
                Assert.Equal((handle, "Stdio", publisher.Value, snapshot.Binding.ExecutionBinding),
                    (saved.Handle, saved.Transport, saved.PublisherNodeId, saved.ExecutionBinding));
                Assert.False(await observer.Sessions.AnyAsync());
                return saved;
            }

            async Task Wake()
            {
                await CommittedAttemptAsync();
                calls.Add("wake");
            }

            async Task Open(RelaySession session)
            {
                Assert.Equal(publisher, session.PublisherNodeId);
                Assert.Equal(session.Id.Value, (await CommittedAttemptAsync()).SessionId);
                calls.Add("open");
            }

            var result = await SessionAdmissionCharacterizationTests.AdmitApprovedServiceAsync(
                policy, pin, client.Consumer, server, handle, Open, onWake: Wake);
            var opened = Assert.IsType<AdmissionResult.Opened>(result);
            Assert.Equal(["wake", "open"], calls);
            await withdraw();

            // The current profile now points elsewhere. Neither its new
            // revision nor its new node can replace the reserved target.
            var replacement = NodeId.New();
            db.Nodes.Add(new NodeRecord
            {
                Id = replacement.Value, Kind = NodeKind.Publisher, SpaceId = key.SpaceId,
                DisplayName = "Replacement publisher", CreatedAt = clock.Now, UpdatedAt = clock.Now
            });
            await db.SaveChangesAsync();
            var profiles = db.Set<OrganizationPublisherProfile>().Where(p =>
                p.BindingId == snapshot.Binding.BindingId && p.ServerId == key.ServerId);
            Assert.Equal(1, await profiles.ExecuteUpdateAsync(update => update
                .SetProperty(p => p.ProfileId, Guid.NewGuid()).SetProperty(p => p.NodeId, replacement.Value)));
            var current = await profiles.AsNoTracking().SingleAsync();
            Assert.Equal(replacement.Value, current.NodeId);
            Assert.NotEqual(snapshot.Binding.ExecutionBinding, current.Revision);
            var recovery = new MemberOpeningRecovery(databases);
            Task<MemberOpeningRecovery.Page?> Read() =>
                recovery.ReadAsync(client.Session.Organization.Value, pin.ActivationId, pin.GrantId);
            var page = Assert.IsType<MemberOpeningRecovery.Page>(await Read());
            var item = Assert.Single(page.Items);
            Assert.Equal(pin, item.Pin);
            var original = Assert.IsType<MemberBackendIntent>(item.Backend);
            Assert.Equal((publisher.Value, opened.SessionId.Value, snapshot.Binding.ExecutionBinding),
                (original.PublisherNodeId, original.SessionId, original.ExecutionBinding));

            // The substituted node satisfies the storage format and belongs
            // to the same Space. It was never reviewed for this attempt.
            db.Add(new MemberBackendIntent
            {
                Handle = handle, SessionId = SessionId.New().Value, ExecutionBinding = original.ExecutionBinding,
                DefinitionDigest = original.DefinitionDigest, Transport = original.Transport,
                PublisherNodeId = replacement.Value, CreatedAt = original.CreatedAt
            });
            await db.SaveChangesAsync();
            Assert.Null(await Read());
            var disputed = await MemberOpeningRecovery.InspectOpeningsAsync(db, client.Session.Organization.Value,
                pin.ActivationId, pin.GrantId, default);
            Assert.Equal(MemberOpeningRecovery.OpeningHistory.Unknown, disputed.History);
            Assert.Null((await db.Set<MemberActivation>().AsNoTracking().SingleAsync()).InvalidationCompletedAt);
        });

    [Fact]
    public Task ServiceOpeningRecoveryRejectsAnHttpPublicationWithAPublisherNode() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var handle = MintIntentHandle();
            Assert.True(await opening.HandleAsync(handle));
            Assert.True(await opening.BackendAsync(handle, SessionId.New()));
            await opening.Withdraw();
            await using var db = await opening.Databases.CreateDbContextAsync();
            var request = await db.Set<MemberServiceRequest>().SingleAsync();
            Assert.Equal("anonymousHttp", request.Mode);
            var recovery = new MemberOpeningRecovery(opening.Databases);
            Task<MemberOpeningRecovery.Page?> Read() =>
                recovery.ReadAsync(request.OrganizationId, opening.Pin.ActivationId, opening.Pin.GrantId);
            var page = Assert.IsType<MemberOpeningRecovery.Page>(await Read());
            Assert.Equal("", Assert.Single(page.Items).Backend!.PublisherNodeId);
            var node = NodeId.New().Value;
            Assert.Equal(1, await db.Set<OrganizationPublication>().Where(p => p.Id == request.PublicationId)
                .ExecuteUpdateAsync(update => update.SetProperty(p => p.PublisherNode, node)));
            Assert.Null(await Read());
        });
}
