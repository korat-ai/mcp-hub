using System.Collections.Concurrent;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string EmployeeListDefinition = """[{"name":"synthetic_private_definition"}]""";

    private static Task WithEmployeeListStatusAsync(Func<EmployeeListCard, Task> run, bool stream = true,
        PauseBeforeReviewAppend? pause = null, string initial = EmployeeListDefinition, string? latest = null,
        ConsentLog? log = null, bool secondGrant = false, int? reviewSeconds = null, int? ownerReviewSeconds = null,
        TimeSpan captureGap = default)
    {
        Guid? readerOrganization = null;
        return WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            await using var writer = await start(true);
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, employee);
            using var tokenClient = CreateRenewalClient(writer);
            var space = await EnableAsync(owner);
            var publication = await PrepareEmployeeGrantPublicationAsync(writer, owner, reviewer, employee, space);
            var request = await RequestRenewalApprovalAsync(browser, owner, employee, publication, offline: true);
            var tokens = await ExchangeRenewalCodeAsync(tokenClient, await ConfirmRenewalAsync(browser, request));
            AssertRenewalSuccess(tokens, offline: true);
            var identity = await ValidateRenewalAccessAsync(writer, tokens.Access!, employee.Id, request.Resource, offline: true);
            var evidence = MemberAccessEvidence.Parse(identity, new Uri(ConsentOrigin), request.Resource);
            Assert.NotNull(evidence);
            var policy = Assert.IsType<MemberServicePolicy>(writer.Services.GetRequiredService<IMemberServicePolicy>());
            var principal = await policy.AuthorizeAsync(evidence, default);
            Assert.NotNull(principal);
            LiveMemberBinding? independent = null;
            if (secondGrant)
            {
                const string secondClient = "synthetic-second-editor";
                await RegisterConsentClientAsync(writer, secondClient);
                var other = await IssueEmployeeGrantAsync(writer, browser, tokenClient, owner, employee, publication, secondClient);
                Assert.Equal(request.ClientName, other.Request.ClientName);
                Assert.Equal(request.Name, other.Request.Name);
                independent = other.Binding;
            }
            async Task Withdraw() => Assert.Equal(NoContent, await ActOnRequestAsync(employee, request, "withdraw"));
            var opening = await RegisteredOwnerRecoveryOpeningAsync(writer, principal, clock, Withdraw);

            // Persist only the normal receiver, session and execution records. No backend is started.
            var handle = MintIntentHandle();
            var receiver = await ReserveReceiverAsync(opening, handle, default);
            Assert.True(await receiver.StartAsync(default));
            var sessionId = SessionId.New();
            Assert.True(await opening.BackendAsync(handle, sessionId));
            var store = Assert.IsType<EfMetadataRepository>(writer.Services.GetRequiredService<IMetadataRepository>());
            var session = await ReceiveAsync(Receiver(store, sessionId), ReceiverRequest(opening, handle, sessionId));
            var execution = Guid.NewGuid();
            var reservation = await store.ReserveHttpExecutionAsync(session.Id, session.AgentConnectionId,
                HttpDispatchTarget.Capture(opening.Target.Server), execution);
            Assert.NotNull(reservation?.Binding);
            var streamId = stream ? Guid.NewGuid() : Guid.Empty;
            if (stream)
                Assert.True(await writer.Services.GetRequiredService<MemberToolStreams>()
                    .OpenAsync(session.Id, session.AgentConnectionId, streamId, default));
            var observer = writer.Services.GetRequiredService<MemberToolObserver>();
            var scope = new MemberToolScope(opening.Pin, opening.Consumer, sessionId.Value, Guid.NewGuid());
            var pending = await observer.BeginAsync(scope, default);
            Assert.Equal(MemberToolStatus.Pending, pending.Status);
            var current = await observer.CompleteAsync(scope, pending.Revision,
                ObserveDefinitions(initial), default);
            Assert.Equal(MemberToolStatus.Current, current.Status);
            if (latest is not null)
            {
                // Only the multi-page test needs room for real work between the
                // two database deadlines while the application clock is frozen.
                if (captureGap > TimeSpan.Zero) await Task.Delay(captureGap);
                pending = await observer.BeginAsync(scope, default);
                Assert.Equal(MemberToolStatus.Pending, pending.Status);
                current = await observer.CompleteAsync(scope, pending.Revision, ObserveDefinitions(latest), default);
                Assert.Equal(MemberToolStatus.Current, current.Status);
            }
            await using var db = Database(writer);
            var row = await db.Set<MemberToolObservation>().AsNoTracking().SingleAsync();
            var completed = Assert.IsType<DateTimeOffset>(row.LastCompletedAt);
            clock.Now = completed.AddSeconds(1);
            var key = new MemberToolWitnessKey(opening.Pin, opening.Consumer.Value, handle, receiver.TransferTarget!.ReceiverId,
                sessionId.Value, session.AgentConnectionId.Value, scope.ObserverId, current.Revision,
                current.SnapshotId!.Value, streamId);
            var reads = new EmployeeListReads(key, new(execution, streamId, reservation.Binding.ActivationVersion, Guid.NewGuid()));
            readerOrganization = row.OrganizationId;
            await using var reader = await start(true, reads.Cluster(), pause);
            if (log is not null)
            {
                var factory = reader.Services.GetRequiredService<ILoggerFactory>();
                factory.AddProvider(log);
                factory.CreateLogger("EmployeeActionSearch.Test").LogInformation("Search logging control");
            }
            var before = await db.AuthSessions.Select(s => s.Id).ToListAsync();
            using var viewer = await SignInAsync(reader, "owner");
            var viewerSession = Assert.Single((await db.AuthSessions.Select(s => s.Id).ToListAsync()).Except(before));
            var path = $"{EmployeeGrantReviewRoute}/{key.Pin.ActivationId:D}?accountId={viewer.Id:D}&grantId={key.Pin.GrantId}";
            var otherPath = independent is null ? null : EmployeeGrantDetailPath(viewer, independent);
            await run(new(viewer, viewerSession, path, db, completed, reads, Withdraw, observer, scope, clock, otherPath));
            AssertNoClusterCalls(writer);
            Assert.Empty(reads.Unexpected);
        }, dcr: false, memberHttpCoverage: true,
            configureStartup: settings =>
            {
                settings["Organizations:MemberToolObservationsEnabled"] = "true";
                if (reviewSeconds is { } seconds)
                    settings["Organizations:MemberToolReviewMaxAgeSeconds:Default"] =
                        seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (ownerReviewSeconds is { } perOrganization && readerOrganization is { } id)
                    settings[$"Organizations:MemberToolReviewMaxAgeSeconds:{id:D}"] =
                        perOrganization.ToString(System.Globalization.CultureInfo.InvariantCulture);
            });
    }

    private sealed class EmployeeListReads(MemberToolWitnessKey key, MemberToolWorkerStamp stamp)
    {
        internal MemberToolWitnessKey Key { get; set; } = key;
        internal MemberToolWorkerStamp Stamp { get; set; } = stamp;
        internal readonly ConcurrentQueue<string> Calls = new();
        internal readonly ConcurrentQueue<string> Unexpected = new();
        internal CancellationToken FirstBudget { get; private set; }
        internal Func<MemberToolWorkerStamp, Task<MemberToolWorkerStamp?>> LastWorker { get; set; } =
            value => Task.FromResult<MemberToolWorkerStamp?>(value);

        // A failed proof is an ordinary outcome. Record invalid calls outside the
        // request so a swallowed exception cannot turn them into a passing test.
        private object Reject(string method)
        {
            Unexpected.Enqueue(method);
            throw new InvalidOperationException(method);
        }

        internal IClusterClient Cluster()
        {
            var observer = InvalidationFake<ISpaceMcpAggregatorGrain>((method, args) =>
            {
                if (method.Name != nameof(ISpaceMcpAggregatorGrain.ReadMemberToolWitnessAsync) ||
                    !Equals(args![0], Key) || args[1] is not CancellationToken token || !token.CanBeCanceled)
                    return Reject(method.Name);
                if (Calls.IsEmpty) FirstBudget = token;
                if (token != FirstBudget) return Reject(method.Name);
                Calls.Enqueue("observer");
                return Task.FromResult<MemberToolWorkerStamp?>(Stamp);
            });
            var worker = InvalidationFake<IHttpMcpProxyGrain>((method, args) =>
            {
                if (method.Name != nameof(IHttpMcpProxyGrain.ReadMemberToolStampAsync) ||
                    !args!.SequenceEqual([Key.SessionId, Key.ConnectionId, Key.Pin.ActivationId, Key.Pin.GrantId, FirstBudget]))
                    return Reject(method.Name);
                Calls.Enqueue("worker");
                return Calls.Count == 4 ? LastWorker(Stamp) : Task.FromResult<MemberToolWorkerStamp?>(Stamp);
            });
            return InvalidationFake<IClusterClient>((method, args) =>
            {
                if (method.Name != nameof(IClusterClient.GetGrain) || !method.IsGenericMethod) return Reject(method.Name);
                var type = method.GetGenericArguments().Single();
                if (type == typeof(ISpaceMcpAggregatorGrain) && Equals(args![0], Key.Handle)) return observer;
                if (type == typeof(IHttpMcpProxyGrain) && Equals(args![0], Key.Pin.ServerId)) return worker;
                return Reject(method.Name);
            });
        }
    }
}
