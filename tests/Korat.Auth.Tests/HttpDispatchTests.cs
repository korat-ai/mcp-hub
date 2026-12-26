using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Korat.Cloud.Mcp.Http;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Persistence;

namespace Korat.Auth.Tests;

public sealed class HttpDispatchTests
{
    private const int ByteLimit = 4096;
    private const string SyntheticDetail = "synthetic detail that must stay private";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(McpServerAuthModes.Oauth)]
    [InlineData(McpServerAuthModes.Bearer)]
    public async Task OrdinaryNodeRequiresTheStoredTargetAsWellAsTheCachedGrant(string mode)
    {
        var repository = new EfMetadataRepository(
            new EnvelopeSecurityAcceptanceTests.TestDbContextFactory(new(), Guid.NewGuid().ToString("N")));
        var server = new McpServer
        {
            Id = McpServerId.New(), SpaceId = SpaceId.New(), Transport = McpServerTransports.HttpCloud,
            RemoteUrl = "https://old.example.invalid/tools", AuthMode = mode, PublisherNodeId = new("")
        };
        await repository.UpsertMcpServerAsync(server);
        var grant = new Grant
        {
            Id = GrantId.New(), SpaceId = server.SpaceId, McpServerId = server.Id, ConsumerId = ConsumerId.New(),
            ApprovedAt = DateTimeOffset.UtcNow, ApprovedByUserId = new(Guid.NewGuid()),
            ApprovedDefinitionDigest = McpServerDefinition.Digest(server)
        };
        await repository.UpsertGrantAsync(grant);
        var session = new RelaySession
        {
            Id = SessionId.New(), SpaceId = server.SpaceId, GrantId = grant.Id, McpServerId = server.Id,
            ClientNodeId = NodeId.New(), ConsumerId = grant.ConsumerId, HomeGatewayId = GatewayId.New(),
            AgentConnectionId = ConnectionId.New(), PublisherNodeId = new(""), Status = SessionStatus.Active,
            StartedAt = DateTimeOffset.UtcNow
        };
        Assert.Equal(SessionAdmissionKind.Legacy, await repository.CreateSessionAsync(session));
        Task<Func<bool>?> Check(HttpDispatchTarget target) =>
            repository.CheckHttpDispatchAsync(session.Id, session.AgentConnectionId, target);
        Task<HttpDispatchPermission?> Read(HttpDispatchTarget target) =>
            repository.ReadHttpDispatchAsync(session.Id, session.AgentConnectionId, target, reserveLease: true);
        var cached = HttpDispatchTarget.Capture(server);
        Assert.True(Assert.IsType<Func<bool>>(await Check(cached))());
        var permission = Assert.IsType<HttpDispatchPermission>(await Read(cached));
        Assert.False(permission.Employee);
        Assert.True(permission.CanSend());

        server.RemoteUrl = "https://new.example.invalid/tools";
        await repository.UpsertMcpServerAsync(server);
        Assert.Null(await Check(cached));
        Assert.Null(await Check(HttpDispatchTarget.Capture(server)));
        Assert.Null(await Read(cached));
        Assert.Null(await Read(HttpDispatchTarget.Capture(server)));
    }

    [Theory]
    [InlineData("initialize")]
    [InlineData("own initialize")]
    [InlineData("notifications/initialized")]
    [InlineData("notifications/cancelled")]
    [InlineData("tools/list")]
    [InlineData("GET")]
    public async Task MissingPermissionPreventsEachKindOfSend(string operation)
    {
        var checks = 0;
        var transport = new RecordingTransport();
        using var client = CreateClient(transport, _ =>
        {
            checks++;
            return Task.FromResult<Func<bool>?>(null);
        });

        await Assert.ThrowsAsync<HttpMcpDispatchDeniedException>(() => operation switch
        {
            "initialize" => client.InitializeAsync(HttpMcpMessage.Request(7, operation), null, ByteLimit, default),
            "own initialize" => client.InitializeWithOwnRequestAsync(null, ByteLimit, default),
            "notifications/initialized" => client.SendNotificationAsync(
                HttpMcpMessage.Parse("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""), null, default),
            "notifications/cancelled" => client.SendNotificationAsync(
                HttpMcpMessage.Parse("""{"jsonrpc":"2.0","method":"notifications/cancelled"}"""), null, default),
            "tools/list" => client.SendAsync(HttpMcpMessage.Request(7, operation), null, ByteLimit, default),
            "GET" => client.ListenForNotificationsAsync(null, ByteLimit, ByteLimit, default),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        });

        Assert.Equal(1, checks);
        Assert.Empty(transport.Attempts);
    }

    [Fact]
    public async Task PermissionIsCheckedAgainAfterFallbackInitializeAndBeforeEachWarmPost()
    {
        var checks = 0;
        var permitted = true;
        var transport = new RecordingTransport();
        using var client = CreateClient(transport, _ =>
        {
            checks++;
            return Task.FromResult<Func<bool>?>(() => permitted);
        });

        Assert.False((await client.InitializeWithOwnRequestAsync(null, ByteLimit, default)).HasError);

        var initialized = HttpMcpMessage.Parse("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        permitted = false;
        await Assert.ThrowsAsync<HttpMcpDispatchDeniedException>(() => client.SendNotificationAsync(initialized, null, default));
        Assert.Single(transport.Attempts);

        permitted = true;
        await client.SendNotificationAsync(initialized, null, default);
        var request = HttpMcpMessage.Request(2, "tools/list");
        var response = await client.SendAsync(request, null, ByteLimit, default);
        Assert.True(JsonNode.DeepEquals(request.Id, response.Id));

        permitted = false;
        await Assert.ThrowsAsync<HttpMcpDispatchDeniedException>(() => client.SendAsync(request, null, ByteLimit, default));
        Assert.Equal(5, checks);
        Assert.Equal(new[] { "initialize", "notifications/initialized", "tools/list" }, transport.Attempts);
        Assert.Equal("synthetic-session", transport.LastPostSession);
    }

    [Fact]
    public async Task EofDoesNotCarryPermissionIntoTheNextGet()
    {
        var checks = 0;
        var transport = new RecordingTransport();
        using var client = CreateClient(transport, _ =>
        {
            var permitted = ++checks == 1;
            return Task.FromResult<Func<bool>?>(() => permitted);
        });

        Assert.True(await client.ListenForNotificationsAsync(null, ByteLimit, ByteLimit, default));
        await Assert.ThrowsAsync<HttpMcpDispatchDeniedException>(
            () => client.ListenForNotificationsAsync(null, ByteLimit, ByteLimit, default));

        Assert.Equal(2, checks);
        Assert.Equal(new[] { "GET" }, transport.Attempts);
    }

    [Fact]
    public async Task UnauthorizedPostDoesNotCarryPermissionIntoTheNextAttempt()
    {
        var checks = 0;
        var transport = new RecordingTransport(HttpStatusCode.Unauthorized);
        using var client = CreateClient(transport, _ =>
        {
            var permitted = ++checks == 1;
            return Task.FromResult<Func<bool>?>(() => permitted);
        });
        var request = HttpMcpMessage.Request(1, "tools/list");

        await Assert.ThrowsAsync<HttpMcpUnauthorizedException>(() => client.SendAsync(request, null, ByteLimit, default));
        await Assert.ThrowsAsync<HttpMcpDispatchDeniedException>(() => client.SendAsync(request, null, ByteLimit, default));

        Assert.Equal(2, checks);
        Assert.Equal(new[] { "tools/list" }, transport.Attempts);
    }

    [Fact]
    public async Task PermissionIsEvaluatedAfterTheAuthorityWait()
    {
        var permission = new TaskCompletionSource<Func<bool>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new RecordingTransport();
        using var client = CreateClient(transport, _ => permission.Task);

        var pending = client.SendAsync(HttpMcpMessage.Request(1, "tools/list"), null, ByteLimit, default);
        Assert.False(pending.IsCompleted);
        Assert.Empty(transport.Attempts);

        // The read completes, but the permission it describes is no longer live.
        var evaluated = false;
        permission.SetResult(() =>
        {
            evaluated = true;
            return false;
        });
        await Assert.ThrowsAsync<HttpMcpDispatchDeniedException>(() => pending.WaitAsync(TestTimeout));

        Assert.True(evaluated);
        Assert.Empty(transport.Attempts);
    }

    [Theory]
    [InlineData(true, true, 1)]
    [InlineData(true, false, 0)]
    [InlineData(false, true, 0)]
    public async Task WitnessIsCheckedAfterAuthorityWaitBeforeHttpSend(bool permitted, bool current, int expectedPosts)
    {
        var permission = new TaskCompletionSource<Func<bool>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new RecordingTransport();
        using var client = CreateClient(transport, _ => permission.Task);
        var request = HttpMcpMessage.Request("job-9", "tools/call", new { name = "read_runbook" });
        var live = true;
        var witness = new HttpMcpToolWitness(new object(), () => live);
        var pending = client.SendWitnessedAsync(request, null, ByteLimit, witness, default);
        Assert.Empty(transport.Attempts);
        permission.SetResult(() =>
        {
            live = current;
            return permitted;
        });

        if (!permitted)
            await Assert.ThrowsAsync<HttpMcpDispatchDeniedException>(() => pending.WaitAsync(TestTimeout));
        else if (!current)
            await Assert.ThrowsAsync<HttpMcpToolChangedException>(() => pending.WaitAsync(TestTimeout));
        else
        {
            var response = await pending.WaitAsync(TestTimeout);
            Assert.True(JsonNode.DeepEquals(request.Id, response.Id));
            Assert.True(JsonNode.DeepEquals(request.Root, transport.LastPost));
            Assert.Equal(new[] { "Accept" }, transport.LastRequestHeaders);
        }
        Assert.Equal(expectedPosts, transport.Attempts.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationBeforeOrDuringAuthorityWaitPreventsSend(bool cancelBeforeCheck)
    {
        var checks = 0;
        var evaluated = false;
        using var cts = new CancellationTokenSource();
        var permission = new TaskCompletionSource<Func<bool>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new RecordingTransport();
        using var client = CreateClient(transport, _ =>
        {
            checks++;
            return permission.Task;
        });

        if (cancelBeforeCheck) cts.Cancel();
        var pending = client.SendAsync(HttpMcpMessage.Request(1, "tools/list"), null, ByteLimit, cts.Token);
        Assert.Equal(cancelBeforeCheck ? 0 : 1, checks);
        if (!cancelBeforeCheck) cts.Cancel();
        permission.SetResult(() =>
        {
            evaluated = true;
            return true;
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TestTimeout));
        Assert.False(evaluated);
        Assert.Empty(transport.Attempts);
    }

    [Fact]
    public async Task CancellationDuringFinalPermissionEvaluationPreventsSend()
    {
        using var cts = new CancellationTokenSource();
        var transport = new RecordingTransport();
        using var client = CreateClient(transport, _ => Task.FromResult<Func<bool>?>(() =>
        {
            cts.Cancel();
            return true;
        }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.SendAsync(HttpMcpMessage.Request(1, "tools/list"), null, ByteLimit, cts.Token));

        Assert.Empty(transport.Attempts);
    }

    [Theory]
    [InlineData("synchronous read")]
    [InlineData("asynchronous read")]
    [InlineData("permission evaluation")]
    [InlineData("unrelated cancellation")]
    public async Task AuthorityFailureIsDeniedWithoutExposingDetails(string failure)
    {
        var transport = new RecordingTransport();
        using var client = CreateClient(transport, _ => failure switch
        {
            "synchronous read" => throw new HttpRequestException(SyntheticDetail),
            "asynchronous read" => Task.FromException<Func<bool>?>(new InvalidOperationException(SyntheticDetail)),
            "permission evaluation" => Task.FromResult<Func<bool>?>(() => throw new InvalidOperationException(SyntheticDetail)),
            "unrelated cancellation" => throw new OperationCanceledException(SyntheticDetail),
            _ => throw new ArgumentOutOfRangeException(nameof(failure))
        });

        var error = await Assert.ThrowsAsync<HttpMcpDispatchDeniedException>(
            () => client.SendAsync(HttpMcpMessage.Request(1, "tools/list"), null, ByteLimit, default));

        Assert.Equal("MCP dispatch is not authorized.", error.Message);
        Assert.Null(error.InnerException);
        Assert.Empty(transport.Attempts);
    }

    internal static HttpMcpClient CreateClient(RecordingTransport transport,
        Func<CancellationToken, Task<Func<bool>?>> check)
        => new(new HttpClient(transport), "https://mcp.example.test/", null, check);

    internal sealed class RecordingTransport(HttpStatusCode responseStatus = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<string> Attempts { get; } = [];
        public string? LastPostSession { get; private set; }
        public JsonObject? LastPost { get; private set; }
        public string[]? LastRequestHeaders { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                Attempts.Add("GET");
                return new HttpResponseMessage(responseStatus)
                {
                    Content = new StringContent("", Encoding.UTF8, new MediaTypeHeaderValue("text/event-stream"))
                };
            }

            var message = HttpMcpMessage.Parse(await request.Content!.ReadAsStringAsync(ct));
            Attempts.Add(message.Method!);
            LastPost = message.Root;
            LastRequestHeaders = request.Headers.Select(header => header.Key).ToArray();
            LastPostSession = request.Headers.TryGetValues("Mcp-Session-Id", out var ids) ? ids.Single() : null;
            var result = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = message.Id?.DeepClone(),
                ["result"] = new JsonObject()
            };
            var response = new HttpResponseMessage(responseStatus)
            {
                Content = new StringContent(result.ToJsonString(), Encoding.UTF8, "application/json")
            };
            if (message.Method == "initialize")
                response.Headers.Add("Mcp-Session-Id", "synthetic-session");
            return response;
        }
    }
}
