using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Auth.Options;
using Korat.Cloud.Web.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Domain.Persistence;
using Korat.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenIddict.Validation;
using Orleans;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string ListRunbooks = """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""";
    private const string ReadRunbook = """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"runbooks__get_runbook","arguments":{"slug":"release-rollback"}}}""";
    private const string AlternateRunbookResult = """{"content":[{"type":"text","text":"Synthetic release status checklist"}],"structuredContent":{"reference":"SYNTHETIC-ALTERNATE-v1"}}""";
    private const string RunbookResult = """{"content":[{"type":"text","text":"Synthetic release rollback runbook"}],"structuredContent":{"reference":"SYNTHETIC-RUNBOOK-RELEASE-ROLLBACK-v1"}}""";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ServiceDeliveryDropsLateResponsesOnWithdrawalOrAccessExpiry(bool expireOnly) =>
        WithRenewalHostsAsync(async (writer, reader, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var member = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, member);
            using var tokenClient = CreateRenewalClient(reader);
            var initial = BeginRenewalAuthorization(AdmissionResource, offline: true);
            var approval = await ApproveConfirmationAsync(writer, owner, member, browser, initial.Url);
            var code = await ConfirmRenewalAsync(browser, approval);
            var tokens = await ExchangeRenewalCodeAsync(tokenClient, code);
            AssertRenewalSuccess(tokens, offline: true);
            var binding = await ValidateRenewalMemberAsync(reader, tokens.Access!, approval, accessOffline: true);
            var employee = await AssertMemberEntryAsync(reader, tokens.Access!, binding, owner.Id);
            var validated = await ValidateRenewalAccessAsync(writer, tokens.Access!, member.Id, AdmissionResource, offline: true);
            var evidence = Assert.IsType<MemberAccessEvidence>(MemberAccessEvidence.Parse(validated, new Uri(ConsentOrigin), AdmissionResource));
            var policy = reader.Services.GetRequiredService<IMemberServicePolicy>();

            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var timeout = TimeSpan.FromSeconds(30);
            var calls = new List<JsonRpcMessage>();
            var grain = await MemberCatalogTests.RunbookFixtureAsync(employee, policy, async request =>
            {
                calls.Add(request);
                if (calls.Count == 2)
                {
                    started.SetResult();
                    await resume.Task.WaitAsync(timeout);
                }
                return RunbookResult;
            });
            Task<(int Status, string Body)> Submit(string bearer, string request) =>
                DispatchFixtureAsync(reader, grain, bearer, request).WaitAsync(timeout);

            var list = await Submit(tokens.Access!, ListRunbooks);
            Assert.Equal(200, list.Status);
            var tool = Assert.Single(JsonNode.Parse(list.Body)!["result"]!["tools"]!.AsArray());
            Assert.Equal("runbooks__get_runbook", tool!["name"]!.GetValue<string>());
            Assert.Empty(calls);
            AssertRunbook(await Submit(tokens.Access!, ReadRunbook));
            Assert.Single(calls);

            var pending = Submit(tokens.Access!, ReadRunbook);
            try
            {
                await started.Task.WaitAsync(timeout);
                Assert.False(pending.IsCompleted);
                if (expireOnly)
                    clock.Now = evidence.ExpiresAt;
                else
                    Assert.Equal(NoContent, await ActOnRequestAsync(member, approval, "withdraw"));
            }
            finally
            {
                resume.TrySetResult();
            }
            Assert.Equal((404, ""), await pending);
            Assert.False(await employee.CanDeliverAsync(default));
            if (expireOnly)
            {
                // The expired request was dropped, but its underlying permission is still valid.
                Assert.NotNull(await grain.GetBindingAsync());
                var fresh = await RotateRenewalAsync(tokenClient, tokens.Refresh!);
                AssertRenewalSuccess(fresh, offline: true);
                AssertRunbook(await Submit(fresh.Access!, ReadRunbook));
            }
            else
            {
                Assert.Null(await grain.GetBindingAsync());
                Assert.Equal((401, ""), await Submit(tokens.Access!, ReadRunbook));
                AssertRenewalDenied(await RotateRenewalAsync(tokenClient, tokens.Refresh!));
            }
            Assert.Equal(expireOnly ? 3 : 2, calls.Count);
            Assert.All(calls, call =>
            {
                Assert.Equal("tools/call", call.Method);
                Assert.Equal("get_runbook", call.Params!["name"]!.GetValue<string>());
                Assert.Equal("release-rollback", call.Params["arguments"]!["slug"]!.GetValue<string>());
            });
        }, options =>
        {
            EnableServiceEntry(options);
            options.SetAccessTokenLifetime(TimeSpan.FromSeconds(90));
        });

    private static void AssertRunbook((int Status, string Body) response, bool alternate = false)
    {
        Assert.Equal(200, response.Status);
        var body = JsonNode.Parse(response.Body)!;
        Assert.Equal(2, body["id"]!.GetValue<int>());
        Assert.Null(body["error"]);
        var item = Assert.Single(body["result"]!["content"]!.AsArray());
        Assert.Equal(alternate ? "Synthetic release status checklist" : AdmissionSourceName, item!["text"]!.GetValue<string>());
        Assert.Equal(alternate ? "SYNTHETIC-ALTERNATE-v1" : "SYNTHETIC-RUNBOOK-RELEASE-ROLLBACK-v1",
            body["result"]!["structuredContent"]!["reference"]!.GetValue<string>());
    }

    // Direct handler invocation. Only the session lookup and synthetic reply are local doubles.
    private static async Task<(int Status, string Body)> DispatchFixtureAsync(WebApplication host,
        ISpaceMcpAggregatorGrain grain, string bearer, string request)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var cluster = DispatchProxy.Create<IClusterClient, SpaceMcpTelemetryTests.InterfaceStub>();
        ((SpaceMcpTelemetryTests.InterfaceStub)(object)cluster).Handler = (method, args) =>
            method.Name == nameof(IClusterClient.GetGrain) && args?[0] as string == "fixture-session"
                ? grain : throw new NotSupportedException(method.Name);
        var dispatcher = new SpaceMcpDispatcher(services.GetRequiredService<SpaceSlugService>(), AdmissionCli(services),
            services.GetRequiredService<IMetadataRepository>(), cluster, new SpaceMcpOptions(),
            services.GetRequiredService<IOptions<CliOptions>>(), services.GetRequiredService<OpenIddictValidationService>(),
            services.GetRequiredService<ILogger<SpaceMcpDispatcher>>(), new(false));
        var context = ServiceRequest(services, bearer);
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(request));
        using var output = new MemoryStream();
        context.Request.Body = input;
        context.Request.ContentLength = input.Length;
        context.Request.ContentType = "application/json";
        context.Request.Headers.Accept = "application/json, text/event-stream";
        context.Request.Headers["Mcp-Session-Id"] = "fixture-session";
        context.Response.Body = output;
        await dispatcher.HandlePostAsync(context, null, default);
        return (context.Response.StatusCode, Encoding.UTF8.GetString(output.ToArray()));
    }
}
