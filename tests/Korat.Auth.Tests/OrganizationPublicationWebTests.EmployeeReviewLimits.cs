using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public void EmployeeReviewLimitsAreExplicitScopedAndFrozenAtStartup()
    {
        var org = Guid.NewGuid();
        var other = Guid.NewGuid();
        const string section = MemberToolReviewLimits.Section;
        using var settings = new ConfigurationManager();
        Assert.Null(MemberToolReviewLimits.Read(settings).For(org));
        settings[$"{section}:{org:D}"] = "5";
        var scoped = MemberToolReviewLimits.Read(settings);
        Assert.Null(scoped.For(other));
        settings[$"{section}:Default"] = "120";
        settings[$"{section}:{org:D}"] = "10";
        var updated = MemberToolReviewLimits.Read(settings);
        Assert.Equal(TimeSpan.FromSeconds(10), updated.For(org));
        Assert.Equal(TimeSpan.FromMinutes(2), updated.For(other));
        Assert.Equal(TimeSpan.FromSeconds(5), scoped.For(org));
        Assert.Null(scoped.For(other));
    }

    [Fact]
    public void EmployeeReviewLimitsRejectMalformedSettingsWithoutEnablingCapture()
    {
        foreach (var (suffix, value) in new[]
        {
            ("", "5"), (":Default", "0"), (":Default", " 1"), (":Default", "-1"),
            (":Default", "1.25"), (":Default", "2147483648"), (":Default", ""),
            (":Default:nested", "30"), (":not-an-organization", "5"),
            ($":{Guid.Empty:D}", "60"), ($":{Guid.NewGuid():N}", "60"),
            ($":{Guid.NewGuid():D}", "unlimited")
        })
        {
            using var settings = new ConfigurationManager();
            settings[MemberToolReviewLimits.Section + suffix] = value;
            Assert.Throws<InvalidOperationException>(() => MemberToolReviewLimits.Read(settings));
        }
    }

    [Fact]
    public void EmployeeReviewLimitsExcludeUnknownFutureInfiniteAndExpiredDates()
    {
        var now = DateTimeOffset.UnixEpoch;
        var period = TimeSpan.FromSeconds(30);
        var end = now + period;
        DateTimeOffset? Deadline(DateTimeOffset? start, DateTimeOffset at) =>
            OrganizationPublications.ReviewDeadline(start, period, at);
        Assert.Equal(end, Deadline(now, now));
        Assert.Equal(end, Deadline(now, end.AddTicks(-1)));
        Assert.Null(Deadline(now, end));
        Assert.Null(Deadline(now, end.AddTicks(1)));
        Assert.Null(Deadline(null, now));
        Assert.Null(Deadline(now.AddTicks(1), now));
        Assert.Null(Deadline(DateTimeOffset.MinValue, DateTimeOffset.MinValue));
        Assert.Null(Deadline(DateTimeOffset.MaxValue, DateTimeOffset.MaxValue));
        Assert.Null(Deadline(DateTimeOffset.MaxValue - period, DateTimeOffset.MaxValue.AddTicks(-1)));
        Assert.Null(Deadline(DateTimeOffset.MaxValue.AddTicks(-5), DateTimeOffset.MaxValue.AddTicks(-1)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task EmployeeReviewLimitsApplyTheAuthorizedOrganizationsOverride(bool shorter) =>
        WithEmployeeListStatusAsync(async card =>
        {
            var accepted = await ReadReviewAgeObservationAsync(card);
            var captured = Assert.IsType<DateTimeOffset>(accepted.SnapshotCapturedAt);
            card.Clock.Now = captured.AddSeconds(10);
            using var detail = await card.GetAsync();
            if (shorter)
            {
                await AssertReviewAgeRefreshRequiredAsync(card, detail, actions: false);
                Assert.Empty(card.Reads.Calls);
            }
            else
            {
                var root = await ReadReviewAgeResponseAsync(card, detail, "verified");
                Assert.True(root.GetProperty("recheckAt").GetDateTimeOffset() <= captured.AddSeconds(45));
                Assert.Equal(["observer", "worker", "observer", "worker"], card.Reads.Calls);
            }
        }, reviewSeconds: shorter ? 45 : 3, ownerReviewSeconds: shorter ? 3 : 45);

    [Fact]
    public Task EmployeeReviewLimitsSeparateTwoOrganizationsOnOneHost()
    {
        Guid? shorter = null;
        return WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            await using var writer = await start(true);
            using var north = await SignInAsync(writer, "owner");
            using var south = await SignInAsync(writer, "other-owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, employee);
            using var tokenClient = CreateRenewalClient(writer);

            async Task<(MemberToolScope Scope, LiveMemberBinding Binding)> Prepare(Account owner, string name)
            {
                var space = await EnableAsync(owner, name);
                var publication = await PrepareEmployeeGrantPublicationAsync(writer, owner, reviewer, employee, space);
                var request = await RequestRenewalApprovalAsync(browser, owner, employee, publication, offline: true);
                var tokens = await ExchangeRenewalCodeAsync(tokenClient, await ConfirmRenewalAsync(browser, request));
                AssertRenewalSuccess(tokens, offline: true);
                var binding = await ValidateRenewalMemberAsync(writer, tokens.Access!, request, accessOffline: true);
                var principal = await AssertMemberEntryAsync(writer, tokens.Access!, binding, owner.Id);
                async Task Withdraw() => Assert.Equal(NoContent, await ActOnRequestAsync(employee, request, "withdraw"));
                var opening = await RegisteredOwnerRecoveryOpeningAsync(writer, principal, clock, Withdraw);
                var session = await OpenHttpDispatchSessionAsync(opening);
                return (new MemberToolScope(opening.Pin, opening.Consumer, session.Id.Value, Guid.NewGuid()), binding);
            }

            var a = await Prepare(north, "North");
            var b = await Prepare(south, "South");
            shorter = a.Binding.Approval.Client.Session.Organization.Value;
            Assert.NotEqual(shorter.Value, b.Binding.Approval.Client.Session.Organization.Value);
            // Both captures and all review decisions use the same installed policy.
            await using var host = await start(true);
            await using var db = Database(host);
            var observer = host.Services.GetRequiredService<MemberToolObserver>();
            using var ownerA = await SignInAsync(host, "owner");
            using var ownerB = await SignInAsync(host, "other-owner");
            foreach (var scope in new[] { a.Scope, b.Scope })
            {
                var attempt = await observer.BeginAsync(scope, default);
                Assert.Equal(MemberToolStatus.Pending, attempt.Status);
                await AssertToolObservationCompletionAsync(db, observer, scope, attempt.Revision,
                    ObserveDefinitions(EmployeeListDefinition));
            }
            var rowA = await ReadToolObservationCompletionAsync(db, a.Scope);
            var rowB = await ReadToolObservationCompletionAsync(db, b.Scope);
            var at = Assert.IsType<DateTimeOffset>(rowB.SnapshotCapturedAt);
            async Task CheckCard(Account viewer, LiveMemberBinding binding, string status)
            {
                using var response = await viewer.Client.GetAsync(EmployeeGrantDetailPath(viewer, binding));
                Assert.Equal(OK, response.StatusCode);
                AssertPrivateEmployeeGrantResponse(response);
                using var body = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
                var action = body.RootElement.GetProperty("actionList");
                Assert.Equal(status, action.GetProperty("status").GetString());
                Assert.Equal(status == "refreshRequired", action.GetProperty("lastCompletedAt").ValueKind == JsonValueKind.Null);
            }
            clock.Now = at.AddSeconds(1);
            await CheckCard(ownerA, a.Binding, "observed");
            await CheckCard(ownerB, b.Binding, "observed");
            Assert.Equal(rowA.SnapshotId, (await observer.ReadAsync(a.Scope, default)).SnapshotId);
            clock.Now = at.AddSeconds(40);
            await CheckCard(ownerA, a.Binding, "refreshRequired");
            await CheckCard(ownerB, b.Binding, "observed");
            Assert.Equal(MemberToolStatus.Unavailable, (await observer.ReadAsync(a.Scope, default)).Status);
            Assert.Equal(rowB.SnapshotId, (await observer.ReadAsync(b.Scope, default)).SnapshotId);
            await AssertEmployeeGrantStatusAsync(ownerA.Client, EmployeeGrantDetailPath(ownerA, b.Binding), NotFound);
            await AssertEmployeeGrantStatusAsync(ownerB.Client, EmployeeGrantDetailPath(ownerB, a.Binding), NotFound);
            AssertNoClusterCalls(host);
        }, dcr: false, memberHttpCoverage: true, configureStartup: settings =>
        {
            if (shorter is not { } id) return;
            settings["Organizations:MemberToolObservationsEnabled"] = "true";
            settings[$"{MemberToolReviewLimits.Section}:Default"] = "120";
            settings[$"{MemberToolReviewLimits.Section}:{id:D}"] = "30";
        });
    }

    [Fact]
    public Task EmployeeReviewLimitsSlowApplicationClockCannotExtendDatabaseLifetime() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var accepted = await ReadReviewAgeObservationAsync(card);
            var captured = Assert.IsType<DateTimeOffset>(accepted.SnapshotCapturedAt);
            var deadline = captured.AddSeconds(2);
            // The owner signed in at the fixture's current time. Never move it
            // backward across sign-in just to simulate an application clock lag.
            Assert.True(card.Clock.Now < deadline);
            // Wait for PostgreSQL to cross the boundary while the application clock stands still.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (await card.Db.Database.SqlQueryRaw<DateTimeOffset>(
                """SELECT clock_timestamp() AS "Value" """).SingleAsync(timeout.Token) < deadline)
                await Task.Delay(50, timeout.Token);
            Assert.True(card.Clock.Now < deadline);
            using var detail = await card.GetAsync();
            await AssertReviewAgeRefreshRequiredAsync(card, detail, actions: false);
            Assert.Empty(card.Reads.Calls);
        }, reviewSeconds: 2);
}
