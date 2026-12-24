using System.Data.Common;
using System.Net.Http.Json;
using System.Text.Json;
using Korat.Cloud.Security.Audit;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task EmployeeGrantReviewWithholdsDetailsUntilAuditCanCommit() =>
        WithRenewalHostsAsync(async (writer, reader, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var viewer = await SignInAsync(reader, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, employee);
            using var tokenClient = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var publication = await PrepareEmployeeGrantPublicationAsync(writer, owner, reviewer, employee, space);
            var issued = await IssueEmployeeGrantAsync(reader, browser, tokenClient, owner, employee, publication);
            await using var db = Database(writer);
            var before = await db.AuditChainHead.AsNoTracking().SingleAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using (var competingWriter = await db.Database.BeginTransactionAsync(timeout.Token))
            {
                await db.Database.ExecuteSqlRawAsync("""SELECT "Id" FROM "AuditChainHead" WHERE "Id" = 1 FOR UPDATE""", timeout.Token);
                foreach (var path in new[] { EmployeeGrantInventoryPath(viewer), EmployeeGrantDetailPath(viewer, issued.Binding),
                    EmployeeGrantRequestPath(viewer, issued.Request.Id) })
                {
                    using var response = await viewer.Client.GetAsync(path, timeout.Token);
                    Assert.Equal(ServiceUnavailable, response.StatusCode);
                    AssertPrivateEmployeeGrantResponse(response);
                    Assert.Empty(await response.Content.ReadAsByteArrayAsync(timeout.Token));
                }
                await competingWriter.RollbackAsync(timeout.Token);
            }
            Assert.Equivalent(before, await db.AuditChainHead.AsNoTracking().SingleAsync(), strict: true);
            Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.EmployeeGrantReview));
            await AssertEmployeeGrantDetailAsync(viewer, issued, space, db, clock);
            Assert.Equal(before.LastSeq + 1, await db.AuditChainHead.AsNoTracking().Select(h => h.LastSeq).SingleAsync());
        }, observeMemberTools: true);

    [Fact]
    public Task EmployeeGrantReviewDiscardsTheCardWhenWithdrawalCommitsDuringTheRead() =>
        AssertWithdrawalDuringEmployeeGrantReadAsync(byRequest: false);

    [Fact]
    public Task EmployeeGrantRequestDiscardsTheCardWhenWithdrawalCommitsDuringTheRead() =>
        AssertWithdrawalDuringEmployeeGrantReadAsync(byRequest: true);

    private async Task AssertWithdrawalDuringEmployeeGrantReadAsync(bool byRequest)
    {
        var pause = new PauseBeforeReviewAppend();
        await WithRenewalHostsAsync(async (writer, reader, _) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, employee);
            using var tokenClient = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var publication = await PrepareEmployeeGrantPublicationAsync(writer, owner, reviewer, employee, space);
            var current = await IssueEmployeeGrantAsync(reader, browser, tokenClient, owner, employee, publication);
            using var viewer = await SignInAsync(reader, "owner");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            // Release the competing read only after withdrawal through the normal
            // HTTP route has committed. Nothing in the read may block withdrawal.
            pause.Armed = true;
            var path = byRequest ? EmployeeGrantRequestPath(viewer, current.Request.Id) : EmployeeGrantDetailPath(viewer, current.Binding);
            var pending = viewer.Client.GetAsync(path, timeout.Token);
            try
            {
                Assert.Same(pause.Reached.Task,
                    await Task.WhenAny(pause.Reached.Task, pending).WaitAsync(timeout.Token));
                Assert.Equal(NoContent, await ActOnRequestAsync(employee, current.Request, "withdraw").WaitAsync(timeout.Token));
            }
            finally { pause.Resume.TrySetResult(); }

            using var response = await pending;
            Assert.Equal(NotFound, response.StatusCode);
            AssertPrivateEmployeeGrantResponse(response);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync());
            await using var db = Database(writer);
            Assert.False(await db.AuditEvents.AnyAsync(x => x.Action == AuditActions.EmployeeGrantReview));
        }, observer: pause, observeMemberTools: true);
    }

    private sealed class PauseBeforeReviewAppend : DbCommandInterceptor
    {
        public volatile bool Armed;
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Armed && command.CommandText.Contains("\"AuditChainHead\"") &&
                command.CommandText.Contains("FOR UPDATE") && Reached.TrySetResult())
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            return result;
        }
    }

    [Fact]
    public async Task EmployeeGrantReviewRejectsPartialPagesWhenTheRegistrationReadFails()
    {
        var fault = new UnreadableRegistryPage();
        await WithRenewalHostsAsync(async (writer, reader, _) =>
        {
            const string second = "synthetic-second-editor";
            await RegisterConsentClientAsync(writer, second);
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, employee);
            using var tokenClient = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var publication = await PrepareEmployeeGrantPublicationAsync(writer, owner, reviewer, employee, space);
            var a = await IssueEmployeeGrantAsync(reader, browser, tokenClient, owner, employee, publication);
            var b = await IssueEmployeeGrantAsync(reader, browser, tokenClient, owner, employee, publication, second);
            await using var db = Database(reader);
            fault.Armed = true;
            using var response = await owner.Client.GetAsync(EmployeeGrantInventoryPath(owner));
            Assert.Equal(2, fault.Reads);
            Assert.Equal(ServiceUnavailable, response.StatusCode);
            AssertPrivateEmployeeGrantResponse(response);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync());
            Assert.False(await db.AuditEvents.AnyAsync(x => x.Action == AuditActions.EmployeeGrantReview));
            fault.Armed = false;
            await AssertEmployeeGrantStatusAsync(owner.Client, EmployeeGrantDetailPath(owner, a.Binding), OK);
            await AssertEmployeeGrantStatusAsync(owner.Client, EmployeeGrantDetailPath(owner, b.Binding), OK);
        }, observer: fault, observeMemberTools: true);
    }

    // A real edit invalidates the application before it can be selected. Model
    // a storage read failure instead, without changing either registration.
    private sealed class UnreadableRegistryPage : DbCommandInterceptor
    {
        public bool Armed { get; set; }
        public int Reads { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Armed && command.CommandText.Contains("FROM \"OpenIddictApplications\"") &&
                command.CommandText.Contains("jsonb_typeof") && ++Reads == 2)
                command.CommandText = "SELECT CAST('[' AS jsonb)";
            return new(result);
        }
    }

    [Fact]
    public Task EmployeeGrantReviewShowsOnlyTheVerifiedLocalExecutionRevision() =>
        WithLocalProfileActivationAsync(async (db, _, clock, key, profile, _) =>
        {
            await using var app = await StartConsentHostAsync(db.Database.GetConnectionString()!, clock: clock,
                observeMemberTools: true);
            app.Configuration[RequestSwitch] = "true";
            using var owner = await SignInAsync(app, "owner");
            var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == key.ActivationId);
            var path = $"{EmployeeGrantReviewRoute}/{key.ActivationId:D}?accountId={owner.Id:D}&grantId={activation.GrantId}";
            var response = await owner.Client.GetFromJsonAsync<JsonElement>(path);
            var actions = response.GetProperty("actionList");
            AssertEmployeeGrantProperties(actions, "status", "lastCompletedAt");
            Assert.Equal("unsupported", actions.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, actions.GetProperty("lastCompletedAt").ValueKind);
            var card = response.GetProperty("grant");
            AssertEmployeeGrantCardProperties(card);
            Assert.Equal("localProfile", card.GetProperty("mode").GetString());
            var registered = await db.Set<OrganizationPublisherProfile>().AsNoTracking().SingleAsync(r => r.ProfileId == profile);
            Assert.Equal(registered.Revision, card.GetProperty("executionBinding").GetGuid());
            Assert.DoesNotContain(profile.ToString("D"), card.GetRawText());
            Assert.DoesNotContain("synthetic-launch-marker", card.GetRawText());

            Assert.Equal(1, await db.Set<OrganizationPublisherProfile>().Where(p => p.ProfileId == profile)
                .ExecuteUpdateAsync(set => set.SetProperty(p => p.Revision, Guid.NewGuid())));
            await AssertEmployeeGrantStatusAsync(owner.Client, path, NotFound);
            await AssertEmployeeGrantInventoryAsync(owner, clock);
        });
}
