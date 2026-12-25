using System.Net.Http.Json;
using System.Text.Json;
using Korat.Cloud.Security.Audit;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task EmployeeMaintenanceOwnerReviewSurvivesRetirement() =>
        WithEmployeeListStatusAsync(async card =>
        {
            const int reviewSeconds = 24;
            var accepted = await ReadReviewAgeObservationAsync(card);
            var previousDeadline = Assert.IsType<DateTimeOffset>(accepted.PreviousCapturedAt).AddSeconds(reviewSeconds);
            var currentDeadline = Assert.IsType<DateTimeOffset>(accepted.SnapshotCapturedAt).AddSeconds(reviewSeconds);
            var previousBytes = Assert.IsType<byte[]>(accepted.Previous).LongLength;
            Assert.NotNull(accepted.PreviousId);
            var organization = accepted.OrganizationId;
            var activationIds = new[] { card.Scope.Pin.ActivationId };
            var actionPath = ActionPath(card.Path);
            var searchPath = ActionSearchPath(card.Path);
            var currentTitle = "release new";

            async Task<JsonElement> PageAsync(string? after = null, bool search = false)
            {
                card.Reads.Calls.Clear();
                using var response = search
                    ? await card.Owner.Client.PostAsJsonAsync(searchPath, new { query = currentTitle, after })
                    : await card.Owner.Client.GetAsync(actionPath + (after is null ? "" : "&after=" + Uri.EscapeDataString(after)));
                var root = await ReadReviewAgeResponseAsync(card, response, "verified");
                Assert.Equal(card.CompletedAt, root.GetProperty("actionList").GetProperty("lastCompletedAt").GetDateTimeOffset());
                Assert.Equal(["observer", "worker", "observer", "worker"], card.Reads.Calls);
                return root.GetProperty("comparison");
            }

            async Task RejectCursorsAsync(string ordinaryCursor, string searchCursor)
            {
                card.Reads.Calls.Clear();
                await AssertNoActionPageAsync(card, actionPath + "&after=" + Uri.EscapeDataString(ordinaryCursor), Conflict);
                Assert.Equal(["observer", "worker", "observer", "worker"], card.Reads.Calls);
                await AssertSearchRejectedAsync(card, searchPath, JsonContent.Create(new { query = currentTitle, after = searchCursor }), Conflict);
                Assert.Equal(["observer", "worker", "observer", "worker"], card.Reads.Calls);
            }

            static void AssertCurrentOnly(JsonElement page, int count)
            {
                Assert.False(page.GetProperty("hasBaseline").GetBoolean());
                Assert.Equal(count, page.GetProperty("totalCount").GetInt32());
                Assert.All(page.GetProperty("rows").EnumerateArray(), row =>
                {
                    Assert.Equal("noBaseline", row.GetProperty("status").GetString());
                    Assert.Equal(JsonValueKind.Null, row.GetProperty("previous").ValueKind);
                    Assert.Empty(row.GetProperty("changes").EnumerateArray());
                });
                Assert.DoesNotContain("Release old", page.GetRawText());
                Assert.DoesNotContain("z_removed", page.GetRawText());
            }

            var original = await PageAsync();
            var originalSearch = await PageAsync(search: true);
            Assert.True(original.GetProperty("hasBaseline").GetBoolean());
            Assert.True(originalSearch.GetProperty("hasBaseline").GetBoolean());
            var pairCursor = Assert.IsType<string>(original.GetProperty("next").GetString());
            var pairSearchCursor = Assert.IsType<string>(originalSearch.GetProperty("next").GetString());
            Assert.True((await PageAsync(pairCursor)).GetProperty("hasBaseline").GetBoolean());
            Assert.True((await PageAsync(pairSearchCursor, search: true)).GetProperty("hasBaseline").GetBoolean());

            // PostgreSQL stamps both captures. Advance the application clock only
            // after the prior deadline has genuinely elapsed on the database clock.
            using var expiryWait = new CancellationTokenSource(TimeSpan.FromSeconds(reviewSeconds + 5));
            DateTimeOffset databaseNow;
            do
            {
                databaseNow = await card.Db.Database.SqlQueryRaw<DateTimeOffset>(
                    """SELECT clock_timestamp() AS "Value" """).SingleAsync(expiryWait.Token);
                if (databaseNow < previousDeadline) await Task.Delay(TimeSpan.FromMilliseconds(100), expiryWait.Token);
            } while (databaseNow < previousDeadline);
            card.Clock.Now = databaseNow.AddSeconds(1);
            Assert.True(card.Clock.Now < currentDeadline);
            await RejectCursorsAsync(pairCursor, pairSearchCursor);
            var current = await PageAsync();
            var currentSearch = await PageAsync(search: true);
            AssertCurrentOnly(current, ChangesUnionCount - 1);
            AssertCurrentOnly(currentSearch, 21);
            Assert.Contains("Release new 00", currentSearch.GetRawText());
            var priorCurrentCursor = Assert.IsType<string>(current.GetProperty("next").GetString());
            var priorCurrentSearchCursor = Assert.IsType<string>(currentSearch.GetProperty("next").GetString());
            AssertCurrentOnly(await PageAsync(priorCurrentCursor), ChangesUnionCount - 1);
            AssertCurrentOnly(await PageAsync(priorCurrentSearchCursor, search: true), 21);
            var retained = await ReadReviewAgeObservationAsync(card);
            Assert.Equal(accepted.PreviousId, retained.PreviousId);
            Assert.Equal(accepted.PreviousCapturedAt, retained.PreviousCapturedAt);
            Assert.Equal(accepted.Previous, retained.Previous);

            // Review the independent grant as well, so the chain includes a real
            // successful request for a grant outside the selected activation.
            var otherPath = Assert.IsType<string>(card.OtherPath);
            async Task<JsonElement> OtherGrantAsync()
            {
                card.Reads.Calls.Clear();
                using var response = await card.Owner.Client.GetAsync(otherPath);
                Assert.Equal(OK, response.StatusCode);
                AssertPrivateEmployeeGrantResponse(response);
                using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
                var root = document.RootElement;
                Assert.Equal("unconfirmed", root.GetProperty("actionList").GetProperty("status").GetString());
                Assert.Empty(card.Reads.Calls);
                var grant = root.GetProperty("grant");
                Assert.NotEqual(activationIds[0], grant.GetProperty("activationId").GetGuid());
                return grant.Clone();
            }
            var independentGrant = await OtherGrantAsync();
            Assert.Equal(4, await card.Db.Set<MemberConsentDecision>().CountAsync());
            Assert.Equal(2, await card.Db.Set<MemberServiceRequest>().CountAsync());
            Assert.Equal(2, await card.Db.Set<MemberActivation>().CountAsync());
            Assert.False(await card.Db.Set<MemberToolReadHead>().AnyAsync());
            Assert.True((await card.Db.Set<MemberToolStream>().AsNoTracking().SingleAsync()).Connected);
            Assert.Single(await card.Db.Set<MemberHttpExecution>().AsNoTracking().ToListAsync());
            var verifier = new AuditVerifier(card.WriterServices.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            var auditBefore = await verifier.VerifyAsync();
            Assert.True(auditBefore.Ok);
            Assert.True(auditBefore.CheckedCount > 0);
            var exactAuditPrefix = await card.Db.AuditEvents.AsNoTracking().OrderBy(e => e.Seq)
                .Select(e => e.RowHash).ToArrayAsync();
            var before = await CaptureMaintenanceOwnerStateAsync(card.Db);

            var preview = await card.Retirement.PreviewAsync(organization, activationIds, default);
            Assert.Equal(1, preview.DueCount);
            Assert.Equal(previousBytes, preview.DueBytes);
            Assert.Equal(0, preview.UnknownCount);
            Assert.Equal(0, preview.MismatchCount);
            Assert.Equal(0, preview.RetiredCount);
            Assert.Equal(before, await CaptureMaintenanceOwnerStateAsync(card.Db));

            var retirement = await card.Retirement.RetireBatchAsync(organization, activationIds, 1, default);
            Assert.Equal(1, retirement.RetiredCount);
            Assert.Equal(previousBytes, retirement.RetiredBytes);
            Assert.Equal(0, retirement.BusyCount);
            var after = await ReadReviewAgeObservationAsync(card);
            Assert.Null(after.PreviousId);
            Assert.Null(after.Previous);
            Assert.Null(after.PreviousCapturedAt);
            Assert.Equal(accepted.SnapshotId, after.SnapshotId);
            Assert.Equal(accepted.Snapshot, after.Snapshot);
            Assert.Equal(accepted.SnapshotCapturedAt, after.SnapshotCapturedAt);
            Assert.Equal(accepted.LastCompletedAt, after.LastCompletedAt);
            Assert.Equal(accepted.Revision, after.Revision);
            Assert.Equal(accepted.Status, after.Status);
            Assert.Equal(before, await CaptureMaintenanceOwnerStateAsync(card.Db));
            Assert.Equal(auditBefore, await verifier.VerifyAsync());

            await RejectCursorsAsync(pairCursor, pairSearchCursor);
            await RejectCursorsAsync(priorCurrentCursor, priorCurrentSearchCursor);
            var remaining = await PageAsync();
            var remainingSearch = await PageAsync(search: true);
            AssertCurrentOnly(remaining, ChangesUnionCount - 1);
            AssertCurrentOnly(remainingSearch, 21);
            Assert.Equal(current.GetProperty("rows").GetRawText(), remaining.GetProperty("rows").GetRawText());
            Assert.Equal(currentSearch.GetProperty("rows").GetRawText(), remainingSearch.GetProperty("rows").GetRawText());
            AssertCurrentOnly(await PageAsync(Assert.IsType<string>(remaining.GetProperty("next").GetString())), ChangesUnionCount - 1);
            AssertCurrentOnly(await PageAsync(Assert.IsType<string>(remainingSearch.GetProperty("next").GetString()), search: true), 21);
            card.Reads.Calls.Clear();
            using (var detail = await card.GetAsync())
                await ReadReviewAgeResponseAsync(card, detail, "verified");
            Assert.Equal(["observer", "worker", "observer", "worker"], card.Reads.Calls);
            Assert.Equal(independentGrant.GetRawText(), (await OtherGrantAsync()).GetRawText());
            var finalAudit = await verifier.VerifyAsync();
            Assert.True(finalAudit.Ok);
            Assert.True(finalAudit.CheckedCount > auditBefore.CheckedCount);
            var auditPrefixAfter = await card.Db.AuditEvents.AsNoTracking().OrderBy(e => e.Seq)
                .Take(exactAuditPrefix.Length).Select(e => e.RowHash).ToArrayAsync();
            Assert.Equal(exactAuditPrefix.Select(hash => Convert.ToHexString(hash)), auditPrefixAfter.Select(hash => Convert.ToHexString(hash)));
        }, initial: ChangesListing(true), latest: ChangesListing(false), secondGrant: true,
            reviewSeconds: 24, captureGap: TimeSpan.FromSeconds(12), maintenance: true);

    // Derive the baseline independently from the disposable database schema, including
    // grants, consent, attempts, stream state, and the populated append-only audit.
    // Compare stable row hashes so synthetic tokens aren't emitted by assertion failures.
    private static async Task<string[]> CaptureMaintenanceOwnerStateAsync(KoratDbContext db)
    {
        var tables = await db.Database.SqlQueryRaw<string>("""
            SELECT tablename AS "Value" FROM pg_catalog.pg_tables WHERE schemaname = 'public'
            """).OrderBy(t => t).ToArrayAsync();
        var projections = tables.Select((table, index) =>
        {
            var identifier = "\"" + table.Replace("\"", "\"\"") + "\"";
            var projection = table == "MemberToolObservations"
                ? "to_jsonb(t) - ARRAY['PreviousId','Previous','PreviousCapturedAt']"
                : "to_jsonb(t)";
            return $"""
                SELECT {index} AS position,
                    md5(coalesce(string_agg(value::text, chr(10) ORDER BY value::text), '')) AS digest
                FROM (SELECT {projection} AS value FROM public.{identifier} t) AS rows
                """;
        });
        // Read the whole projection in one database snapshot and one round trip.
        var query = $"""
            SELECT digest AS "Value" FROM ({string.Join(" UNION ALL ", projections)}) AS inventory
            ORDER BY position
            """;
        var hashes = await db.Database.SqlQueryRaw<string>(query).ToArrayAsync();
        Assert.Equal(tables.Length, hashes.Length);
        return tables.Zip(hashes, (table, hash) => $"{table}:{hash}").ToArray();
    }
}
