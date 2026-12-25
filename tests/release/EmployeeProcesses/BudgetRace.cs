using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static Task RunBudgetRaceAsync(BudgetRace race) =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            await using var setup = await start(true);
            const string alternate = "synthetic-budget-editor";
            await RegisterConsentClientAsync(setup, alternate);
            using var north = await SignInAsync(setup, "owner");
            using var south = await SignInAsync(setup, "other-owner");
            using var reviewer = await SignInAsync(setup, "reviewer");
            using var employee = await SignInAsync(setup, "employee");
            using var browser = ConsentBrowser(setup, employee);
            using var tokenClient = CreateRenewalClient(setup);
            await using var db = Database(setup);

            async Task<MemberToolScope> Open(Account owner, Guid publication, string client = ConsentClientId)
            {
                var request = await RequestRenewalApprovalAsync(browser, owner, employee, publication,
                    offline: true, clientId: client);
                var tokens = await ExchangeRenewalCodeAsync(tokenClient, await ConfirmRenewalAsync(browser, request), client);
                AssertRenewalSuccess(tokens, offline: true);
                var binding = await ValidateRenewalMemberAsync(setup, tokens.Access!, request, accessOffline: true);
                var principal = await AssertMemberEntryAsync(setup, tokens.Access!, binding, owner.Id);
                async Task Withdraw() => Assert.Equal(NoContent, await ActOnRequestAsync(employee, request, "withdraw"));
                var opening = await RegisteredOwnerRecoveryOpeningAsync(setup, principal, clock, Withdraw);
                var session = await OpenHttpDispatchSessionAsync(opening);
                return new(opening.Pin, opening.Consumer, session.Id.Value, Guid.NewGuid());
            }

            Task<Guid> OriginalOrganization(MemberToolScope scope) => (
                from activation in db.Set<MemberActivation>().AsNoTracking()
                join request in db.Set<MemberServiceRequest>().AsNoTracking() on activation.RequestId equals request.Id
                where activation.Id == scope.Pin.ActivationId && activation.GrantId == scope.Pin.GrantId
                select request.OrganizationId).SingleAsync();

            var publication = await PrepareEmployeeGrantPublicationAsync(setup, north, reviewer, employee,
                await EnableAsync(north, "North"));
            var local = await Open(north, publication);
            var remote = await Open(north, publication, alternate);
            var neighbor = await Open(south, await PrepareEmployeeGrantPublicationAsync(setup, south, reviewer, employee,
                await EnableAsync(south, "South")));
            var org = await OriginalOrganization(local);
            Assert.Equal(org, await OriginalOrganization(remote));
            var other = await OriginalOrganization(neighbor);
            Assert.NotEqual(org, other);

            var pause = new PauseBudgetWriter(race);
            await using var writer = await start(true, observer: pause);
            var services = setup.Services;
            await BindMaintenanceInstallationAsync(db, services, org);
            Assert.Equal(0L, await AssertEmployeeBudgetAsync(db, org));
            Assert.Equal(0L, await AssertEmployeeBudgetAsync(db, other));
            var observer = services.GetRequiredService<MemberToolObserver>();
            foreach (var scope in new[] { local, remote, neighbor })
            {
                var pending = await observer.BeginAsync(scope, default);
                Assert.Equal(MemberToolStatus.Pending, pending.Status);
                var saved = await observer.CompleteAsync(scope, pending.Revision, ObserveDefinitions(EmployeeListDefinition), default);
                Assert.Equal(MemberToolStatus.Current, saved.Status);
                await AssertEmployeeBudgetDecisionAsync(db, scope.Pin.ActivationId, pending.Revision, "saved");
                await AssertEmployeeBudgetAsync(db, org);
                await AssertEmployeeBudgetAsync(db, other);
            }

            // Exercise the ordinary shared physical relations, including the shared SSI predicate locks.
            Assert.True(await db.Database.SqlQueryRaw<bool>("""
                SELECT (SELECT count(*) = 3 AND count(DISTINCT tableoid) = 1 FROM public."MemberToolObservations")
                   AND (SELECT count(*) = 2 AND count(DISTINCT tableoid) = 1 FROM public."SyntheticEmployeeBudgets") AS "Value"
                """).SingleAsync());
            var initial = await AssertEmployeeBudgetAsync(db, org);
            var neighborInitial = await AssertEmployeeBudgetAsync(db, other);
            var extra = MemberToolSnapshot.Create(ObserveDefinitions(BudgetListing), null).Encode().LongLength;
            await SetEmployeeBudgetAsync(db, org, initial + extra);
            var neighborLimit = neighborInitial + extra + 4096;
            await SetEmployeeBudgetAsync(db, other, neighborLimit);

            var beforeLocal = await ReadToolObservationCompletionAsync(db, local);
            var beforeRemote = await ReadToolObservationCompletionAsync(db, remote);
            var beforeNeighbor = await ReadToolObservationCompletionAsync(db, neighbor);
            var localPending = await observer.BeginAsync(local, default);
            Assert.Equal(MemberToolStatus.Pending, localPending.Status);
            var installation = services.GetRequiredService<MemberToolMaintenanceGate>().InstallationId;
            var plan = new BudgetPlan(db.Database.GetDbConnection().Database, Environment.ProcessId, installation,
                clock.Now, remote.Pin, remote.Consumer, remote.SessionId);
            Signal(race.Name + ".plan", JsonSerializer.Serialize(plan));
            var remoteRevision = Guid.Parse(await AwaitSignalAsync(race.Name + ".ready"));

            // Both listings are between pages: neither process may hold an activation or organization lock.
            await AssertNoHeldSlotAsync(db);
            await AssertNoBudgetLocksAsync(db);
            Task<string> LocalWrite() => CompleteBudgetRaceAsync(writer.Services, local, localPending.Revision,
                MemberToolOperation.Complete);
            Task<string> RemoteWrite()
            {
                Signal(race.Name + ".start", "go");
                return AwaitSignalAsync(race.Name + ".result");
            }
            if (!race.OperatorFirst) pause.Arm();
            var first = race.OperatorFirst ? RemoteWrite() : LocalWrite();
            Assert.Equal("held", await AwaitSignalAsync(race.Name + ".held"));
            var second = race.OperatorFirst ? LocalWrite() : RemoteWrite();

            string neighborOutcome;
            try
            {
                await WaitForBudgetWritersAsync(db, org, race, first, second);
                Assert.Equal(initial, await AssertEmployeeBudgetAsync(db, org));
                neighborOutcome = await ReplaceBudgetNeighborAsync(services, db, neighbor, beforeNeighbor, race.BeforeCommit);
                var neighborUsed = await AssertEmployeeBudgetAsync(db, other);
                Assert.Equal(neighborOutcome == "saved" ? neighborInitial + extra : neighborInitial, neighborUsed);
                Assert.Equal(initial, await AssertEmployeeBudgetAsync(db, org));
                await WaitForBudgetWritersAsync(db, org, race, first, second);
            }
            finally { Signal(race.Name + ".release", "release"); }

            var firstResult = await first;
            var secondResult = await second;
            var interrupted = new[] { firstResult, secondResult, neighborOutcome }.Count(s => s == "40001");
            if (!race.BeforeCommit)
                Assert.Equal(("current", "unavailable", "saved"), (firstResult, secondResult, neighborOutcome));
            Assert.InRange(interrupted, 0, 1);
            Assert.True((firstResult, secondResult) is ("current", "unavailable") or ("40001", "current") or ("current", "40001"));
            await VerifyBudgetWriterAsync(db, local, localPending.Revision, beforeLocal, race.OperatorFirst ? secondResult : firstResult);
            await VerifyBudgetWriterAsync(db, remote, remoteRevision, beforeRemote, race.OperatorFirst ? firstResult : secondResult);
            Assert.Equal(initial + extra, await AssertEmployeeBudgetAsync(db, org));
            Assert.Equal(neighborOutcome == "saved" ? neighborInitial + extra : neighborInitial,
                await AssertEmployeeBudgetAsync(db, other));
            await AssertNoHeldSlotAsync(db);
            await AssertNoBudgetLocksAsync(db);
            if (race.BeforeCommit)
                Signal(race.OperatorFirst ? "budget.control-reverse" : "budget.control",
                    firstResult == "40001" ? "first-40001" : secondResult == "40001"
                    ? "second-40001" : neighborOutcome == "40001" ? "neighbor-40001" : "committed");
            Signal(race.Name + ".checked", "checked");

            if (race.OperatorFirst && !race.BeforeCommit)
            {
                await CheckBusyBudgetAsync(services, db, org, remote, clock);
                await CheckBudgetReplayAfterRetirementAsync(services, db, org, local, localPending.Revision, initial + extra, extra);
                Assert.Equal(neighborInitial + extra, await AssertEmployeeBudgetAsync(db, other));
            }
            AssertNoClusterCalls(setup);
            AssertNoClusterCalls(writer);
            if (!race.BeforeCommit)
                Signal(race.OperatorFirst ? "budget.admission-operator-first" : "budget.admission-recorder-first", "saved-full");
        }, dcr: false, memberHttpCoverage: true, configureStartup: config =>
        {
            config["Organizations:MemberToolObservationsEnabled"] = "true";
            config[$"{MemberToolReviewLimits.Section}:Default"] = RehearsalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }, maintenance: true, budget: true);

    private static async Task<string> ReplaceBudgetNeighborAsync(IServiceProvider services, KoratDbContext db,
        MemberToolScope scope, MemberToolObservation prior, bool control)
    {
        // The two admission runs use the serving facade, including its live read witness.
        // The shared-table control observes the SQLSTATE that this facade normally hides.
        var observer = services.GetRequiredService<MemberToolObserver>();
        Task<MemberToolReading> Read() => control ? ObserveBudgetAsync(services, scope, MemberToolOperation.Read)
            : observer.ReadAsync(scope, default);
        try
        {
            var initial = await Read();
            Assert.Equal(MemberToolStatus.Current, initial.Status);
            Assert.Equal(prior.SnapshotId, initial.SnapshotId);
            var pending = control ? await ObserveBudgetAsync(services, scope, MemberToolOperation.Begin)
                : await observer.BeginAsync(scope, default);
            Assert.Equal(MemberToolStatus.Pending, pending.Status);
            var replaced = control ? await ObserveBudgetAsync(services, scope, MemberToolOperation.Complete, pending.Revision, BudgetListing)
                : await observer.CompleteAsync(scope, pending.Revision, ObserveDefinitions(BudgetListing), default);
            Assert.Equal(MemberToolStatus.Current, replaced.Status);
            await AssertEmployeeBudgetDecisionAsync(db, scope.Pin.ActivationId, pending.Revision, "saved");
            var retained = await ReadToolObservationCompletionAsync(db, scope);
            Assert.Equal(prior.SnapshotId, retained.PreviousId);
            Assert.NotEqual(prior.SnapshotId, retained.SnapshotId);
            var read = await Read();
            Assert.Equal(MemberToolStatus.Current, read.Status);
            Assert.Equal(retained.SnapshotId, read.SnapshotId);
            return "saved";
        }
        catch (Exception e) when (e.GetBaseException() is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure })
        {
            AssertToolObservationReviewAgeSlots(prior, await ReadToolObservationCompletionAsync(db, scope));
            return "40001";
        }
    }

    private static async Task VerifyBudgetWriterAsync(KoratDbContext db, MemberToolScope scope, Guid revision,
        MemberToolObservation before, string result)
    {
        var retained = await ReadToolObservationCompletionAsync(db, scope);
        switch (result)
        {
            case "40001":
                AssertToolObservationReviewAgeSlots(before, retained);
                Assert.Equal("pending", retained.Status);
                Assert.Equal(revision, retained.Revision);
                Assert.False(await db.Database.SqlQuery<bool>($"""
                    SELECT EXISTS (SELECT 1 FROM public."SyntheticEmployeeBudgetDecisions"
                        WHERE "ActivationId" = {scope.Pin.ActivationId} AND "Revision" = {revision}) AS "Value"
                    """).SingleAsync());
                break;
            case "current":
                Assert.Equal("current", retained.Status);
                Assert.Equal(before.SnapshotId, retained.PreviousId);
                Assert.Equal(before.Snapshot, retained.Previous);
                Assert.NotEqual(before.SnapshotId, retained.SnapshotId);
                await AssertEmployeeBudgetDecisionAsync(db, scope.Pin.ActivationId, revision, "saved");
                break;
            case "unavailable":
                AssertToolObservationReviewAgeSlots(before, retained);
                Assert.Equal("unavailable", retained.Status);
                Assert.NotEqual(revision, retained.Revision);
                Assert.False(retained.CanCompare);
                await AssertEmployeeBudgetDecisionAsync(db, scope.Pin.ActivationId, revision, "full");
                break;
            default: throw new InvalidOperationException("Unexpected writer outcome");
        }
    }
}
