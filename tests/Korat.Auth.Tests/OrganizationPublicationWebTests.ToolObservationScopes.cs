using System.Text.Json;
using System.Text.Json.Nodes;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ToolObservationsKeepIndependentSpacesAndApplicationsAcrossGrantReplacement() =>
        CheckIndependentToolObservationsAsync(sameService: false);

    [Fact]
    public Task ToolObservationsKeepTwoApplicationsOnTheSameServiceIndependent() =>
        CheckIndependentToolObservationsAsync(sameService: true);

    private static Task CheckIndependentToolObservationsAsync(bool sameService) =>
        WithRenewalHostsAsync(async (writer, reader, clock) =>
        {
            const string secondClient = "synthetic-second-editor";
            const string toolName = "read_release_instructions";
            await RegisterConsentClientAsync(writer, secondClient);
            using var north = await SignInAsync(writer, "owner");
            using var south = await SignInAsync(writer, "other-owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, employee);
            using var tokenClient = CreateRenewalClient(reader);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var ct = timeout.Token;
            var writerDatabases = writer.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            var readerDatabases = reader.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            Assert.NotSame(writerDatabases, readerDatabases);
            var writerScopes = writer.Services.GetRequiredService<IServiceScopeFactory>();
            var readerScopes = reader.Services.GetRequiredService<IServiceScopeFactory>();
            Assert.NotSame(writerScopes, readerScopes);
            var firstObserver = new MemberToolObserver(writerScopes);
            var secondObserver = new MemberToolObserver(readerScopes);
            var policy = reader.Services.GetRequiredService<IMemberServicePolicy>();

            async Task<ApprovedOpening> Activate(Account owner, Guid publication, string clientId, int option)
            {
                var approval = await RequestRenewalApprovalAsync(browser, owner, employee, publication,
                    offline: true, clientId: clientId, option: option);
                var tokens = await ExchangeRenewalCodeAsync(tokenClient, await ConfirmRenewalAsync(browser, approval), clientId);
                AssertRenewalSuccess(tokens, offline: true);
                var binding = await ValidateRenewalMemberAsync(reader, tokens.Access!, approval, accessOffline: true);
                var entry = await AssertMemberEntryAsync(reader, tokens.Access!, binding, owner.Id);
                var pin = Assert.IsType<MemberServicePin>(entry.Member);
                var target = Assert.IsType<MemberServiceTarget>(await policy.ResolveAsync(pin, entry.ConsumerIdentity,
                    entry.SpaceId, new(pin.ServerId), ct));
                Assert.Equal(clientId, pin.ClientId);
                Assert.Equal(McpServerAuthModes.None, target.Server.AuthMode);
                Assert.Equal(McpServerTransports.HttpCloud, target.Server.Transport);
                async Task Withdraw() => Assert.Equal(NoContent, await ActOnRequestAsync(employee, approval, "withdraw"));
                return new(policy, pin, entry.ConsumerIdentity, target, writerDatabases, Withdraw, clock)
                {
                    ReaderScopes = readerScopes,
                    WriterScopes = writerScopes,
                    Authority = reader.Services.GetRequiredService<IMemberSessionAuthority>(),
                    ReceiverDatabases = readerDatabases,
                    Reapprove = () => Activate(owner, publication, clientId, option)
                };
            }

            async Task<Guid> Publish(Account owner, string name)
            {
                var space = await EnableAsync(owner, name);
                var review = await InviteAsync(owner, space, reviewer);
                var assignment = await InviteAsync(owner, space, employee);
                var server = await AddSourceAsync(writer, space.SpaceId, name: AdmissionSourceName);
                return await PublishForRenewalAsync(owner, reviewer, review, assignment, server.Id.Value);
            }

            async Task<MemberToolScope> OpenScope(ApprovedOpening opening)
            {
                var session = await OpenHttpDispatchSessionAsync(opening);
                Assert.Equal(SessionStatus.Active, session.Status);
                var authority = new EfMetadataRepository(readerDatabases, opening.Authority);
                var allowed = Assert.IsType<Func<bool>>(await authority.CheckHttpDispatchAsync(session.Id,
                    session.AgentConnectionId, HttpDispatchTarget.Capture(opening.Target.Server), ct));
                Assert.True(allowed());
                return new(opening.Pin, opening.Consumer, session.Id.Value, Guid.NewGuid());
            }

            JsonArray Listing(string title) =>
            new(new JsonObject
            {
                ["name"] = toolName,
                ["description"] = title,
                ["inputSchema"] = new JsonObject { ["type"] = "object" }
            });

            async Task<MemberToolReading> Complete(MemberToolObserver observer, MemberToolScope scope, string title)
            {
                var pending = await observer.BeginAsync(scope, ct);
                Assert.Equal(MemberToolStatus.Pending, pending.Status);
                Assert.NotEqual(Guid.Empty, pending.Revision);
                var reading = await observer.CompleteAsync(scope, pending.Revision,
                    MemberToolDefinitions.Capture(Listing(title)), ct);
                AssertCurrent(reading, title);
                return reading;
            }

            Guid AssertCurrent(MemberToolReading reading, string title)
            {
                Assert.Equal(MemberToolStatus.Current, reading.Status);
                Assert.NotEqual(Guid.Empty, reading.Revision);
                Assert.NotEqual(Guid.Empty, Assert.IsType<Guid>(reading.SnapshotId));
                var snapshot = Assert.IsType<MemberToolSnapshot>(reading.Snapshot);
                Assert.Equal(1, snapshot.Count);
                Assert.True(JsonElement.DeepEquals(JsonElement.Parse(Listing(title)[0]!.ToJsonString()),
                    Assert.IsType<JsonElement>(snapshot.DefinitionOf(toolName))));
                var generation = Assert.IsType<Guid>(snapshot.GenerationOf(toolName));
                Assert.NotEqual(Guid.Empty, generation);
                return generation;
            }

            void AssertUnavailable(MemberToolReading reading)
            {
                Assert.Equal(MemberToolStatus.Unavailable, reading.Status);
                Assert.Null(reading.SnapshotId);
                Assert.Null(reading.Snapshot);
            }

            async Task<MemberToolObservation> Stored(MemberToolScope scope)
            {
                await using var db = await readerDatabases.CreateDbContextAsync(ct);
                return await db.Set<MemberToolObservation>().AsNoTracking()
                    .SingleAsync(row => row.ActivationId == scope.Pin.ActivationId, ct);
            }

            var northPublication = await Publish(north, "North");
            var first = await Activate(north, northPublication, ConsentClientId, option: 0);
            // The two available choices for the second app are ordered by organization name.
            var second = sameService ? await Activate(north, northPublication, secondClient, option: 0)
                : await Activate(south, await Publish(south, "South"), secondClient, option: 1);
            Assert.Equal(first.Pin.AccountId, second.Pin.AccountId);
            Assert.Equal(sameService, first.Pin.SpaceId == second.Pin.SpaceId);
            Assert.NotEqual(first.Pin.ApplicationId, second.Pin.ApplicationId);
            Assert.NotEqual(first.Pin.ClientId, second.Pin.ClientId);
            Assert.NotEqual(first.Pin.ActivationId, second.Pin.ActivationId);
            Assert.Equal(sameService, first.Pin.ServerId == second.Pin.ServerId);
            Assert.NotEqual(first.Pin.GrantId, second.Pin.GrantId);
            Assert.NotEqual(first.Consumer, second.Consumer);
            Assert.Equal(first.Target.Server.DisplayName, second.Target.Server.DisplayName);
            Assert.Equal(first.Target.Server.RemoteUrl, second.Target.Server.RemoteUrl);
            var scopeA = await OpenScope(first);
            var scopeB = await OpenScope(second);
            const string originalTitle = "North release instructions";
            const string changedTitle = "North rollback instructions";
            const string independentTitle = "South release instructions";
            var originalA = await Complete(firstObserver, scopeA, originalTitle);
            var baselineB = await Complete(secondObserver, scopeB, independentTitle);
            var genB = AssertCurrent(baselineB, independentTitle);

            // Both delivered and lost events are confined to one exact grant,
            // even if another application uses the very same server and tool.
            await firstObserver.ChangedAsync(scopeA, originalA.Revision);
            AssertUnavailable(await secondObserver.ReadAsync(scopeA, ct));
            await AssertIndependentCurrent(firstObserver);
            originalA = await Complete(firstObserver, scopeA, originalTitle);
            await using (var lookup = await readerDatabases.CreateDbContextAsync(ct))
            {
                var session = await MemberSessionReceipt.ReadActiveSessionAsync(lookup, scopeA.SessionId, ct);
                Assert.NotNull(session);
                await new MemberToolStreams(readerDatabases).LostChangeAsync(session.Id, session.AgentConnectionId, null);
            }
            AssertUnavailable(await secondObserver.ReadAsync(scopeA, ct));
            await AssertIndependentCurrent(firstObserver);

            // Two independent hosts observe committed evidence, including the history
            // of a changed definition in the first activation.
            var updatedA = await Complete(firstObserver, scopeA, changedTitle);
            var genA = AssertCurrent(updatedA, changedTitle);
            Assert.NotEqual(genA, AssertCurrent(originalA, originalTitle));
            Assert.NotEqual(genA, genB);
            Assert.NotEqual(updatedA.SnapshotId, baselineB.SnapshotId);
            var recordA = await Stored(scopeA);
            Assert.Equal(originalA.SnapshotId, recordA.PreviousId);
            Assert.Equal(updatedA.SnapshotId, recordA.SnapshotId);
            var recordB = await Stored(scopeB);
            Assert.Null(recordB.PreviousId);

            async Task AssertIndependentCurrent(MemberToolObserver observer)
            {
                var actual = await observer.ReadAsync(scopeB, ct);
                Assert.Equal(baselineB.Revision, actual.Revision);
                Assert.Equal(baselineB.SnapshotId, actual.SnapshotId);
                Assert.Equal(genB, AssertCurrent(actual, independentTitle));
            }

            var readA = await secondObserver.ReadAsync(scopeA, ct);
            Assert.Equal(updatedA.Revision, readA.Revision);
            Assert.Equal(updatedA.SnapshotId, readA.SnapshotId);
            Assert.Equal(genA, AssertCurrent(readA, changedTitle));
            await AssertIndependentCurrent(firstObserver);
            AssertUnavailable(await secondObserver.ReadAsync(scopeA with { ObserverId = Guid.NewGuid() }, ct));
            AssertUnavailable(await secondObserver.ReadAsync(scopeA with { Consumer = scopeB.Consumer }, ct));
            AssertUnavailable(await secondObserver.ReadAsync(scopeA with { Pin = scopeB.Pin }, ct));

            await first.Withdraw();
            AssertUnavailable(await secondObserver.ReadAsync(scopeA, ct));
            await AssertIndependentCurrent(firstObserver);
            var replacement = await first.Reapprove();
            Assert.Equal(first.Consumer, replacement.Consumer);
            Assert.Equal(first.Pin.SpaceId, replacement.Pin.SpaceId);
            Assert.Equal(first.Pin.ApplicationId, replacement.Pin.ApplicationId);
            Assert.Equal(first.Pin.ServerId, replacement.Pin.ServerId);
            Assert.NotEqual(first.Pin.ActivationId, replacement.Pin.ActivationId);
            Assert.NotEqual(first.Pin.GrantId, replacement.Pin.GrantId);
            var scopeReplacement = await OpenScope(replacement);
            Assert.NotEqual(scopeA.SessionId, scopeReplacement.SessionId);
            // A fresh observer on the other host must start from an empty review
            // history even when the new grant sees a byte-identical definition.
            var restarted = new MemberToolObserver(readerScopes);
            AssertUnavailable(await restarted.ReadAsync(scopeReplacement, ct));
            var pending = await restarted.BeginAsync(scopeReplacement, ct);
            Assert.Equal(MemberToolStatus.Pending, pending.Status);
            Assert.Null(pending.SnapshotId);
            Assert.Null(pending.Snapshot);
            await AssertIndependentCurrent(firstObserver);
            var fresh = await restarted.CompleteAsync(scopeReplacement, pending.Revision,
                MemberToolDefinitions.Capture(Listing(changedTitle)), ct);
            var generation = AssertCurrent(fresh, changedTitle);
            Assert.NotEqual(genA, generation);
            Assert.NotEqual(genB, generation);
            Assert.NotEqual(updatedA.SnapshotId, fresh.SnapshotId);
            Assert.NotEqual(baselineB.SnapshotId, fresh.SnapshotId);

            // Recreate the repository services themselves against the same database.
            // No observer object, in-process cache or context is shared with this reader.
            await using var witnessDb = Database(reader);
            await using var witness = BuildActivationProvider(witnessDb.Database.GetConnectionString()!, clock);
            var freshReader = new MemberToolObserver(witness.GetRequiredService<IServiceScopeFactory>());
            var freshRead = await freshReader.ReadAsync(scopeReplacement, ct);
            Assert.Equal(fresh.SnapshotId, freshRead.SnapshotId);
            Assert.Equal(generation, AssertCurrent(freshRead, changedTitle));
            AssertUnavailable(await freshReader.ReadAsync(scopeReplacement with { ObserverId = Guid.NewGuid() }, ct));
            AssertUnavailable(await freshReader.ReadAsync(scopeA, ct));
            await AssertIndependentCurrent(freshReader);
            var history = await Stored(scopeA);
            Assert.Equal(recordA.SnapshotId, history.SnapshotId);
            Assert.Equal(recordA.PreviousId, history.PreviousId);
            Assert.Equal(recordA.Snapshot, history.Snapshot);
            Assert.Equal(recordA.Previous, history.Previous);
            var untouched = await Stored(scopeB);
            Assert.Equal(recordB.Revision, untouched.Revision);
            Assert.Equal(recordB.SnapshotId, untouched.SnapshotId);
            Assert.Equal(recordB.Snapshot, untouched.Snapshot);
            Assert.Equal(recordB.PreviousId, untouched.PreviousId);
            var record = await Stored(scopeReplacement);
            Assert.Equal(fresh.SnapshotId, record.SnapshotId);
            Assert.Null(record.PreviousId);
            Assert.Null(record.Previous);
            await using var db = await readerDatabases.CreateDbContextAsync(ct);
            Assert.Equal(new[] { scopeA.Pin.ActivationId, scopeB.Pin.ActivationId, scopeReplacement.Pin.ActivationId }.Order(),
                (await db.Set<MemberToolObservation>().Select(row => row.ActivationId).ToArrayAsync(ct)).Order());

            // The owner stops the entire publication while a new listing is in flight.
            var late = await firstObserver.BeginAsync(scopeReplacement, ct);
            Assert.Equal(MemberToolStatus.Pending, late.Status);
            Assert.Equal(NoContent, await ActAsync(north, northPublication, "withdraw"));
            AssertUnavailable(await secondObserver.CompleteAsync(scopeReplacement, late.Revision,
                MemberToolDefinitions.Capture(Listing("stale")), ct));
            AssertUnavailable(await freshReader.ReadAsync(scopeReplacement, ct));
            var afterWithdrawal = await Stored(scopeReplacement);
            Assert.Equal(record.SnapshotId, afterWithdrawal.SnapshotId);
            Assert.Equal(record.Snapshot, afterWithdrawal.Snapshot);
            if (sameService) AssertUnavailable(await freshReader.ReadAsync(scopeB, ct));
            else await AssertIndependentCurrent(freshReader);
        }, EnableServiceEntry);
}
