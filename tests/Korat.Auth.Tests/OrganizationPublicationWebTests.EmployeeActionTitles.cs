using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string ActionTitlesHeader = "X-Korat-Action-View";

    private static Task<HttpResponseMessage> RequestActionTitlesAsync(EmployeeListCard card,
        bool separateTitles = true, bool search = false, string? query = null, string? after = null,
        bool changesOnly = false, string[]? headers = null, string[]? fieldHeaders = null)
    {
        card.Reads.Calls.Clear();
        var path = search ? ActionSearchPath(card.Path) : ActionPath(card.Path);
        if (!search && after is not null) path += "&after=" + Uri.EscapeDataString(after);
        var request = new HttpRequestMessage(search ? HttpMethod.Post : HttpMethod.Get, path);
        if (search)
        {
            var body = new Dictionary<string, object?> { ["after"] = after };
            if (query is not null) body.Add("query", query);
            if (changesOnly) body.Add("changesOnly", true);
            request.Content = JsonContent.Create(body);
        }
        if (headers is not null)
            Assert.True(request.Headers.TryAddWithoutValidation(ActionTitlesHeader, headers));
        else if (separateTitles)
            request.Headers.Add(ActionTitlesHeader, "2");
        if (fieldHeaders is not null)
            Assert.True(request.Headers.TryAddWithoutValidation("X-Korat-Action-Fields", fieldHeaders));
        return SendAsync();

        async Task<HttpResponseMessage> SendAsync()
        {
            using (request) return await card.Owner.Client.SendAsync(request);
        }
    }

    private static async Task<JsonElement> ReadActionTitlesAsync(EmployeeListCard card, bool search = false,
        string? query = null, string? after = null, bool changesOnly = false, bool fields = false)
    {
        using var response = await RequestActionTitlesAsync(card, search: search, query: query, after: after,
            changesOnly: changesOnly, fieldHeaders: fields ? ["1"] : null);
        Assert.Equal(OK, response.StatusCode);
        AssertPrivateEmployeeGrantResponse(response);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        // Entire wire body, including enclosing grant, escaped fields and protected cursor.
        Assert.InRange(bytes.Length, 1, 96 * 1024);
        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;
        AssertEmployeeGrantProperties(root, "accountId", "checkedAt", "recheckAt", "grant", "actionList", "comparison");
        AssertEmployeeGrantEnvelope(root, card.Owner, card.Clock);
        AssertEmployeeGrantCardProperties(root.GetProperty("grant"));
        Assert.Equal(card.Scope.Pin.GrantId, root.GetProperty("grant").GetProperty("grantId").GetString());
        Assert.Equal(card.Scope.Pin.ActivationId, root.GetProperty("grant").GetProperty("activationId").GetGuid());
        var evidence = root.GetProperty("actionList");
        AssertEmployeeGrantProperties(evidence, "status", "lastCompletedAt");
        Assert.Equal("verified", evidence.GetProperty("status").GetString());
        Assert.Equal(card.CompletedAt, evidence.GetProperty("lastCompletedAt").GetDateTimeOffset());
        Assert.Equal(["observer", "worker", "observer", "worker"], card.Reads.Calls);

        var page = root.GetProperty("comparison");
        var properties = new List<string>
            { "offset", "totalCount", "hasBaseline", "rows", "next", "projection", "callScope", "hintPolicy" };
        if (search) properties.Add("unfilteredTotalCount");
        if (changesOnly)
        {
            properties.Add("changesOnly");
            Assert.True(page.GetProperty("changesOnly").GetBoolean());
        }
        AssertEmployeeGrantProperties(page, properties.ToArray());
        Assert.Equal(fields ? "fieldChanges" : "separateTitles", page.GetProperty("projection").GetString());
        Assert.Equal("service", page.GetProperty("callScope").GetString());
        Assert.Equal("asReported", page.GetProperty("hintPolicy").GetString());

        foreach (var row in page.GetProperty("rows").EnumerateArray())
        {
            var keys = new List<string> { "name", "status", "changes", "current", "previous" };
            if (fields && row.GetProperty("name").ValueKind == JsonValueKind.String &&
                row.GetProperty("status").GetString() == "changed")
            {
                foreach (var change in row.GetProperty("changes").EnumerateArray())
                    if (change.ValueEquals("inputSchema")) keys.Add("inputFields");
                    else if (change.ValueEquals("outputSchema")) keys.Add("outputFields");
            }
            AssertEmployeeGrantProperties(row, keys.ToArray());
            foreach (var source in new[] { row.GetProperty("current"), row.GetProperty("previous") })
                if (source.ValueKind != JsonValueKind.Null)
                    AssertEmployeeGrantProperties(source, "title", "annotationTitle", "readOnlyHint",
                        "destructiveHint", "idempotentHint", "openWorldHint");
        }
        return page.Clone();
    }

    private static async Task AssertActionTitlesRejectedAsync(EmployeeListCard card, HttpStatusCode status,
        bool separateTitles = true, bool search = false, string? query = null, string? after = null,
        bool changesOnly = false, string[]? headers = null)
    {
        using var response = await RequestActionTitlesAsync(card, separateTitles, search, query, after, changesOnly, headers);
        Assert.True(status == response.StatusCode,
            $"Expected {status}; received {response.StatusCode} for {(search ? "POST" : "GET")} with view values [{string.Join("|", headers ?? [])}].");
        AssertPrivateEmployeeGrantResponse(response);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public Task EmployeeActionTitlesPreserveLegacyAndExposeIndependentNullableFields() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var legacy = await ReadActionsAsync(card);
            var extended = await ReadActionTitlesAsync(card);
            Assert.True(extended.GetProperty("hasBaseline").GetBoolean());
            Assert.Equal(6, extended.GetProperty("totalCount").GetInt32());

            var older = legacy.GetProperty("rows").EnumerateArray().ToArray();
            var newer = extended.GetProperty("rows").EnumerateArray().ToArray();
            JsonElement Row(string name) => newer.Single(row => row.GetProperty("name").GetString() == name);
            JsonElement LegacyCurrent(string name) => older.Single(row => row.GetProperty("name").GetString() == name)
                .GetProperty("current");

            foreach (var row in older)
            {
                foreach (var source in new[] { row.GetProperty("current"), row.GetProperty("previous") })
                    if (source.ValueKind != JsonValueKind.Null)
                        AssertEmployeeGrantProperties(source, "title", "readOnlyHint", "destructiveHint",
                            "idempotentHint", "openWorldHint");
            }

            var changed = Row("changed");
            Assert.Equal("changed", changed.GetProperty("status").GetString());
            Assert.Equal(["titles", "annotations"], changed.GetProperty("changes").EnumerateArray().Select(x => x.GetString()));
            var current = changed.GetProperty("current");
            var previous = changed.GetProperty("previous");
            Assert.Equal("Primary manual", current.GetProperty("title").GetString());
            Assert.Equal("Current secondary", current.GetProperty("annotationTitle").GetString());
            Assert.Equal("Primary manual", previous.GetProperty("title").GetString());
            Assert.Equal("Previous secondary", previous.GetProperty("annotationTitle").GetString());
            Assert.Equal("Primary manual", LegacyCurrent("changed").GetProperty("title").GetString());
            Assert.Equal(JsonValueKind.False, current.GetProperty("readOnlyHint").ValueKind);
            Assert.Equal(JsonValueKind.Null, current.GetProperty("destructiveHint").ValueKind);
            Assert.Equal(JsonValueKind.True, current.GetProperty("idempotentHint").ValueKind);
            Assert.Equal(JsonValueKind.Null, current.GetProperty("openWorldHint").ValueKind);

            var fallback = Row("fallback").GetProperty("current");
            Assert.Equal(JsonValueKind.Null, fallback.GetProperty("title").ValueKind);
            Assert.Equal("Only annotation", fallback.GetProperty("annotationTitle").GetString());
            Assert.Equal("Only annotation", LegacyCurrent("fallback").GetProperty("title").GetString());

            var invalid = Row("invalid").GetProperty("current");
            Assert.Equal(JsonValueKind.Null, invalid.GetProperty("title").ValueKind);
            Assert.Equal("Valid secondary", invalid.GetProperty("annotationTitle").GetString());
            Assert.Equal(JsonValueKind.Null, LegacyCurrent("invalid").GetProperty("title").ValueKind);
            var invalidPrevious = Row("invalid").GetProperty("previous");
            Assert.Equal(JsonValueKind.Null, invalidPrevious.GetProperty("title").ValueKind);
            Assert.Equal("Valid secondary", invalidPrevious.GetProperty("annotationTitle").GetString());

            var primary = Row("primary").GetProperty("current");
            Assert.Equal("Just primary", primary.GetProperty("title").GetString());
            Assert.Equal(JsonValueKind.Null, primary.GetProperty("annotationTitle").ValueKind);
            Assert.Equal("Just primary", Row("primary").GetProperty("previous").GetProperty("title").GetString());
            Assert.Equal(JsonValueKind.Null, Row("primary").GetProperty("previous").GetProperty("annotationTitle").ValueKind);
            var retired = Row("retired");
            Assert.Equal("removed", retired.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, retired.GetProperty("current").ValueKind);
            Assert.Equal("Historical secondary", retired.GetProperty("previous").GetProperty("annotationTitle").GetString());

            var hidden = Assert.Single(newer, row => row.GetProperty("name").ValueKind == JsonValueKind.Null);
            foreach (var version in new[] { hidden.GetProperty("current"), hidden.GetProperty("previous") })
            {
                Assert.Equal(JsonValueKind.Null, version.GetProperty("title").ValueKind);
                Assert.Equal(JsonValueKind.Null, version.GetProperty("annotationTitle").ValueKind);
            }
            Assert.DoesNotContain("private-", extended.GetRawText());

            var legacyFallback = Assert.Single((await SearchActionsAsync(card, "only annotation")).GetProperty("rows").EnumerateArray());
            Assert.Equal("fallback", legacyFallback.GetProperty("name").GetString());
            Assert.Empty((await SearchActionsAsync(card, "valid secondary")).GetProperty("rows").EnumerateArray());
            var extendedFallback = Assert.Single((await ReadActionTitlesAsync(card, search: true, query: "valid secondary"))
                .GetProperty("rows").EnumerateArray());
            Assert.Equal("invalid", extendedFallback.GetProperty("name").GetString());
            await AssertActionTitlesAuditAsync(card, 5);
        }, initial: """
            [{"name":"changed","title":"Primary manual","annotations":{"title":"Previous secondary","readOnlyHint":false,"destructiveHint":"false","idempotentHint":true}},
             {"name":"invalid","title":"private-top\u200b","annotations":{"title":"Valid secondary"}},
             {"name":"primary","title":"Just primary","annotations":{"title":false}},
             {"name":"retired","annotations":{"title":"Historical secondary"}},
             {"name":"private-name\u200b","title":"private-old-title","annotations":{"title":"private-old-secondary"}}]
            """, latest: """
            [{"name":"changed","title":"Primary manual","annotations":{"title":"Current secondary","readOnlyHint":false,"destructiveHint":"false","idempotentHint":true}},
             {"name":"fallback","annotations":{"title":"Only annotation"}},
             {"name":"invalid","title":42,"annotations":{"title":"Valid secondary"}},
             {"name":"primary","title":"Just primary","annotations":{"title":"private-invalid\u200b"},"description":"private-description","inputSchema":{"example":"private-schema"},"x-extra":"private-extension"},
             {"name":"private-name\u200b","title":"private-new-title","annotations":{"title":"private-new-secondary"}}]
            """);

    private static async Task AssertActionTitlesAuditAsync(EmployeeListCard card, int count)
    {
        var audits = await card.Db.AuditEvents.AsNoTracking().Where(e => e.Action == AuditActions.EmployeeGrantReview).ToListAsync();
        Assert.Equal(count, audits.Count);
        foreach (var audit in audits)
        {
            using var detail = JsonDocument.Parse(audit.DetailsJson!);
            AssertEmployeeGrantProperties(detail.RootElement, "organizationId", "activationIds", "actionListStatus", "comparisonStatus");
            Assert.Equal("available", detail.RootElement.GetProperty("comparisonStatus").GetString());
            Assert.Equal("verified", detail.RootElement.GetProperty("actionListStatus").GetString());
            Assert.Equal(card.Scope.Pin.ActivationId, Assert.Single(detail.RootElement.GetProperty("activationIds").EnumerateArray()).GetGuid());
        }
    }

    [Fact]
    public void EmployeeActionTitlesDistinguishEmptyHeaderFromAbsence()
    {
        // Some HTTP transports drop empty values. Exercise the actual parser with a present empty field.
        var request = new DefaultHttpContext().Request;
        Assert.False(EmployeeActionRequest.ReadSeparateTitlesHeader(request));
        request.Headers[ActionTitlesHeader] = string.Empty;
        Assert.True(request.Headers.ContainsKey(ActionTitlesHeader));
        var error = Assert.Throws<SharingRejected>(() => EmployeeActionRequest.ReadSeparateTitlesHeader(request));
        Assert.Equal(SharingFailure.Invalid, error.Reason);
    }

    [Fact]
    public Task EmployeeActionTitlesRejectInvalidNegotiationOnGetAndSearch() =>
        WithEmployeeListStatusAsync(async card =>
        {
            foreach (var search in new[] { false, true })
            foreach (var headers in new[] { new[] { "1" }, new[] { "3" }, new[] { "2, 2" },
                         new[] { "2", "2" }, new[] { "2", "1" } })
            {
                await AssertActionTitlesRejectedAsync(card, BadRequest, search: search, query: "runbook", headers: headers);
                Assert.Empty(card.Reads.Calls);
            }
            Assert.False(await card.Db.AuditEvents.AnyAsync(e => e.Action == AuditActions.EmployeeGrantReview));
            // A supported header with a real, empty comparison still identifies the projection.
            var page = await ReadActionTitlesAsync(card);
            Assert.Empty(page.GetProperty("rows").EnumerateArray());
            var filtered = await ReadActionTitlesAsync(card, search: true, query: "not_present");
            Assert.Equal(0, filtered.GetProperty("totalCount").GetInt32());
            Assert.Equal(0, filtered.GetProperty("unfilteredTotalCount").GetInt32());
            await AssertActionTitlesAuditAsync(card, 2);
        }, initial: "[]");
}
