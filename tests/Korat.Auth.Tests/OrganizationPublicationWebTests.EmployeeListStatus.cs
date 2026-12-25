using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task EmployeeListStatusVerifiesOnlyTheExactAlternatingWitnesses() =>
        WithEmployeeListStatusAsync(async card =>
        {
            using var response = await card.GetAsync();
            await card.AssertStatusAsync(response, "verified");
            Assert.Equal(["observer", "worker", "observer", "worker"], card.Reads.Calls);
        });

    [Fact]
    public Task EmployeeListStatusKeepsAnObservationWithoutAStreamHistorical() =>
        WithEmployeeListStatusAsync(async card =>
        {
            using var response = await card.GetAsync();
            await card.AssertStatusAsync(response, "observed");
            Assert.Empty(card.Reads.Calls);
        }, stream: false);

    [Theory]
    [InlineData("changed")]
    [InlineData("unavailable")]
    [InlineData("failed")]
    public Task EmployeeListStatusRejectsChangedOrUnavailableWorker(string fault) =>
        WithEmployeeListStatusAsync(async card =>
        {
            card.Reads.LastWorker = stamp => fault switch
            {
                "changed" => Task.FromResult<MemberToolWorkerStamp?>(stamp with { ChangeVersion = Guid.NewGuid() }),
                "unavailable" => Task.FromResult<MemberToolWorkerStamp?>(null),
                _ => Task.FromException<MemberToolWorkerStamp?>(new InvalidOperationException("synthetic worker fault"))
            };
            using var response = await card.GetAsync();
            await card.AssertStatusAsync(response, "unconfirmed");
            Assert.Equal(["observer", "worker", "observer", "worker"], card.Reads.Calls);
        });

    [Fact]
    public Task EmployeeListStatusBoundsAnUnresponsiveWorker() =>
        WithEmployeeListStatusAsync(async card =>
        {
            // Simulate a peer ignoring cancellation. The response must not wait for it.
            var late = new TaskCompletionSource<MemberToolWorkerStamp?>(TaskCreationOptions.RunContinuationsAsynchronously);
            card.Reads.LastWorker = _ => late.Task;
            try
            {
                using var response = await card.GetAsync().WaitAsync(TimeSpan.FromSeconds(5));
                await card.AssertStatusAsync(response, "unconfirmed");
                Assert.Equal(["observer", "worker", "observer", "worker"], card.Reads.Calls);
                Assert.True(card.Reads.FirstBudget.IsCancellationRequested);
            }
            finally { late.TrySetResult(null); }
        });

    [Theory]
    [InlineData("head")]
    [InlineData("gap")]
    [InlineData("pending")]
    [InlineData("repeated")]
    public Task EmployeeListStatusRechecksUnchangedSnapshotAfterInterruption(string interruption) =>
        WithEmployeeListStatusAsync(async card =>
        {
            var completed = card.CompletedAt;
            using var response = await card.WhileSuspendedAsync(async () =>
            {
                var key = card.Reads.Key;
                if (interruption is "pending" or "repeated")
                {
                    var attempt = await card.Observer.BeginAsync(card.Scope, default);
                    Assert.Equal(MemberToolStatus.Pending, attempt.Status);
                    Assert.NotEqual(key.Revision, attempt.Revision);
                    if (interruption == "repeated")
                    {
                        var repeated = await card.Observer.CompleteAsync(card.Scope, attempt.Revision,
                            ObserveDefinitions(EmployeeListDefinition), default);
                        Assert.Equal(MemberToolStatus.Current, repeated.Status);
                        Assert.Equal(key.SnapshotId, repeated.SnapshotId);
                    }
                }
                else
                {
                    // These independently durable markers precede any change to the observation.
                    if (interruption == "head")
                        card.Db.Add(new MemberToolReadHead
                        {
                            ActivationId = key.Pin.ActivationId, GrantId = key.Pin.GrantId, Revision = Guid.NewGuid()
                        });
                    else
                        card.Db.Add(new MemberToolStreamGap { SessionId = key.SessionId, StreamId = key.StreamId });
                    await card.Db.SaveChangesAsync();
                }
                var row = await card.Db.Set<MemberToolObservation>().AsNoTracking().SingleAsync();
                Assert.Equal(key.SnapshotId, row.SnapshotId);
                if (interruption is "head" or "gap") Assert.Equal(key.Revision, row.Revision);
                if (interruption == "repeated")
                {
                    completed = Assert.IsType<DateTimeOffset>(row.LastCompletedAt);
                    Assert.True(completed > card.CompletedAt);
                    card.Clock.Now = completed.AddSeconds(1);
                }
            });
            await card.AssertStatusAsync(response, "unconfirmed", completed);
        });

    [Fact]
    public Task EmployeeListStatusWithdrawalFinishesWhileWorkerIsSuspended() =>
        WithEmployeeListStatusAsync(async card =>
        {
            using var response = await card.WhileSuspendedAsync(card.Withdraw);
            Assert.Equal(NotFound, response.StatusCode);
            AssertPrivateEmployeeGrantResponse(response);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync());
            Assert.False(await card.Db.AuditEvents.AnyAsync(e => e.Action == AuditActions.EmployeeGrantReview));
        });

    [Fact]
    public Task EmployeeListStatusDropsTheCardIfOwnerSignsOutDuringTheCheck() =>
        WithEmployeeListStatusAsync(async card =>
        {
            using var response = await card.WhileSuspendedAsync(async () =>
            {
                Assert.Equal(1, await card.Db.AuthSessions.Where(s => s.Id == card.ViewerSession)
                    .ExecuteUpdateAsync(x => x.SetProperty(s => s.RevokedAt, card.Clock.Now)));
            });
            Assert.Equal(Forbidden, response.StatusCode);
            AssertPrivateEmployeeGrantResponse(response);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync());
            Assert.False(await card.Db.AuditEvents.AnyAsync(e => e.Action == AuditActions.EmployeeGrantReview));
        });

    [Theory]
    [InlineData("sealed")]
    [InlineData("untracked")]
    [InlineData("drained")]
    [InlineData("closed")]
    [InlineData("finished")]
    [InlineData("disconnected")]
    public Task EmployeeListStatusRequiresTheSameLiveConnectionAtTheEnd(string change) =>
        WithEmployeeListStatusAsync(async card =>
        {
            using var response = await card.WhileSuspendedAsync(async () =>
            {
                var key = card.Reads.Key;
                var db = card.Db;
                var rows = change switch
                {
                    "sealed" => await db.Set<MemberSessionReceipt>().Where(x => x.SessionId == key.SessionId)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.Sealed, true)),
                    "untracked" => await db.Set<MemberSessionReceipt>().Where(x => x.SessionId == key.SessionId)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.HttpExecutionCount, (int?)null)),
                    "drained" => await db.Set<MemberReceiverStop>().Where(x => x.Handle == key.Handle)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.DrainedAt, card.Clock.Now)),
                    "closed" => await db.Set<MemberConsumerRegistration>().Where(x => x.Handle == key.Handle)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.Closed, true)),
                    "finished" => await db.Set<MemberHttpExecution>().Where(x => x.SessionId == key.SessionId)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.ConfirmedAt, card.Clock.Now)),
                    "disconnected" => await db.Set<MemberToolStream>().Where(x => x.SessionId == key.SessionId)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.Connected, false)),
                    _ => throw new ArgumentOutOfRangeException(nameof(change))
                };
                Assert.Equal(1, rows);
            });
            await card.AssertStatusAsync(response, "unconfirmed");
        });

    private sealed record EmployeeListCard(Account Owner, Guid ViewerSession, string Path, KoratDbContext Db,
        DateTimeOffset CompletedAt, EmployeeListReads Reads, Func<Task> Withdraw,
        MemberToolObserver Observer, MemberToolScope Scope, ReviewClock Clock, IServiceProvider WriterServices,
        string? OtherPath, ApprovedOpening Opening, IServiceProvider ReaderServices)
    {
        internal MemberToolRetirement Retirement => WriterServices.GetRequiredService<MemberToolRetirement>();
        internal MemberToolMaintenanceGate MaintenanceGate => WriterServices.GetRequiredService<MemberToolMaintenanceGate>();

        internal Task<HttpResponseMessage> GetAsync() => Owner.Client.GetAsync(Path);

        internal async Task<HttpResponseMessage> WhileSuspendedAsync(Func<Task> change)
        {
            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Reads.LastWorker = async stamp =>
            {
                paused.SetResult();
                await resume.Task;
                return stamp;
            };
            var request = GetAsync();
            try
            {
                Assert.Same(paused.Task, await Task.WhenAny(paused.Task, request).WaitAsync(TimeSpan.FromSeconds(10)));
                await change().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(request.IsCompleted);
                Assert.False(Reads.FirstBudget.IsCancellationRequested);
            }
            finally { resume.TrySetResult(); }
            return await request;
        }

        internal async Task AssertStatusAsync(HttpResponseMessage response, string status, DateTimeOffset? completedAt = null)
        {
            Assert.Equal(OK, response.StatusCode);
            AssertPrivateEmployeeGrantResponse(response);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
            var root = json.RootElement;
            AssertEmployeeGrantProperties(root, "accountId", "checkedAt", "recheckAt", "grant", "actionList");
            AssertEmployeeGrantCardProperties(root.GetProperty("grant"));
            var evidence = root.GetProperty("actionList");
            AssertEmployeeGrantProperties(evidence, "status", "lastCompletedAt");
            Assert.Equal(status, evidence.GetProperty("status").GetString());
            var completed = evidence.GetProperty("lastCompletedAt").GetDateTimeOffset();
            Assert.Equal(TimeSpan.Zero, completed.Offset);
            Assert.Equal(completedAt ?? CompletedAt, completed);
            Assert.True(completed < root.GetProperty("checkedAt").GetDateTimeOffset());
            var audit = await Db.AuditEvents.AsNoTracking().SingleAsync(e => e.Action == AuditActions.EmployeeGrantReview);
            using var detail = JsonDocument.Parse(audit.DetailsJson!);
            AssertEmployeeGrantProperties(detail.RootElement, "organizationId", "activationIds", "actionListStatus");
            Assert.Equal(status, detail.RootElement.GetProperty("actionListStatus").GetString());
        }
    }
}
