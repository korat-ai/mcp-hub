using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string EmployeeCatalogRead = "get_runbook";
    private const string EmployeeCatalogAbsent = "synthetic_absent";
    private const string EmployeeCatalogHiddenDescription = "synthetic private publishing procedure";

    [Fact]
    public Task EmployeeCatalogColdConfirmationDistinguishesEmptyChoicesFromLostEvidence() =>
        WithRestrictedEmployeeCatalogAsync(async source =>
        {
            var offers = new EmployeeCatalogOffers(source);
            await AssertEnrolledInitialRowAsync(source.Card.Db, source.Card);
            Assert.Equal(MemberActionClient.Selected, (await source.ListAsync()).Client);
            Assert.Empty(await EmployeeCatalogListAsync(source));
            await AssertEmployeeCatalogUnknownAsync(source, EmployeeCatalogRead);
            await AssertEmployeeCatalogUnknownAsync(source, InstalledHidden);

            // The bytes are still in the installed catalog, but the confirmation is gone.
            source.Card.Scope.Forget(source.Card.Reads.Key.Revision);
            await AssertEmployeeCatalogUnavailableAsync(source);
            await AssertEmployeeCatalogUnknownAsync(source, EmployeeCatalogRead);
            offers.AssertNone();
        });

    [Fact]
    public async Task EmployeeCatalogDirectCallsAndPublicListShareTheDurableChoice()
    {
        using var log = new ConsentLog();
        var input = EmployeeCatalogFullListing();
        var expected = input["tools"]![0]!.DeepClone();
        await WithEmployeeListStatusAsync(async seed =>
        {
            foreach (var host in new[] { seed.ReaderServices, seed.WriterServices })
                host.GetRequiredService<ILoggerFactory>().AddProvider(log);
            await WithInstalledConnectionAsync(seed, async source =>
            {
                var offers = new EmployeeCatalogOffers(source);
                Assert.True(log.Includes("Installed actions aggregator control"));
                Assert.True(log.Includes("Installed actions worker control"));
                await source.AllowAsync();
                var stored = await ReadToolObservationCompletionAsync(source.Card.Db, source.Card.Scope);
                var snapshot = MemberToolSnapshot.Decode(stored.Snapshot!);
                Assert.NotNull(snapshot.GenerationOf(InstalledHidden));
                // No employee tools/list or reader selection has preceded these direct requests.
                await AssertEmployeeCatalogSelectedAsync(source, EmployeeCatalogRead);
                var hidden = await AssertEmployeeCatalogUnknownAsync(source, InstalledHidden);
                Assert.Equal(hidden, await AssertEmployeeCatalogUnknownAsync(source, EmployeeCatalogAbsent));

                var allowed = await source.SelectAsync();
                Assert.Equal(MemberActionClient.Selected, allowed.Client);
                var ticket = Assert.IsType<MemberActionTicket>(allowed.Ticket);
                Assert.Equal(source.Card.Reads.Key, ticket.Key);
                var listing = await EmployeeCatalogListAsync(source);
                var definition = Assert.Single(listing);
                Assert.NotNull(definition);
                expected["name"] = EmployeeCatalogPublicName(EmployeeCatalogRead);
                expected["description"] = $"[{source.Card.Opening.Target.Server.DisplayName}] {expected["description"]!.GetValue<string>()}";
                Assert.True(JsonNode.DeepEquals(expected, definition), definition!.ToJsonString());
                Assert.NotNull(MemberToolSnapshot.Decode((await ReadToolObservationCompletionAsync(source.Card.Db, source.Card.Scope))
                    .Snapshot!).GenerationOf(InstalledHidden));
                Assert.Equal(stored.Snapshot, (await ReadToolObservationCompletionAsync(source.Card.Db, source.Card.Scope)).Snapshot);

                var output = JsonSerializer.Serialize(new { listing, hidden });
                var privateValues = new[]
                {
                    InstalledHidden, EmployeeCatalogHiddenDescription, EmployeeCatalogPublicName(InstalledHidden),
                    EmployeeCatalogHash(InstalledHidden), EmployeeCatalogAbsent, EmployeeCatalogHash(EmployeeCatalogAbsent),
                    ticket.Witness!.SnapshotDigest, ticket.Key!.Handle, ticket.Key.ReceiverId.ToString(),
                    ticket.Key.ObserverId.ToString(), ticket.Key.Revision.ToString(), ticket.Key.SnapshotId.ToString(),
                    ticket.Selection!.Generation.ToString(), ticket.Revision.ToString()
                };
                foreach (var value in privateValues)
                {
                    Assert.DoesNotContain(value, output, StringComparison.OrdinalIgnoreCase);
                    Assert.False(log.Includes(value));
                    Assert.False(log.Includes(value.ToLowerInvariant()));
                    Assert.False(log.Includes(value.ToUpperInvariant()));
                    if (Guid.TryParse(value, out var guid))
                        Assert.False(log.Includes(guid.ToString("N")));
                }

                // The upstream discovery request must stay complete and private.
                Assert.Equal(new[] { "initialize:1", "notifications/initialized", "GET", "tools/list" },
                    source.Transport.Sent.ToArray());
                var discovery = Assert.Single(source.Frames,
                    frame => JsonNode.Parse(frame)!["method"]!.GetValue<string>() == "tools/list");
                Assert.Null(JsonNode.Parse(discovery)!["params"]);
                offers.AssertNone();
            }, _ => input.ToJsonString());
        }, reviewSeconds: 3600, restrictedEnrollment: true);
    }

    private static JsonObject EmployeeCatalogFullListing()
    {
        var input = JsonNode.Parse(InstalledListing())!.AsObject();
        var allowed = input["tools"]![0]!;
        allowed["title"] = "Synthetic release guide";
        var hints = allowed["annotations"]!;
        hints["title"] = "Read guide";
        hints["destructiveHint"] = false;
        hints["idempotentHint"] = true;
        hints["openWorldHint"] = false;
        input["tools"]![1]!["description"] = EmployeeCatalogHiddenDescription;
        return input;
    }

    private static Task WithRestrictedEmployeeCatalogAsync(Func<InstalledConnection, Task> run) =>
        WithEmployeeListStatusAsync(seed => WithInstalledConnectionAsync(seed, run),
            reviewSeconds: 3600, restrictedEnrollment: true);

    private static string EmployeeCatalogPublicName(string name) => "runbooks__" + name;
    private static string EmployeeCatalogHash(string name) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)));

    private static string EmployeeCatalogCallRequest(string name) =>
        JsonRpcMessage.Request(7, "tools/call", new JsonObject
        {
            ["name"] = EmployeeCatalogPublicName(name),
            ["arguments"] = SyntheticRunbooks.Load()["arguments"]!.DeepClone()
        });

    private static async Task<JsonNode> EmployeeCatalogListEnvelopeAsync(InstalledConnection source) =>
        JsonNode.Parse((await source.Grain.DispatchAsync(JsonRpcMessage.Request(11, "tools/list"))
            .WaitAsync(source.Token))!)!;

    private static async Task<JsonArray> EmployeeCatalogListAsync(InstalledConnection source)
    {
        var envelope = await EmployeeCatalogListEnvelopeAsync(source);
        Assert.Equal(new[] { "id", "jsonrpc", "result" }, envelope.AsObject().Select(p => p.Key).Order());
        Assert.Equal("2.0", envelope["jsonrpc"]!.GetValue<string>());
        Assert.Equal(11, envelope["id"]!.GetValue<int>());
        Assert.Null(envelope["error"]);
        var result = Assert.IsType<JsonObject>(envelope["result"]);
        Assert.Equal("tools", Assert.Single(result).Key);
        return Assert.IsType<JsonArray>(result["tools"]);
    }

    private static async Task AssertEmployeeCatalogUnavailableAsync(InstalledConnection source)
    {
        var envelope = await EmployeeCatalogListEnvelopeAsync(source);
        AssertEmployeeCatalogError(envelope, 11, -32000, "Server unavailable.");
    }

    private static void AssertEmployeeCatalogError(JsonNode envelope, int id, int code, string message)
    {
        Assert.Equal(new[] { "error", "id", "jsonrpc" }, envelope.AsObject().Select(p => p.Key).Order());
        Assert.Equal("2.0", envelope["jsonrpc"]!.GetValue<string>());
        Assert.Equal(id, envelope["id"]!.GetValue<int>());
        Assert.Null(envelope["result"]);
        var error = Assert.IsType<JsonObject>(envelope["error"]);
        Assert.Equal(new[] { "code", "message" }, error.Select(p => p.Key).Order());
        Assert.Equal(code, error["code"]!.GetValue<int>());
        Assert.Equal(message, error["message"]!.GetValue<string>());
    }

    private static async Task<SpaceMcpToolCallResult> AssertEmployeeCatalogUnknownAsync(InstalledConnection source, string name)
    {
        var request = EmployeeCatalogCallRequest(name);
        var legacy = await source.Grain.DispatchAsync(request).WaitAsync(source.Token);
        var observed = await source.Grain.DispatchToolCallAsync(request).WaitAsync(source.Token);
        Assert.Equal(legacy, observed.Response);
        AssertEmployeeCatalogError(JsonNode.Parse(legacy!)!, 7, -32601, "unknown tool");
        Assert.Equal(SpaceMcpToolCallReason.UnresolvedTool, observed.Reason);
        Assert.Null(observed.ServerId);
        Assert.Null(observed.ToolId);
        return observed;
    }

    private static async Task AssertEmployeeCatalogSelectedAsync(InstalledConnection source, string name)
    {
        var request = EmployeeCatalogCallRequest(name);
        var legacy = await source.Grain.DispatchAsync(request).WaitAsync(source.Token);
        var observed = await source.Grain.DispatchToolCallAsync(request).WaitAsync(source.Token);
        Assert.Equal(legacy, observed.Response);
        AssertEmployeeCatalogError(JsonNode.Parse(legacy!)!, 7, -32000, "Server unavailable.");
        Assert.Equal(SpaceMcpToolCallReason.BackendUnavailable, observed.Reason);
        Assert.Equal(source.Admission.Pin.ServerId, observed.ServerId);
        Assert.Equal(EmployeeCatalogHash(name), observed.ToolId);
    }

    private sealed class EmployeeCatalogOffers
    {
        private readonly InstalledConnection source;
        private int ordinary;
        private int witnessed;

        internal EmployeeCatalogOffers(InstalledConnection source)
        {
            this.source = source;
            // Preserve both existing forwarding delegates. Count the offer at
            // their entry, regardless of subsequent rejection or result.
            var forward = ToolObservationForward(source.Backend);
            ToolObservationForward(source.Backend) = (sender, frame, ct) =>
            {
                if (JsonNode.Parse(frame.Ciphertext.ToStringUtf8())?["method"]?.GetValue<string>() == "tools/call")
                    Interlocked.Increment(ref ordinary);
                return forward(sender, frame, ct);
            };
            var forwardWitnessed = MemberCatalogTests.ForwardWitnessed(source.Backend);
            MemberCatalogTests.ForwardWitnessed(source.Backend) = (sender, frame, stamp, ct) =>
            {
                Interlocked.Increment(ref witnessed);
                return forwardWitnessed(sender, frame, stamp, ct);
            };
        }

        internal void AssertNone()
        {
            Assert.Equal(0, Volatile.Read(ref ordinary));
            Assert.Equal(0, Volatile.Read(ref witnessed));
            Assert.DoesNotContain("tools/call", source.Transport.Sent);
        }
    }
}
