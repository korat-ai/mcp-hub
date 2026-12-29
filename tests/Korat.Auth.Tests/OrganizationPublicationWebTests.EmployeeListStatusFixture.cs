using System.Collections.Concurrent;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string EmployeeListDefinition = """[{"name":"synthetic_private_definition"}]""";

    private static Task WithEmployeeListStatusAsync(Func<EmployeeListCard, Task> run, bool stream = true,
        IInterceptor? pause = null, string initial = EmployeeListDefinition, string? latest = null,
        ConsentLog? log = null, bool secondGrant = false, int? reviewSeconds = null, int? ownerReviewSeconds = null,
        TimeSpan captureGap = default, bool maintenance = false, bool budget = false,
        Func<KoratDbContext, MemberToolObserver, MemberToolScope, Guid, Task>? beforeFirst = null,
        bool capacity = false, IInterceptor? writerInterceptor = null, bool restrictedEnrollment = false,
        bool startAtCompletion = false)
    {
        Guid? readerOrganization = null;
        return WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            await using var writer = await start(true, observer: writerInterceptor);
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, employee);
            using var tokenClient = CreateRenewalClient(writer);
            var space = await EnableAsync(owner);
            var publication = await PrepareEmployeeGrantPublicationAsync(writer, owner, reviewer, employee, space);
            var request = await RequestRenewalApprovalAsync(browser, owner, employee, publication, offline: true,
                approve: restrictedEnrollment
                    ? pending => ApproveEnrolledActionRequestAsync(writer.Services, owner, pending)
                    : null);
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

            var (observer, scope, observe) = await PrepareEmployeeListScopeAsync(writer, opening, stream);
            await using var db = Database(writer);
            Guid authorizedOrganization = default;
            if (maintenance)
            {
                authorizedOrganization = await (
                    from activation in db.Set<MemberActivation>().AsNoTracking()
                    join original in db.Set<MemberServiceRequest>().AsNoTracking() on activation.RequestId equals original.Id
                    where activation.Id == scope.Pin.ActivationId && activation.GrantId == scope.Pin.GrantId &&
                          original.Id == request.Id && original.EmployeeId == employee.Id
                    select original.OrganizationId).SingleAsync();
                await BindMaintenanceInstallationAsync(db, writer.Services, authorizedOrganization);
            }
            if (beforeFirst is not null) await beforeFirst(db, observer, scope, authorizedOrganization);
            async Task<MemberToolReading> SeedAsync(string listing)
            {
                var attempt = await observer.BeginAsync(scope, default);
                Assert.Equal(MemberToolStatus.Pending, attempt.Status);
                try
                {
                    var saved = await observer.CompleteAsync(scope, attempt.Revision, ObserveDefinitions(listing), default);
                    Assert.Equal(MemberToolStatus.Current, saved.Status);
                    return saved;
                }
                finally
                {
                    if (capacity) await observer.FinishObservationAsync(scope, attempt);
                }
            }
            var current = await SeedAsync(initial);
            if (latest is not null)
            {
                // Only the multi-page test needs room for real work between the
                // two database deadlines while the application clock is frozen.
                if (captureGap > TimeSpan.Zero) await Task.Delay(captureGap);
                current = await SeedAsync(latest);
            }
            if (capacity) Assert.Equal(0, await ActiveEmployeeObservationsAsync(db, authorizedOrganization));
            var row = await db.Set<MemberToolObservation>().AsNoTracking().SingleAsync();
            var completed = Assert.IsType<DateTimeOffset>(row.LastCompletedAt);
            clock.Now = startAtCompletion ? completed : completed.AddSeconds(1);
            var reads = observe(current);
            var key = reads.Key;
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
            if (maintenance)
            {
                Assert.Equal(authorizedOrganization, row.OrganizationId);
                var gate = writer.Services.GetRequiredService<MemberToolMaintenanceGate>();
                Assert.Same(gate, reader.Services.GetRequiredService<MemberToolMaintenanceGate>());
                Assert.Equal(writer.Services.GetRequiredService<MemberToolReviewLimits>().For(authorizedOrganization),
                    reader.Services.GetRequiredService<MemberToolReviewLimits>().For(authorizedOrganization));
            }
            await run(new(viewer, viewerSession, path, db, completed, reads, Withdraw, observer, scope, clock,
                writer.Services, otherPath, opening, reader.Services));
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
            }, maintenance: maintenance, budget: budget, capacity: capacity);
    }

    private static async Task<(MemberToolObserver Observer, MemberToolScope Scope,
        Func<MemberToolReading, EmployeeListReads> Reads)> PrepareEmployeeListScopeAsync(
        WebApplication writer, ApprovedOpening opening, bool stream)
    {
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
        EmployeeListReads Reads(MemberToolReading current)
        {
            var key = new MemberToolWitnessKey(opening.Pin, opening.Consumer.Value, handle, receiver.TransferTarget!.ReceiverId,
                sessionId.Value, session.AgentConnectionId.Value, scope.ObserverId, current.Revision,
                current.Status == MemberToolStatus.Unavailable ? Guid.Empty : current.SnapshotId!.Value, streamId);
            return new EmployeeListReads(key, new(execution, streamId, reservation.Binding.ActivationVersion, Guid.NewGuid()));
        }
        return (observer, scope, Reads);
    }

    // Only used in a new disposable database created by WithFreshDatabaseAsync.
    private static async Task BindMaintenanceInstallationAsync(KoratDbContext db, IServiceProvider services,
        Guid organization)
    {
        var gate = services.GetRequiredService<MemberToolMaintenanceGate>();
        var limit = services.GetRequiredService<MemberToolReviewLimits>().For(organization);
        var seconds = (int)(limit?.TotalSeconds ?? 0);
        await using var provisioning = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE public."SyntheticEmployeeMaintenance" (
                "InstallationId" uuid PRIMARY KEY,
                "OrganizationId" uuid NOT NULL,
                "ReviewSeconds" integer NOT NULL);
            CREATE TABLE public."SyntheticEmployeeMaintenanceKeys" (
                "ActivationId" uuid PRIMARY KEY,
                "Slot" integer GENERATED ALWAYS AS IDENTITY UNIQUE NOT NULL CHECK ("Slot" > 0),
                "InstallationId" uuid NOT NULL)
            """);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO public."SyntheticEmployeeMaintenance" ("InstallationId", "OrganizationId", "ReviewSeconds")
            VALUES ({gate.InstallationId}, {organization}, {seconds});
            INSERT INTO public."SyntheticEmployeeMaintenanceKeys" ("ActivationId", "InstallationId")
            SELECT "Id", {gate.InstallationId} FROM public."MemberActivations" ORDER BY "Id"
            """);
        if (gate.Budget) await ProvisionEmployeeBudgetsAsync(db, gate.InstallationId);
        // The fixture provisions a finite set once. A new activation cannot
        // silently join that set or reuse a slot while a recorder is active.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION public.fixed_maintenance_keys() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'The fixture activation set is fixed';
            END
            $$;
            CREATE TRIGGER fixed_maintenance_keys BEFORE INSERT OR UPDATE OR DELETE OR TRUNCATE
                ON public."SyntheticEmployeeMaintenanceKeys"
                FOR EACH STATEMENT EXECUTE FUNCTION public.fixed_maintenance_keys()
            """);
        if (gate.Budget)
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER fixed_budget_keys
                    BEFORE INSERT OR UPDATE OF "InstallationId", "OrganizationId", "Slot" OR DELETE OR TRUNCATE
                    ON public."SyntheticEmployeeBudgets"
                    FOR EACH STATEMENT EXECUTE FUNCTION public.fixed_maintenance_keys()
                """);
        if (gate.ObservationWorkerId is { } workerId)
            await ProvisionEmployeeCapacityAsync(db, gate.InstallationId, workerId);
        await provisioning.CommitAsync();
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
