using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Grpc.Core;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.GrainInterfaces;
using Korat.Relay.V1;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Cloud.IntegrationTests;

/// <summary>
/// Increment 1 Task 4: HttpMcpProxyGrain against a real (in-process, localhost) Streamable-HTTP
/// MCP stub — proves consumer-initialize pass-through → notifications/initialized →
/// tools/call round-trip (Finding 16, B2), rejection of a request sent before
/// notifications/initialized, an SSE-formatted POST response is read correctly (Finding 16, B3),
/// auth header injection, an upstream error never leaks the raw body/secret, an oversized
/// upstream response is cut off (not forwarded — Crux Finding 15), and one-way dispatch does not
/// serialize a fast consumer behind a slow one (Crux Finding 13). Docker not required (the stub
/// is a plain Kestrel app on a random localhost port); SSRF guard's
/// AllowPrivateNetworks(Testing/Development) escape hatch
/// (Korat:Inference:Outbound:AllowPrivateNetworks) is required — see Step 4's silo bridge — for
/// localhost to pass validation from inside the Orleans test silo's own container.
/// </summary>
public sealed class HttpMcpProxyGrainTests(KoratIntegrationFixture fixture) : IClassFixture<KoratIntegrationFixture>
{
    private static readonly TimeSpan PushTimeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QuietGet_SurvivesIdleCollection_ThenLastCloseOrEvictReleasesActivation(bool evict)
    {
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var siblingDisconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var emit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gets = 0;
        var disconnects = 0;
        using var stub = await StartStubMcpServerAsync(async ctx =>
        {
            var request = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
            if (!request.TryGetProperty("id", out _)) { ctx.Response.StatusCode = 202; return; }
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("""{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-06-18","capabilities":{"resources":{"subscribe":true}}}}""");
        }, async ctx =>
        {
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.StartAsync();
            connected.TrySetResult();
            if (Interlocked.Increment(ref gets) == 2) secondConnected.TrySetResult();
            try
            {
                await emit.Task.WaitAsync(ctx.RequestAborted);
                await ctx.Response.WriteAsync("data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/resources/updated\",\"params\":{\"uri\":\"test://still-live\"}}\n\n");
                await ctx.Response.Body.FlushAsync();
                await Task.Delay(Timeout.InfiniteTimeSpan, ctx.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                siblingDisconnected.TrySetResult();
                if (Interlocked.Increment(ref disconnects) == 2) disconnected.TrySetResult();
            }
        });
        var (server, session, connection, writer) = await SetUpConsumerSessionAsync(stub.Url, McpServerAuthModes.None, null);
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);
        var sibling = await OpenConsumerConnectionAsync(server);
        try
        {
            await proxy.DispatchFrameAsync(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}"""), connection, session, default);
            await writer.ReadNextAsync(PushTimeout);
            await proxy.DispatchFrameAsync(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""), connection, session, default);
            await connected.Task.WaitAsync(PushTimeout);

            await proxy.DispatchFrameAsync(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}"""), sibling.ConnectionId, sibling.SessionId, default);
            await sibling.Writer.ReadNextAsync(PushTimeout);
            await proxy.DispatchFrameAsync(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""), sibling.ConnectionId, sibling.SessionId, default);
            await secondConnected.Task.WaitAsync(PushTimeout);
            await proxy.CloseConsumerSessionAsync(sibling.SessionId);
            await siblingDisconnected.Task.WaitAsync(PushTimeout);

            var (context, services) = FindHttpActivation(proxy);
            // Accelerate only the test's time scale: expire the dispatch grace period and
            // shorten the real grain timer. No calls to the proxy during the idle window.
            context.GetType().GetProperty("KeepAliveUntil")!.SetValue(context, DateTime.MinValue);
            GetConsumerKeepAliveTimer(context)!.Change(TimeSpan.Zero, TimeSpan.FromMilliseconds(50));
            await Task.Delay(800);
            await CollectIdleHttpActivations(services);

            Assert.False(context.Deactivated.IsCompleted, "Quiet live GET must not be idle-collected.");
            Assert.False(disconnected.Task.IsCompleted);
            emit.TrySetResult();
            var update = await writer.ReadNextAsync(PushTimeout);
            Assert.Equal("test://still-live", JsonSerializer.Deserialize<JsonElement>(update.Frame.Ciphertext.ToByteArray())
                .GetProperty("params").GetProperty("uri").GetString());

            if (evict) await proxy.EvictAsync();
            else await proxy.CloseConsumerSessionAsync(session);
            await disconnected.Task.WaitAsync(PushTimeout);
            await Task.Delay(800);
            await CollectIdleHttpActivations(services);
            await context.Deactivated.WaitAsync(PushTimeout);
        }
        finally
        {
            await proxy.CloseConsumerSessionAsync(session);
            await proxy.CloseConsumerSessionAsync(sibling.SessionId);
        }
    }

    // Runtime inspection avoids adding diagnostic methods to the production grain contract.
    // Collection is the actual Orleans collector, not a mocked lifecycle callback.
    private (global::Orleans.Runtime.IGrainContext Context, IServiceProvider Services) FindHttpActivation(IHttpMcpProxyGrain proxy)
    {
        var catalogType = Assembly.Load("Orleans.Runtime").GetType("Orleans.Runtime.Catalog", throwOnError: true)!;
        foreach (var silo in fixture.Cluster.GetActiveSilos())
        {
            var services = fixture.Cluster.GetSiloServiceProvider(silo.SiloAddress);
            var catalog = services.GetRequiredService(catalogType);
            object?[] args = [proxy.GetGrainId(), null];
            if ((bool)catalogType.GetMethod("TryGetGrainContext", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(catalog, args)!)
                return ((global::Orleans.Runtime.IGrainContext)args[1]!, services);
        }
        throw new InvalidOperationException("HTTP proxy activation not found.");
    }

    private static Task CollectIdleHttpActivations(IServiceProvider services)
    {
        var type = Assembly.Load("Orleans.Runtime").GetType("Orleans.Runtime.ActivationCollector", throwOnError: true)!;
        return (Task)type.GetMethod("CollectActivations")!.Invoke(services.GetRequiredService(type),
            [TimeSpan.FromMilliseconds(400), CancellationToken.None])!;
    }

    private static global::Orleans.Runtime.IGrainTimer? GetConsumerKeepAliveTimer(global::Orleans.Runtime.IGrainContext context)
        => (global::Orleans.Runtime.IGrainTimer?)typeof(Korat.Cloud.Gateways.HttpMcpProxyGrain)
            .GetField("_consumerKeepAliveTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(context.GrainInstance);

    [Fact]
    public async Task Initialize_WithoutNotificationCapabilities_DoesNotOpenGet()
    {
        var gets = 0;
        using var stub = await StartStubMcpServerAsync(async ctx =>
        {
            var request = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
            if (!request.TryGetProperty("id", out var id)) { ctx.Response.StatusCode = 202; return; }
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("""{"jsonrpc":"2.0","id":__ID__,"result":{"protocolVersion":"2025-06-18","capabilities":{"tools":{}}}}""".Replace("__ID__", id.GetRawText()));
        }, ctx => { Interlocked.Increment(ref gets); ctx.Response.StatusCode = 404; return Task.CompletedTask; });
        var (server, session, connection, writer) = await SetUpConsumerSessionAsync(stub.Url, McpServerAuthModes.None, null);
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);
        try
        {
            await proxy.DispatchFrameAsync(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}"""), connection, session, default);
            await writer.ReadNextAsync(PushTimeout);
            await proxy.DispatchFrameAsync(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""), connection, session, default);
            await proxy.DispatchFrameAsync(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}"""), connection, session, default);
            await writer.ReadNextAsync(PushTimeout);
            await Task.Delay(300);
            Assert.Equal(0, gets);
        }
        finally { await proxy.CloseConsumerSessionAsync(session); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetSse_EofRetriesWithBackoff_ThenDeliversUpdateOrObservableClose(bool recover)
    {
        var gets = 0;
        using var stub = await StartStubMcpServerAsync(async ctx =>
        {
            var request = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
            if (!request.TryGetProperty("id", out _)) { ctx.Response.StatusCode = 202; return; }
            // Without a stream the hub asks whether requests still work. This server is broken for them too.
            if (request.GetProperty("method").GetString() == "ping") { ctx.Response.StatusCode = 503; return; }
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("""{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-06-18","capabilities":{"resources":{"subscribe":true}}}}""");
        }, async ctx =>
        {
            var attempt = Interlocked.Increment(ref gets);
            ctx.Response.ContentType = "text/event-stream";
            if (attempt == 1 || !recover) { await ctx.Response.StartAsync(); return; }
            await ctx.Response.WriteAsync("data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/resources/updated\",\"params\":{\"uri\":\"test://recovered\"}}\n\n");
            await ctx.Response.Body.FlushAsync();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ctx.RequestAborted); }
            catch (OperationCanceledException) { }
        });
        var (server, session, connection, writer) = await SetUpConsumerSessionAsync(stub.Url, McpServerAuthModes.None, null);
        var sessionGrain = fixture.ClusterClient.GetGrain<ISessionGrain>(session.Value);
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);
        try
        {
            await proxy.DispatchFrameAsync(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}"""), connection, session, default);
            await writer.ReadNextAsync(PushTimeout);
            var (context, services) = FindHttpActivation(proxy);
            GetConsumerKeepAliveTimer(context)!.Change(TimeSpan.Zero, TimeSpan.FromMilliseconds(50));
            await proxy.DispatchFrameAsync(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""), connection, session, default);
            var pushed = await writer.ReadNextAsync(TimeSpan.FromSeconds(15));
            if (recover)
            {
                Assert.Equal(2, gets);
                Assert.Equal("test://recovered", JsonSerializer.Deserialize<JsonElement>(pushed.Frame.Ciphertext.ToByteArray()).GetProperty("params").GetProperty("uri").GetString());
            }
            else
            {
                Assert.Equal(3, gets);
                Assert.Equal(GatewayToNodeMessage.PayloadOneofCase.CloseSession, pushed.PayloadCase);
                Assert.Equal(session.Value, pushed.CloseSession.SessionId);
                Assert.Equal("upstream_notifications_unavailable", pushed.CloseSession.Reason);
                using var scope = fixture.Services.CreateScope();
                var repository = scope.ServiceProvider.GetRequiredService<Korat.Domain.Persistence.IMetadataRepository>();
                var stored = await repository.GetSessionAsync(session, default);
                Assert.NotNull(stored);
                Assert.Equal(SessionStatus.Closed, stored.Status);
                Assert.Equal(SessionCloseReason.ServerUnavailable, stored.CloseReason);
                // This removal happens on a detached GET task, not CloseConsumerSessionAsync.
                // The lifecycle timer must release its own keep-alive and dispatch grace.
                await Task.Delay(800);
                Assert.Null(GetConsumerKeepAliveTimer(context));
                await CollectIdleHttpActivations(services);
                await context.Deactivated.WaitAsync(PushTimeout);
            }
        }
        finally { await proxy.CloseConsumerSessionAsync(session); }
    }

    [Fact]
    public async Task GetSse_EndingAfterLastingStreams_KeepsTheSession()
    {
        var gets = 0;
        using var stub = await StartStubMcpServerAsync(async ctx =>
        {
            var request = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
            if (!request.TryGetProperty("id", out _)) { ctx.Response.StatusCode = 202; return; }
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("""{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-06-18","capabilities":{"resources":{"subscribe":true}}}}""");
        }, async ctx =>
        {
            ctx.Response.ContentType = "text/event-stream";
            if (Interlocked.Increment(ref gets) < 5) { await ctx.Response.StartAsync(); return; }
            await ctx.Response.WriteAsync("data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/resources/updated\",\"params\":{\"uri\":\"test://still-here\"}}\n\n");
            await ctx.Response.Body.FlushAsync();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ctx.RequestAborted); }
            catch (OperationCanceledException) { }
        });
        var (server, session, connection, writer) = await SetUpConsumerSessionAsync(stub.Url, McpServerAuthModes.None, null);
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);
        try
        {
            await proxy.DispatchFrameAsync(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}"""), connection, session, default);
            await writer.ReadNextAsync(PushTimeout);
            typeof(Korat.Cloud.Gateways.HttpMcpProxyGrain)
                .GetProperty("NotificationClock", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(FindHttpActivation(proxy).Context.GrainInstance, new MinutePerReadingClock());
            await proxy.DispatchFrameAsync(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""), connection, session, default);

            var pushed = await writer.ReadNextAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(GatewayToNodeMessage.PayloadOneofCase.Frame, pushed.PayloadCase);
            Assert.Contains("test://still-here", pushed.Frame.Ciphertext.ToStringUtf8());
        }
        finally { await proxy.CloseConsumerSessionAsync(session); }
    }

    [Theory]
    [InlineData(404, 0)]
    [InlineData(200, 0)]
    // The server takes its time to answer. Waiting for it is not an open stream.
    [InlineData(404, 31)]
    [InlineData(200, 31)]
    public async Task GetSse_FailingEveryTime_KeepsRequestsWorkingAndRetriesLessAndLess(int streamStatus, int secondsToAnswer)
    {
        const int Attempts = 12;
        var gets = 0;
        var pings = 0;
        var clock = new SkippingClock();
        var lastAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stub = await StartStubMcpServerAsync(ctx => AnswerWithSessionAsync(ctx, null, () => Interlocked.Increment(ref pings)), async ctx =>
        {
            if (Interlocked.Increment(ref gets) >= Attempts)
            {
                lastAttempt.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ctx.RequestAborted); }
                catch (OperationCanceledException) { }
                return;
            }
            clock.Advance(TimeSpan.FromSeconds(secondsToAnswer));
            // 200 is a stream that ends at once.
            ctx.Response.StatusCode = streamStatus;
            if (streamStatus == 200) ctx.Response.ContentType = "text/event-stream";
        });
        var (server, session, connection, writer) = await SetUpConsumerSessionAsync(stub.Url, McpServerAuthModes.None, null);
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);
        try
        {
            await SayAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""");
            await writer.ReadNextAsync(PushTimeout);
            SetNotificationClock(proxy, clock);
            await SayAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            await lastAttempt.Task.WaitAsync(TimeSpan.FromSeconds(30));

            await SayAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{}}""");
            GatewayToNodeMessage pushed;
            // The app may be told to read its lists again before it gets the answer.
            do pushed = await writer.ReadNextAsync(PushTimeout);
            while (pushed.PayloadCase == GatewayToNodeMessage.PayloadOneofCase.Frame
                && pushed.Frame.Ciphertext.ToStringUtf8().Contains("list_changed", StringComparison.Ordinal));
            Assert.Equal(GatewayToNodeMessage.PayloadOneofCase.Frame, pushed.PayloadCase);
            var answer = JsonSerializer.Deserialize<JsonElement>(pushed.Frame.Ciphertext.ToByteArray());
            Assert.Equal(2, answer.GetProperty("id").GetInt32());
            Assert.True(answer.TryGetProperty("result", out _));

            Assert.Equal(new double[] { 1, 2, 4, 8, 16, 32, 64, 128, 256, 300, 300 }, clock.Pauses.Select(p => p.TotalSeconds));
            Assert.Equal(Attempts - 3, pings); // before every pause from the third on
            Assert.Equal(SessionStatus.Active, (await StoredSessionAsync(session)).Status);
        }
        finally { await proxy.CloseConsumerSessionAsync(session); }

        Task SayAsync(string json) => proxy.DispatchFrameAsync(Encoding.UTF8.GetBytes(json), connection, session, default);
    }

    [Fact]
    public async Task GetSse_ComingBackAfterAGap_TellsTheAppToReadTheListsAgain()
    {
        var gets = 0;
        using var stub = await StartStubMcpServerAsync(AnswerWithSessionAsync, async ctx =>
        {
            if (Interlocked.Increment(ref gets) < 6) { ctx.Response.StatusCode = 404; return; }
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.Body.FlushAsync(); // sends the headers
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ctx.RequestAborted); }
            catch (OperationCanceledException) { }
        });
        var (server, session, connection, writer) = await SetUpConsumerSessionAsync(stub.Url, McpServerAuthModes.None, null);
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);
        try
        {
            await SayAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""");
            await writer.ReadNextAsync(PushTimeout);
            SetNotificationClock(proxy, new SkippingClock());
            await SayAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");

            // The server announces changes of its tools only, so nothing is said about its prompts.
            var told = await writer.ReadNextAsync(PushTimeout);
            Assert.Equal("""{"jsonrpc":"2.0","method":"notifications/tools/list_changed"}""", told.Frame.Ciphertext.ToStringUtf8().TrimEnd());
            Assert.Equal(6, gets);
            await SayAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
            var answer = await writer.ReadNextAsync(PushTimeout);
            Assert.Contains("\"id\":2", answer.Frame.Ciphertext.ToStringUtf8());
        }
        finally { await proxy.CloseConsumerSessionAsync(session); }

        Task SayAsync(string json) => proxy.DispatchFrameAsync(Encoding.UTF8.GetBytes(json), connection, session, default);
    }

    [Fact]
    public async Task GetSse_WithoutAFreePlace_KeepsTheSessionAndOpensLater()
    {
        var gets = 0;
        using var stub = await StartStubMcpServerAsync(AnswerWithSessionAsync, async ctx =>
        {
            Interlocked.Increment(ref gets);
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.Body.FlushAsync(); // sends the headers
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ctx.RequestAborted); }
            catch (OperationCanceledException) { }
        });
        var (server, session, connection, writer) = await SetUpConsumerSessionAsync(stub.Url, McpServerAuthModes.None, null);
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);
        try
        {
            await SayAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""");
            await writer.ReadNextAsync(PushTimeout);
            var clock = new SkippingClock();
            SetNotificationClock(proxy, clock);
            // Other sessions of this server have taken every place.
            var places = (SemaphoreSlim)typeof(Korat.Cloud.Gateways.HttpMcpProxyGrain)
                .GetField("_notificationStreams", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(FindHttpActivation(proxy).Context.GrainInstance)!;
            var taken = 0;
            while (places.Wait(0)) taken++;
            await SayAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            await SayAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
            var answer = await writer.ReadNextAsync(PushTimeout);
            Assert.Contains("\"id\":2", answer.Frame.Ciphertext.ToStringUtf8());
            using (var limit = new CancellationTokenSource(PushTimeout))
                while (clock.Pauses.Count < 4) await Task.Delay(10, limit.Token);
            Assert.Equal(0, gets);

            places.Release(taken);
            var told = await writer.ReadNextAsync(PushTimeout);
            Assert.Contains("notifications/tools/list_changed", told.Frame.Ciphertext.ToStringUtf8());
            Assert.Equal(1, gets);
        }
        finally { await proxy.CloseConsumerSessionAsync(session); }

        Task SayAsync(string json) => proxy.DispatchFrameAsync(Encoding.UTF8.GetBytes(json), connection, session, default);
    }

    [Theory]
    [InlineData("""{"jsonrpc":"2.0","id":ID,"result":{}}""", true)]
    // A server without ping still answers this very request.
    [InlineData("""{"jsonrpc":"2.0","id":ID,"error":{"code":-32601,"message":"Method not found"}}""", true)]
    [InlineData("""{}""", false)]
    [InlineData("""{"jsonrpc":"2.0","id":"different","result":{}}""", false)]
    [InlineData("""{"jsonrpc":"2.0","id":ID}""", false)]
    [InlineData("""{"jsonrpc":"2.0","id":ID,"result":null}""", false)]
    [InlineData("""{"jsonrpc":"2.0","id":ID,"error":"no"}""", false)]
    [InlineData("""{"jsonrpc":"2.0","id":ID,"result":{},"error":{"code":1,"message":"both"}}""", false)]
    [InlineData("""{"id":ID,"result":{}}""", false)]
    public async Task WithoutAStream_OnlyAnAnswerToThePingKeepsTheSession(string answerToPing, bool keeps)
    {
        var gets = 0;
        var goesOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stub = await StartStubMcpServerAsync(
            ctx => AnswerWithSessionAsync(ctx, answerToPing),
            ctx =>
            {
                if (Interlocked.Increment(ref gets) == 6) goesOn.TrySetResult();
                ctx.Response.StatusCode = 404;
                return Task.CompletedTask;
            });
        var (server, session, connection, writer) = await SetUpConsumerSessionAsync(stub.Url, McpServerAuthModes.None, null);
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);
        try
        {
            await SayAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""");
            await writer.ReadNextAsync(PushTimeout);
            SetNotificationClock(proxy, new SkippingClock());
            await SayAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            if (keeps)
            {
                await goesOn.Task.WaitAsync(PushTimeout);
                Assert.Equal(SessionStatus.Active, (await StoredSessionAsync(session)).Status);
                return;
            }

            var closed = await writer.ReadNextAsync(PushTimeout);
            Assert.Equal(GatewayToNodeMessage.PayloadOneofCase.CloseSession, closed.PayloadCase);
            Assert.Equal(SessionStatus.Closed, (await StoredSessionAsync(session)).Status);
            Assert.Equal(3, gets);
        }
        finally { await proxy.CloseConsumerSessionAsync(session); }

        Task SayAsync(string json) => proxy.DispatchFrameAsync(Encoding.UTF8.GetBytes(json), connection, session, default);
    }

    [Theory]
    [InlineData("notifications/initialized", 0)]
    [InlineData("notifications/cancelled", 1)]
    public async Task SessionEndedDuringANotification_IsClosedWithoutAnAnswer(string method, int streams)
    {
        var gets = 0;
        var afterTheEnd = 0;
        var ended = false;
        var streamOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stub = await StartStubMcpServerAsync(
            async ctx =>
            {
                if (Volatile.Read(ref ended)) Interlocked.Increment(ref afterTheEnd);
                ctx.Request.EnableBuffering();
                using var body = new StreamReader(ctx.Request.Body, leaveOpen: true);
                var ends = (await body.ReadToEndAsync()).Contains(method, StringComparison.Ordinal);
                ctx.Request.Body.Position = 0;
                if (!ends) { await AnswerWithSessionAsync(ctx); return; }
                Assert.Equal("upstream", ctx.Request.Headers["Mcp-Session-Id"]);
                Volatile.Write(ref ended, true);
                ctx.Response.StatusCode = 404;
            },
            async ctx =>
            {
                Interlocked.Increment(ref gets);
                ctx.Response.ContentType = "text/event-stream";
                await ctx.Response.Body.FlushAsync(); // sends the headers
                streamOpen.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ctx.RequestAborted); }
                catch (OperationCanceledException) { }
            });
        var (server, session, connection, writer) = await SetUpConsumerSessionAsync(stub.Url, McpServerAuthModes.None, null);
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);
        try
        {
            await SayAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""");
            await writer.ReadNextAsync(PushTimeout);
            SetNotificationClock(proxy, new SkippingClock());
            await SayAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            if (streams > 0)
            {
                await streamOpen.Task.WaitAsync(PushTimeout);
                await SayAsync("{\"jsonrpc\":\"2.0\",\"method\":\"" + method + "\"}");
            }

            // A notification has no answer, so the end of the session is all the app gets.
            var closed = await writer.ReadNextAsync(PushTimeout);
            Assert.Equal(GatewayToNodeMessage.PayloadOneofCase.CloseSession, closed.PayloadCase);
            Assert.Equal("upstream_session_ended", closed.CloseSession.Reason);
            Assert.Equal(SessionStatus.Closed, (await StoredSessionAsync(session)).Status);
            Assert.Equal(streams, gets);
            Assert.Equal(0, afterTheEnd);
        }
        finally { await proxy.CloseConsumerSessionAsync(session); }

        Task SayAsync(string json) => proxy.DispatchFrameAsync(Encoding.UTF8.GetBytes(json), connection, session, default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SessionEndedByTheServer_IsClosed(bool duringRequest)
    {
        var ended = false;
        var afterTheEnd = 0;
        var streamOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var endStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stub = await StartStubMcpServerAsync(
            ctx =>
            {
                if (!Volatile.Read(ref ended)) return AnswerWithSessionAsync(ctx);
                Interlocked.Increment(ref afterTheEnd);
                Assert.Equal("upstream", ctx.Request.Headers["Mcp-Session-Id"]);
                ctx.Response.StatusCode = 404;
                return Task.CompletedTask;
            },
            async ctx =>
            {
                if (Volatile.Read(ref ended)) { ctx.Response.StatusCode = 404; return; }
                ctx.Response.ContentType = "text/event-stream";
                await ctx.Response.Body.FlushAsync(); // sends the headers
                streamOpen.TrySetResult();
                try { await endStream.Task.WaitAsync(ctx.RequestAborted); }
                catch (OperationCanceledException) { }
            });
        var (server, session, connection, writer) = await SetUpConsumerSessionAsync(stub.Url, McpServerAuthModes.None, null);
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);
        try
        {
            await SayAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""");
            await writer.ReadNextAsync(PushTimeout);
            SetNotificationClock(proxy, new SkippingClock());
            await SayAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            await streamOpen.Task.WaitAsync(PushTimeout);
            Volatile.Write(ref ended, true);

            if (duringRequest)
            {
                // The stream is still open. The request alone shows that the session is gone.
                await SayAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{}}""");
                var answer = JsonSerializer.Deserialize<JsonElement>((await writer.ReadNextAsync(PushTimeout)).Frame.Ciphertext.ToByteArray());
                Assert.Equal(2, answer.GetProperty("id").GetInt32());
                Assert.Equal("The MCP server ended this session.", answer.GetProperty("error").GetProperty("message").GetString());
            }
            else endStream.TrySetResult(); // the ping gets the 404

            var closed = await writer.ReadNextAsync(PushTimeout);
            Assert.Equal(GatewayToNodeMessage.PayloadOneofCase.CloseSession, closed.PayloadCase);
            Assert.Equal(session.Value, closed.CloseSession.SessionId);
            Assert.Equal("upstream_session_ended", closed.CloseSession.Reason);
            Assert.Equal(SessionStatus.Closed, (await StoredSessionAsync(session)).Status);

            // What the app still sends does not reach the server.
            await SayAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/list"}""");
            await Task.Delay(250); // nothing announces a POST that is not sent
            Assert.Equal(1, afterTheEnd);
        }
        finally { await proxy.CloseConsumerSessionAsync(session); }

        Task SayAsync(string json) => proxy.DispatchFrameAsync(Encoding.UTF8.GetBytes(json), connection, session, default);
    }

    [Fact]
    public async Task NotFoundWithoutAnUpstreamSession_IsOnlyAnError()
    {
        using var stub = await StartStubMcpServerAsync(async ctx =>
        {
            var request = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
            if (!request.TryGetProperty("id", out var id)) { ctx.Response.StatusCode = 202; return; }
            if (request.GetProperty("method").GetString() == "tools/call") { ctx.Response.StatusCode = 404; return; }
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync($$$$"""{"jsonrpc":"2.0","id":{{{{id.GetRawText()}}}},"result":{"protocolVersion":"2025-06-18","capabilities":{}}}""");
        });
        var (server, session, connection, writer) = await SetUpConsumerSessionAsync(stub.Url, McpServerAuthModes.None, null);
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);
        try
        {
            foreach (var (id, method, works) in new[] { (1, "tools/list", true), (2, "tools/call", false), (3, "tools/list", true) })
            {
                await proxy.DispatchFrameAsync(Encoding.UTF8.GetBytes($$"""{"jsonrpc":"2.0","id":{{id}},"method":"{{method}}"}"""), connection, session, default);
                var pushed = await writer.ReadNextAsync(PushTimeout);
                Assert.Equal(GatewayToNodeMessage.PayloadOneofCase.Frame, pushed.PayloadCase);
                var answer = JsonSerializer.Deserialize<JsonElement>(pushed.Frame.Ciphertext.ToByteArray());
                Assert.Equal(id, answer.GetProperty("id").GetInt32());
                Assert.Equal(works, answer.TryGetProperty("result", out _));
            }
        }
        finally { await proxy.CloseConsumerSessionAsync(session); }
    }

    /// <summary>A server that keeps a session, says that its lists can change, and answers every request.</summary>
    private static Task AnswerWithSessionAsync(HttpContext ctx) => AnswerWithSessionAsync(ctx, null);

    private static async Task AnswerWithSessionAsync(HttpContext ctx, string? answerToPing, Action? onPing = null)
    {
        var request = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
        if (!request.TryGetProperty("id", out var id)) { ctx.Response.StatusCode = 202; return; }
        ctx.Response.ContentType = "application/json";
        ctx.Response.Headers["Mcp-Session-Id"] = "upstream";
        if (request.GetProperty("method").GetString() == "ping")
        {
            onPing?.Invoke();
            answerToPing ??= """{"jsonrpc":"2.0","id":ID,"result":{}}""";
            await ctx.Response.WriteAsync(answerToPing.Replace("ID", id.GetRawText(), StringComparison.Ordinal));
            return;
        }
        var result = request.GetProperty("method").GetString() == "initialize"
            ? """{"protocolVersion":"2025-06-18","capabilities":{"tools":{"listChanged":true},"prompts":{}}}"""
            : "{}";
        await ctx.Response.WriteAsync($$"""{"jsonrpc":"2.0","id":{{id.GetRawText()}},"result":{{result}}}""");
    }

    private async Task<Korat.Domain.Entities.RelaySession> StoredSessionAsync(SessionId session)
    {
        using var scope = fixture.Services.CreateScope();
        var stored = await scope.ServiceProvider.GetRequiredService<Korat.Domain.Persistence.IMetadataRepository>()
            .GetSessionAsync(session, default);
        Assert.NotNull(stored);
        return stored;
    }

    private void SetNotificationClock(IHttpMcpProxyGrain proxy, TimeProvider clock) =>
        typeof(Korat.Cloud.Gateways.HttpMcpProxyGrain)
            .GetProperty("NotificationClock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(FindHttpActivation(proxy).Context.GrainInstance, clock);

    /// <summary>Notes every pause and ends it at once. The time itself moves on as told.</summary>
    private sealed class SkippingClock : TimeProvider
    {
        private long _advanced;
        public void Advance(TimeSpan time) => Interlocked.Add(ref _advanced, (long)(time.TotalSeconds * TimestampFrequency));
        public override long GetTimestamp() => base.GetTimestamp() + Interlocked.Read(ref _advanced);
        public System.Collections.Concurrent.ConcurrentQueue<TimeSpan> Pauses { get; } = new();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Pauses.Enqueue(dueTime);
            return base.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }

    /// <summary>Every stream seems to last a minute: the clock is read once when it opens and once when it ends.</summary>
    private sealed class MinutePerReadingClock : TimeProvider
    {
        private long _timestamp;
        public override long GetTimestamp() => Interlocked.Add(ref _timestamp, TimestampFrequency * 60);
    }

    [Fact]
    public async Task PostSse_InterimNotificationUsesConsumerRelayRoute()
    {
        using var stub = await StartStubMcpServerAsync(async ctx =>
        {
            var request = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
            var method = request.GetProperty("method").GetString();
            if (method == "notifications/initialized") { ctx.Response.StatusCode = 202; return; }
            var id = request.GetProperty("id").GetRawText();
            if (method == "initialize")
            {
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync($$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"protocolVersion":"2025-06-18","capabilities":{}}}""");
                return;
            }
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.WriteAsync("data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/resources/updated\",\"params\":{\"uri\":\"test://item\"}}\n\n");
            await ctx.Response.WriteAsync("data: " + $$$"""{"jsonrpc":"2.0","id":{{{id}}},"result":{}}""" + "\n\n");
        });
        var (server, session, connection, writer) = await SetUpConsumerSessionAsync(stub.Url, McpServerAuthModes.None, null);
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);
        try
        {
            await proxy.DispatchFrameAsync(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":7,"method":"resources/read","params":{"uri":"test://item"}}"""), connection, session, default);
            var notification = await writer.ReadNextAsync(PushTimeout);
            var json = JsonSerializer.Deserialize<JsonElement>(notification.Frame.Ciphertext.ToByteArray());
            Assert.Equal("notifications/resources/updated", json.GetProperty("method").GetString());
            Assert.Equal("test://item", json.GetProperty("params").GetProperty("uri").GetString());
            var response = await writer.ReadNextAsync(PushTimeout);
            Assert.Equal(7, JsonSerializer.Deserialize<JsonElement>(response.Frame.Ciphertext.ToByteArray()).GetProperty("id").GetInt32());
        }
        finally { await proxy.CloseConsumerSessionAsync(session); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task GetSse_NotificationUsesConsumerRoute_AndCloseOrEvictCancelsStream(bool evict, bool initializedPostFails)
    {
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gets = 0;
        string? getAuth = null;
        string? getVersion = null;
        using var stub = await StartStubMcpServerAsync(async ctx =>
        {
            var request = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
            if (request.GetProperty("method").GetString() == "notifications/initialized") { ctx.Response.StatusCode = initializedPostFails ? 500 : 202; return; }
            ctx.Response.ContentType = "application/json";
            ctx.Response.Headers["Mcp-Session-Id"] = "private-upstream-session";
            await ctx.Response.WriteAsync("""{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-03-26","capabilities":{"resources":{"subscribe":true,"listChanged":true}}}}""");
        }, async ctx =>
        {
            Interlocked.Increment(ref gets);
            getAuth = ctx.Request.Headers.Authorization;
            getVersion = ctx.Request.Headers["MCP-Protocol-Version"];
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.WriteAsync("data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/resources/list_changed\"}\n\n");
            await ctx.Response.Body.FlushAsync();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ctx.RequestAborted); }
            catch (OperationCanceledException) { disconnected.TrySetResult(); }
        });
        var (server, session, connection, writer) = await SetUpConsumerSessionAsync(stub.Url, McpServerAuthModes.Bearer, "upstream-token");
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);
        try
        {
            await proxy.DispatchFrameAsync(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}"""), connection, session, default);
            await writer.ReadNextAsync(PushTimeout);
            await proxy.DispatchFrameAsync(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""), connection, session, default);
            var notification = await writer.ReadNextAsync(PushTimeout);
            var text = Encoding.UTF8.GetString(notification.Frame.Ciphertext.ToByteArray());
            Assert.Equal("notifications/resources/list_changed", JsonSerializer.Deserialize<JsonElement>(text).GetProperty("method").GetString());
            Assert.DoesNotContain("upstream-token", text);
            Assert.DoesNotContain("private-upstream-session", text);
            Assert.Equal("Bearer upstream-token", getAuth);
            Assert.Equal("2025-03-26", getVersion);
            Assert.Equal(1, gets);
            if (evict) await proxy.EvictAsync(); else await proxy.CloseConsumerSessionAsync(session);
            await disconnected.Task.WaitAsync(PushTimeout);
        }
        finally { await proxy.CloseConsumerSessionAsync(session); }
    }

    /// <summary>
    /// Finding 16, B2: the NORMAL path — a real consumer-shaped handshake. The stub's "initialize"
    /// response must be pushed back carrying the CONSUMER's own id (0, not the client's internal
    /// bookkeeping id — proves genuine pass-through, not a reconstruction). No push at all is
    /// expected for "notifications/initialized" (it's a notification). "tools/call" only succeeds
    /// AFTER that notification — proving the handshake barrier was correctly lifted, not just
    /// skipped.
    /// </summary>
    [Fact]
    public async Task DispatchFrameAsync_PassesThroughConsumerInitialize_ThenForwardsToolsCall_WithAuthHeaderInjected()
    {
        string? observedAuthHeader = null;
        using var stub = await StartStubMcpServerAsync(async ctx =>
        {
            observedAuthHeader = ctx.Request.Headers.Authorization.ToString();
            var reqDoc = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
            var method = reqDoc.TryGetProperty("method", out var m) ? m.GetString() : null;
            var id = reqDoc.TryGetProperty("id", out var idEl) ? idEl.GetRawText() : "null";

            if (method == "notifications/initialized")
            {
                // Finding 16, B2: a notification gets 202 Accepted with NO body — the client must
                // not attempt to parse an empty response as JSON-RPC.
                ctx.Response.StatusCode = 202;
                return;
            }

            ctx.Response.ContentType = "application/json";
            string responseJson = method switch
            {
                "initialize" => $$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"protocolVersion":"2025-06-18","capabilities":{},"serverInfo":{"name":"stub","version":"1"}}}""",
                "tools/call" => $$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"content":[{"type":"text","text":"ok"}]}}""",
                _ => $$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"error":{"code":-32601,"message":"method not found"}}"""
            };
            await ctx.Response.WriteAsync(responseJson);
        });

        var (server, sessionId, connectionId, writer) = await SetUpConsumerSessionAsync(stub.Url, McpServerAuthModes.Bearer, "s3cr3t-token");
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);

        // 1. The consumer's own "initialize" — this IS the upstream initialize (pass-through).
        var initializeRequest = Encoding.UTF8.GetBytes(
            """{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"korat-space","version":"0"}}}""");
        await proxy.DispatchFrameAsync(initializeRequest, connectionId, sessionId, default);
        var initPushed = await writer.ReadNextAsync(PushTimeout);
        var initResponseJson = JsonSerializer.Deserialize<JsonElement>(initPushed.Frame.Ciphertext.ToByteArray());
        Assert.Equal(0, initResponseJson.GetProperty("id").GetInt32()); // the CONSUMER's own id — proves pass-through, not reconstruction.
        Assert.Equal("Bearer s3cr3t-token", observedAuthHeader);

        // 2. The consumer's "notifications/initialized" — a notification, no push expected.
        var notifiedFrame = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        await proxy.DispatchFrameAsync(notifiedFrame, connectionId, sessionId, default);

        // 3. Now tools/call succeeds — the handshake barrier was correctly lifted.
        var toolsCallRequest = Encoding.UTF8.GetBytes(
            """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"echo","arguments":{}}}""");
        await proxy.DispatchFrameAsync(toolsCallRequest, connectionId, sessionId, default);
        var pushed = await writer.ReadNextAsync(PushTimeout);

        var responseJson = JsonSerializer.Deserialize<JsonElement>(pushed.Frame.Ciphertext.ToByteArray());
        Assert.Equal(7, responseJson.GetProperty("id").GetInt32());
        Assert.Equal("ok", responseJson.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
    }

    /// <summary>
    /// Finding 16, B2: a request sent BEFORE the consumer's own "notifications/initialized" (but
    /// after "initialize") must be rejected — mirrors the MCP handshake's own ordering
    /// requirement. This is also what proves Finding 16 M6's FIFO ordering fix actually matters:
    /// under the old per-frame-Task.Run design this assertion would be flaky (a race could let
    /// the barrier lift before this request is processed even though it was dispatched first).
    /// </summary>
    [Fact]
    public async Task DispatchFrameAsync_RejectsRequestBeforeNotificationsInitialized()
    {
        using var stub = await StartStubMcpServerAsync(async ctx =>
        {
            var reqDoc = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
            var id = reqDoc.TryGetProperty("id", out var idEl) ? idEl.GetRawText() : "null";
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync($$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"protocolVersion":"2025-06-18","capabilities":{}}}""");
        });

        var (server, sessionId, connectionId, writer) = await SetUpConsumerSessionAsync(stub.Url, McpServerAuthModes.None, secret: null);
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);

        var initializeRequest = Encoding.UTF8.GetBytes(
            """{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"korat-space","version":"0"}}}""");
        await proxy.DispatchFrameAsync(initializeRequest, connectionId, sessionId, default);
        await writer.ReadNextAsync(PushTimeout); // drain the initialize response.

        // Skip notifications/initialized — go straight to a request.
        var toolsCallRequest = Encoding.UTF8.GetBytes(
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{}}""");
        await proxy.DispatchFrameAsync(toolsCallRequest, connectionId, sessionId, default);
        var pushed = await writer.ReadNextAsync(PushTimeout);

        var responseJson = JsonSerializer.Deserialize<JsonElement>(pushed.Frame.Ciphertext.ToByteArray());
        Assert.Equal(1, responseJson.GetProperty("id").GetInt32());
        Assert.Equal(-32002, responseJson.GetProperty("error").GetProperty("code").GetInt32());
    }

    /// <summary>
    /// Fable-gate FIX 3 (T4 unhappy-path hardening, [MUST-FIX]): `notifications/initialized` must
    /// lift `consumer.PastInitializedBarrier` from the CONSUMER's own handshake state, not from
    /// upstream notification-delivery success. Before this fix, the barrier was set only AFTER
    /// `SendNotificationAsync` returned — so a single transient upstream failure on that ONE
    /// notification (the consumer sends it exactly once) meant the barrier never lifted, and
    /// EVERY subsequent request would be rejected -32002 forever. This stub aborts the connection
    /// specifically for "notifications/initialized" (so `HttpMcpClient.SendNotificationAsync`'s
    /// own `httpClient.SendAsync` throws, wrapped as `HttpMcpUpstreamException`) but serves
    /// "tools/call" normally — proving a transient upstream blip on the notification cannot brick
    /// request admission.
    /// </summary>
    [Fact]
    public async Task DispatchFrameAsync_NotificationUpstreamFailure_StillLiftsInitializedBarrier_SubsequentRequestSucceeds()
    {
        using var stub = await StartStubMcpServerAsync(async ctx =>
        {
            var reqDoc = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
            var method = reqDoc.TryGetProperty("method", out var m) ? m.GetString() : null;
            var id = reqDoc.TryGetProperty("id", out var idEl) ? idEl.GetRawText() : "null";

            if (method == "notifications/initialized")
            {
                // FIX 3: force a transient upstream failure on the ONE notification the consumer
                // ever sends — abort the connection so SendNotificationAsync's own SendAsync call
                // throws HttpRequestException (wrapped as HttpMcpUpstreamException) rather than
                // completing with a status code.
                ctx.Abort();
                return;
            }

            ctx.Response.ContentType = "application/json";
            string responseJson = method switch
            {
                "initialize" => $$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"protocolVersion":"2025-06-18","capabilities":{}}}""",
                "tools/call" => $$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"content":[{"type":"text","text":"ok"}]}}""",
                _ => $$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"error":{"code":-32601,"message":"method not found"}}"""
            };
            await ctx.Response.WriteAsync(responseJson);
        });

        var (server, sessionId, connectionId, writer) = await SetUpConsumerSessionAsync(stub.Url, McpServerAuthModes.None, secret: null);
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);

        var initializeRequest = Encoding.UTF8.GetBytes(
            """{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"korat-space","version":"0"}}}""");
        await proxy.DispatchFrameAsync(initializeRequest, connectionId, sessionId, default);
        await writer.ReadNextAsync(PushTimeout); // drain the initialize response.

        // notifications/initialized — the stub aborts the connection, so the upstream POST fails.
        // No push is expected either way (it's a notification).
        var notifiedFrame = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        await proxy.DispatchFrameAsync(notifiedFrame, connectionId, sessionId, default);

        // Pre-fix: PastInitializedBarrier is set AFTER SendNotificationAsync returns, so the
        // thrown HttpMcpUpstreamException means it never lifts — this would come back -32002.
        // Post-fix: the barrier lifts from the CONSUMER's own handshake state, independent of
        // whether the upstream notification delivery succeeded.
        var toolsCallRequest = Encoding.UTF8.GetBytes(
            """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"echo","arguments":{}}}""");
        await proxy.DispatchFrameAsync(toolsCallRequest, connectionId, sessionId, default);
        var pushed = await writer.ReadNextAsync(PushTimeout);

        var responseJson2 = JsonSerializer.Deserialize<JsonElement>(pushed.Frame.Ciphertext.ToByteArray());
        Assert.Equal(7, responseJson2.GetProperty("id").GetInt32());
        Assert.Equal("ok", responseJson2.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
    }

    /// <summary>
    /// Finding 16, B3: the upstream MAY reply to a JSON-RPC request with an SSE stream instead of
    /// a direct JSON body. This stub answers "tools/call" with `Content-Type: text/event-stream`
    /// carrying ONE event whose data is the matching JSON-RPC response — proves HttpMcpClient's
    /// minimal SSE reader parses it and the grain pushes the correct result to the consumer.
    /// </summary>
    [Fact]
    public async Task DispatchFrameAsync_SseResponse_ReturnsMatchingIdResult()
    {
        using var stub = await StartStubMcpServerAsync(async ctx =>
        {
            var reqDoc = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
            var method = reqDoc.TryGetProperty("method", out var m) ? m.GetString() : null;
            var id = reqDoc.TryGetProperty("id", out var idEl) ? idEl.GetRawText() : "null";

            if (method == "initialize")
            {
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync($$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"protocolVersion":"2025-06-18","capabilities":{}}}""");
                return;
            }

            // Finding 16, B3: SSE response — a single event carrying the matching JSON-RPC result.
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.WriteAsync($"data: {{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"content\":[{{\"type\":\"text\",\"text\":\"sse-ok\"}}]}}}}\n\n");
        });

        var (server, sessionId, connectionId, writer) = await SetUpConsumerSessionAsync(stub.Url, McpServerAuthModes.None, secret: null);
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);
        var request = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{}}""");

        await proxy.DispatchFrameAsync(request, connectionId, sessionId, default);
        var pushed = await writer.ReadNextAsync(PushTimeout);
        var responseJson = JsonSerializer.Deserialize<JsonElement>(pushed.Frame.Ciphertext.ToByteArray());

        Assert.Equal(3, responseJson.GetProperty("id").GetInt32());
        Assert.Equal("sse-ok", responseJson.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
    }

    // Eviction lets a running request finish. The change inside its POST belongs to
    // the request, so both the change and the reply still reach the app.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EvictAsync_KeepsTheRunningRequestsResultOrTerminalError(bool ended)
    {
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stub = await StartStubMcpServerAsync(async ctx =>
        {
            var request = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
            if (request.GetProperty("method").GetString() == "initialize")
            {
                ctx.Response.Headers["Mcp-Session-Id"] = "upstream";
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync("""{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-06-18","capabilities":{}}}""");
                return;
            }
            if (request.GetProperty("method").GetString() == "notifications/initialized")
            {
                ctx.Response.StatusCode = StatusCodes.Status202Accepted;
                return;
            }
            Assert.Equal("tools/call", request.GetProperty("method").GetString());
            Assert.Equal("read_runbook", request.GetProperty("params").GetProperty("name").GetString());
            Assert.Equal("upstream", ctx.Request.Headers["Mcp-Session-Id"]);
            called.TrySetResult();
            await answer.Task.WaitAsync(ctx.RequestAborted);
            if (ended)
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.WriteAsync("data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/tools/list_changed\"}\n\n" +
                "data: {\"jsonrpc\":\"2.0\",\"id\":3,\"result\":{\"content\":[{\"type\":\"text\",\"text\":\"Synthetic rollback runbook\"}]}}\n\n");
        });
        var (server, session, connection, writer) = await SetUpConsumerSessionAsync(stub.Url, McpServerAuthModes.None, null);
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);
        try
        {
            await proxy.DispatchFrameAsync(Encoding.UTF8.GetBytes(
                """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"read_runbook","arguments":{}}}"""),
                connection, session, default);
            await called.Task.WaitAsync(PushTimeout);
            await proxy.EvictAsync();
            answer.TrySetResult();

            if (!ended)
            {
                var change = JsonSerializer.Deserialize<JsonElement>((await writer.ReadNextAsync(PushTimeout)).Frame.Ciphertext.ToByteArray());
                Assert.Equal("notifications/tools/list_changed", change.GetProperty("method").GetString());
            }
            var reply = JsonSerializer.Deserialize<JsonElement>((await writer.ReadNextAsync(PushTimeout)).Frame.Ciphertext.ToByteArray());
            Assert.Equal(3, reply.GetProperty("id").GetInt32());
            if (ended)
                Assert.Equal("The MCP server ended this session.", reply.GetProperty("error").GetProperty("message").GetString());
            else
                Assert.Equal("Synthetic rollback runbook", reply.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
        }
        finally
        {
            answer.TrySetResult();
            await proxy.CloseConsumerSessionAsync(session);
        }
    }

    /// <summary>
    /// Fable-gate FIX 1 (T4 unhappy-path hardening, [BLOCKER]): the SSE reader must bound the
    /// per-message size at the STREAM level, not just after a completed "line" returns from
    /// StreamReader. Before this fix, `ReadSseResponseAsync` only checked `totalBytes &gt; maxBytes`
    /// AFTER `reader.ReadLineAsync` returned a full line — but `StreamReader.ReadLineAsync` has no
    /// bound on how large a single line it will assemble before returning (it just keeps appending
    /// to an internal buffer until it finds '\n' or hits end-of-stream). A hostile upstream that
    /// streams past the cap with NO newline defeats the per-line check entirely until the stream
    /// closes — for a truly hostile NEVER-closing stream this means unbounded buffering / a hang,
    /// which is impractical to assert directly in a fast, deterministic unit test without risking
    /// the test itself hanging. Per the fable gate's own guidance, this test instead uses a FINITE
    /// stream just over the per-message cap (no newline anywhere) and asserts the bounded-size
    /// error is still produced promptly — proving the fix's stream-level decorator (which throws
    /// the moment CUMULATIVE bytes read from the underlying stream exceed the cap, regardless of
    /// newline placement) is what's doing the bounding, not a lucky finite-stream coincidence.
    /// See this test's `notes` entry in the fix-up task for why a true hang-based fail-before
    /// assertion was not attempted here.
    /// </summary>
    [Fact]
    public async Task DispatchFrameAsync_SseResponse_NoNewlineOverPerMessageCap_CutOffWithCleanError_NotForwarded()
    {
        var oversized = new string('x', (int)Korat.Domain.Entities.PayloadLimitPolicy.DefaultPerMessageBytes + 1024);
        using var stub = await StartStubMcpServerAsync(async ctx =>
        {
            var reqDoc = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
            var method = reqDoc.GetProperty("method").GetString();
            var id = reqDoc.TryGetProperty("id", out var idEl) ? idEl.GetRawText() : "null";
            if (method == "initialize")
            {
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync($$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"protocolVersion":"2025-06-18","capabilities":{}}}""");
                return;
            }

            // FIX 1: an SSE response with a single chunk larger than the per-message cap and NO
            // newline anywhere in the whole body — the pre-fix per-LINE bound only ever fires
            // after StreamReader has already assembled this entire oversized "line" in memory.
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.WriteAsync(oversized);
        });

        var (server, sessionId, connectionId, writer) = await SetUpConsumerSessionAsync(stub.Url, McpServerAuthModes.None, secret: null);
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);
        var request = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{}}""");

        await proxy.DispatchFrameAsync(request, connectionId, sessionId, default);
        var pushed = await writer.ReadNextAsync(PushTimeout);
        var responseText = pushed.Frame.Ciphertext.ToStringUtf8();

        Assert.True(responseText.Length < 1024, "the oversized SSE body must be cut off, not forwarded");
        var responseJson = JsonSerializer.Deserialize<JsonElement>(responseText);
        Assert.True(responseJson.TryGetProperty("error", out _));
    }

    /// <summary>
    /// These next three tests never send a consumer "initialize" first — they exercise the
    /// OWN-INITIALIZE FALLBACK path (Finding 16, B2's "not the normal path" branch) rather than
    /// pass-through. Both paths are real, both need coverage; the pass-through path has its own
    /// dedicated tests above.
    /// </summary>
    [Fact]
    public async Task DispatchFrameAsync_UpstreamError_PushesGenericJsonRpcError_NeverLeaksBody()
    {
        using var stub = await StartStubMcpServerAsync(async ctx =>
        {
            ctx.Response.StatusCode = 500;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("""{"internal":"stack trace with secret-looking-value XYZ"}""");
        });

        var (server, sessionId, connectionId, writer) = await SetUpConsumerSessionAsync(stub.Url, McpServerAuthModes.None, secret: null);
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);
        var request = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{}}""");

        await proxy.DispatchFrameAsync(request, connectionId, sessionId, default);
        var pushed = await writer.ReadNextAsync(PushTimeout);
        var responseText = pushed.Frame.Ciphertext.ToStringUtf8();
        var responseJson = JsonSerializer.Deserialize<JsonElement>(responseText);

        Assert.True(responseJson.TryGetProperty("error", out _));
        Assert.DoesNotContain("secret-looking-value", responseText);
        Assert.DoesNotContain("stack trace", responseText);
    }

    /// <summary>Crux Finding 15 / spec §6: a hostile/buggy remote returning gigabytes must be cut
    /// off with a clean session error, not buffered/forwarded. 17 MB &gt; PayloadLimitPolicy's
    /// 16 MB per-message cap.</summary>
    [Fact]
    public async Task DispatchFrameAsync_OversizedUpstreamResponse_CutOffWithCleanError_NotForwarded()
    {
        var oversized = new string('x', 17 * 1024 * 1024);
        using var stub = await StartStubMcpServerAsync(async ctx =>
        {
            var reqDoc = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
            var method = reqDoc.GetProperty("method").GetString();
            var id = reqDoc.TryGetProperty("id", out var idEl) ? idEl.GetRawText() : "null";
            ctx.Response.ContentType = "application/json";
            if (method == "initialize")
            {
                await ctx.Response.WriteAsync($$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"protocolVersion":"2025-06-18","capabilities":{}}}""");
                return;
            }
            await ctx.Response.WriteAsync($$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"content":[{"type":"text","text":"{{{{oversized}}}}"}]}}""");
        });

        var (server, sessionId, connectionId, writer) = await SetUpConsumerSessionAsync(stub.Url, McpServerAuthModes.None, secret: null);
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);
        var request = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":9,"method":"tools/call","params":{}}""");

        await proxy.DispatchFrameAsync(request, connectionId, sessionId, default);
        var pushed = await writer.ReadNextAsync(PushTimeout);
        var responseText = pushed.Frame.Ciphertext.ToStringUtf8();

        Assert.True(responseText.Length < 1024, "the oversized body must be cut off, not forwarded");
        var responseJson = JsonSerializer.Deserialize<JsonElement>(responseText);
        Assert.True(responseJson.TryGetProperty("error", out _));
    }

    /// <summary>
    /// Fable-gate FIX 2 (T4 unhappy-path hardening, [BLOCKER], "plain undeliverable" branch):
    /// `RunConsumerWorkerAsync` must NOT treat a plain, transient undeliverable push (e.g. the
    /// consumer's agent-stream registration momentarily missing — a NATS reconnect window, or
    /// cross-silo placement) the same as a session-hard-limit close. Before this fix, ANY
    /// `delivered == false` from `PushResponseWithGrainOwnedCapAsync` made the worker `break` —
    /// but it left the consumer's inbox WRITER OPEN and the `ConsumerUpstream` still in
    /// `_consumers`, so `DispatchFrameAsync`'s `TryWrite` for the NEXT frame silently succeeds
    /// into a channel nobody is left draining (the worker already exited its loop) — a silent
    /// black hole, violating `IHttpMcpProxyGrain`'s "always eventually pushes a response"
    /// contract. This test forces exactly that "plain undeliverable" case (NOT the grain-owned
    /// cap — see the sibling test below) by unregistering the consumer's own agent stream before
    /// its first frame is dispatched: `SessionRoutingTable`'s local-fast-path lookup then misses,
    /// falls to the (Null)RelayBackplane, which always reports undeliverable in this single-silo
    /// test host — critically, this does NOT touch the session route at all, unlike a real close.
    /// </summary>
    [Fact]
    public async Task DispatchFrameAsync_TransientUndeliverablePush_DoesNotWedgeSession_SubsequentFrameStillDelivered()
    {
        var firstToolsCallHandled = new TaskCompletionSource();
        using var stub = await StartStubMcpServerAsync(async ctx =>
        {
            var reqDoc = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
            var method = reqDoc.TryGetProperty("method", out var m) ? m.GetString() : null;
            var id = reqDoc.TryGetProperty("id", out var idEl) ? idEl.GetRawText() : "null";

            if (method == "notifications/initialized")
            {
                ctx.Response.StatusCode = 202;
                return;
            }

            ctx.Response.ContentType = "application/json";
            var responseJson = method == "initialize"
                ? $$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"protocolVersion":"2025-06-18","capabilities":{}}}"""
                : $$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"content":[{"type":"text","text":"ok"}]}}""";
            await ctx.Response.WriteAsync(responseJson);

            if (method == "tools/call" && id == "1")
                firstToolsCallHandled.TrySetResult();
        });

        var (server, sessionId, connectionId, writer) = await SetUpConsumerSessionAsync(stub.Url, McpServerAuthModes.None, secret: null);
        var routingTable = fixture.Services.GetRequiredService<Korat.Cloud.Gateways.SessionRoutingTable>();
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);

        // Real consumer handshake first (pass-through path), same as the happy-path tests above.
        var initializeRequest = Encoding.UTF8.GetBytes(
            """{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"korat-space","version":"0"}}}""");
        await proxy.DispatchFrameAsync(initializeRequest, connectionId, sessionId, default);
        await writer.ReadNextAsync(PushTimeout); // drain the initialize response.
        var notifiedFrame = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        await proxy.DispatchFrameAsync(notifiedFrame, connectionId, sessionId, default);

        // Unregister the agent stream BEFORE dispatching the first tools/call — its push is
        // guaranteed to be undeliverable (no local stream, NullRelayBackplane always false),
        // WITHOUT closing the session route (contrast with the grain-owned-cap test below).
        await routingTable.UnregisterAgentStreamAsync(connectionId);

        var firstRequest = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{}}""");
        await proxy.DispatchFrameAsync(firstRequest, connectionId, sessionId, default);

        // Wait until the stub has actually answered frame 1 (so its — undeliverable — push has
        // been attempted) before re-registering; a small buffer covers the residual in-process
        // continuation between "stub wrote its response" and "grain attempted the push" (no
        // further I/O happens in that window, so this is not a real race in practice).
        await firstToolsCallHandled.Task.WaitAsync(PushTimeout);
        await Task.Delay(50);
        await routingTable.RegisterAgentStreamAsync(connectionId, writer, default);

        var secondRequest = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{}}""");
        await proxy.DispatchFrameAsync(secondRequest, connectionId, sessionId, default);

        // Pre-fix: the worker `break`s after frame 1's failed (undeliverable) push, so it never
        // even dequeues frame 2 — this read would time out. Post-fix: a plain transient
        // undeliverable push must not kill the pipeline.
        var pushed = await writer.ReadNextAsync(PushTimeout);
        Assert.Equal(GatewayToNodeMessage.PayloadOneofCase.Frame, pushed.PayloadCase);
        var responseJson2 = JsonSerializer.Deserialize<JsonElement>(pushed.Frame.Ciphertext.ToByteArray());
        Assert.Equal(2, responseJson2.GetProperty("id").GetInt32());
    }

    /// <summary>
    /// Fable-gate FIX 2 (T4 unhappy-path hardening, [BLOCKER], grain-owned-cap branch): unlike the
    /// "plain undeliverable" sibling test above, a GRAIN-OWNED 250 MiB session-hard-limit
    /// violation (Finding 16, M3) really does mean the session is closing —
    /// `CloseForResponsePayloadLimitAsync` already tears down `SessionRoutingTable`'s own route.
    /// But before this fix, `HttpMcpProxyGrain`'s OWN bookkeeping (`_consumers` and the
    /// consumer's inbox `Channel`) was untouched, so a LATER frame for the same
    /// `consumerSessionId` would still silently pile into a channel nobody drains (the worker
    /// already exited). This test drives enough distinct, real (bounded, per-message-legal)
    /// responses to cross the grain-owned cumulative cap, then sends ONE MORE frame and proves
    /// the worker was NOT wedged: the stale `ConsumerUpstream` was removed, so the later frame
    /// starts a genuinely FRESH upstream (observable via a second "initialize" hit — a fresh
    /// `HttpMcpClient` always re-runs its own-initialize fallback) and still gets a real response
    /// pushed back.
    /// </summary>
    [Fact]
    public async Task DispatchFrameAsync_GrainOwnedCapExceeded_RemovesConsumer_LaterFrameStartsFreshUpstream()
    {
        var initializeHits = 0;
        // Just under the 16 MiB per-message cap (so HttpMcpClient's own bounded read never trips)
        // — repeated across enough messages to cross the grain-owned 250 MiB SESSION cap.
        var chunk = new string('y', (int)Korat.Domain.Entities.PayloadLimitPolicy.DefaultPerMessageBytes - 4096);
        using var stub = await StartStubMcpServerAsync(async ctx =>
        {
            var reqDoc = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
            var method = reqDoc.GetProperty("method").GetString();
            var id = reqDoc.TryGetProperty("id", out var idEl) ? idEl.GetRawText() : "null";
            ctx.Response.ContentType = "application/json";
            if (method == "initialize")
            {
                Interlocked.Increment(ref initializeHits);
                await ctx.Response.WriteAsync($$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"protocolVersion":"2025-06-18","capabilities":{}}}""");
                return;
            }
            await ctx.Response.WriteAsync($$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"content":[{"type":"text","text":"{{{{chunk}}}}"}]}}""");
        });

        var (server, sessionId, connectionId, writer) = await SetUpConsumerSessionAsync(stub.Url, McpServerAuthModes.None, secret: null);
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);

        // Drive enough big (but individually per-message-legal) responses to cross the
        // grain-owned 250 MiB session cap. Uses the own-initialize fallback (no explicit
        // consumer handshake needed — mirrors the sibling oversized-response test above).
        GatewayToNodeMessage? capViolationPush = null;
        var messagesSent = 0;
        for (var i = 1; i <= 20 && capViolationPush is null; i++)
        {
            messagesSent = i;
            var req = Encoding.UTF8.GetBytes($$$$"""{"jsonrpc":"2.0","id":{{{{i}}}},"method":"tools/call","params":{}}""");
            await proxy.DispatchFrameAsync(req, connectionId, sessionId, default);
            var pushed = await writer.ReadNextAsync(PushTimeout);
            if (pushed.PayloadCase == GatewayToNodeMessage.PayloadOneofCase.PayloadLimitExceeded)
                capViolationPush = pushed;
        }

        Assert.True(capViolationPush is not null, $"grain-owned session cap was never exceeded after {messagesSent} messages");
        Assert.Equal("session_hard_limit", capViolationPush!.PayloadLimitExceeded.LimitName);

        // CloseForResponsePayloadLimitAsync sends a SECOND message (CloseSession) right after —
        // drain it so it doesn't leak into the next ReadNextAsync call below.
        var closePushed = await writer.ReadNextAsync(PushTimeout);
        Assert.Equal(GatewayToNodeMessage.PayloadOneofCase.CloseSession, closePushed.PayloadCase);

        // FIX 2: a LATER frame for the SAME consumerSessionId must NOT silently pile into a
        // channel nobody drains — it must start a FRESH upstream (own-initialize fallback fires
        // again) and actually get a response pushed back, proving the worker was not left wedged.
        var hitsBeforeLaterFrame = initializeHits;
        var laterRequest = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":999,"method":"tools/call","params":{}}""");
        await proxy.DispatchFrameAsync(laterRequest, connectionId, sessionId, default);
        var laterPushed = await writer.ReadNextAsync(PushTimeout);

        Assert.True(initializeHits > hitsBeforeLaterFrame, "a fresh upstream must re-run its own-initialize fallback");
        Assert.Equal(GatewayToNodeMessage.PayloadOneofCase.Frame, laterPushed.PayloadCase);
        var laterResponseJson = JsonSerializer.Deserialize<JsonElement>(laterPushed.Frame.Ciphertext.ToByteArray());
        Assert.Equal(999, laterResponseJson.GetProperty("id").GetInt32());
    }

    /// <summary>Crux Finding 13: one-way dispatch means a slow consumer's in-flight upstream call
    /// must NOT block a concurrent, different consumer's call to the same grain from completing.</summary>
    [Fact]
    public async Task DispatchFrameAsync_SlowConsumer_DoesNotBlockConcurrentFastConsumer()
    {
        var slowGate = new TaskCompletionSource();
        using var stub = await StartStubMcpServerAsync(async ctx =>
        {
            var reqDoc = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
            var method = reqDoc.GetProperty("method").GetString();
            var id = reqDoc.TryGetProperty("id", out var idEl) ? idEl.GetRawText() : "null";
            var isSlow = reqDoc.TryGetProperty("params", out var p) && p.TryGetProperty("name", out var n) && n.GetString() == "slow";
            if (isSlow && method == "tools/call")
                await slowGate.Task;
            ctx.Response.ContentType = "application/json";
            var responseJson = method == "initialize"
                ? $$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"protocolVersion":"2025-06-18","capabilities":{}}}"""
                : $$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"content":[{"type":"text","text":"{{{{(isSlow ? "slow-ok" : "fast-ok")}}}}"}]}}""";
            await ctx.Response.WriteAsync(responseJson);
        });

        var server = await CreateServerAsync(stub.Url, McpServerAuthModes.None, secret: null);
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);

        // Two DIFFERENT consumer sessions against the SAME grain (same serverId) — per-session
        // upstream (Crux Finding 14) means these run independently, not serialized.
        var (slowSessionId, slowConnId, slowWriter) = await OpenConsumerConnectionAsync(server);
        var (fastSessionId, fastConnId, fastWriter) = await OpenConsumerConnectionAsync(server);

        var slowRequest = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"slow"}}""");
        var fastRequest = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"fast"}}""");

        await proxy.DispatchFrameAsync(slowRequest, slowConnId, slowSessionId, default);
        await proxy.DispatchFrameAsync(fastRequest, fastConnId, fastSessionId, default);

        // The FAST call's push must arrive while the SLOW call is still gated open — proves
        // one-way dispatch does not serialize one consumer behind another.
        var fastPushed = await fastWriter.ReadNextAsync(PushTimeout);
        Assert.Contains("fast-ok", fastPushed.Frame.Ciphertext.ToStringUtf8());

        slowGate.SetResult();
        var slowPushed = await slowWriter.ReadNextAsync(PushTimeout);
        Assert.Contains("slow-ok", slowPushed.Frame.Ciphertext.ToStringUtf8());
    }

    /// <summary>
    /// PATCH must evict the active proxy. Switching to header auth without a secret
    /// makes the reloaded activation reject the request at the configuration check.
    /// A stale destination would also fail the dispatch policy, with a different error.
    /// </summary>
    [Fact]
    public async Task PatchAuthMode_EvictsGrain_NextDispatchUsesReloadedConfig()
    {
        var hits = 0;
        using var stub = await StartStubMcpServerAsync(async ctx =>
        {
            Interlocked.Increment(ref hits);
            var reqDoc = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
            var id = reqDoc.TryGetProperty("id", out var idEl) ? idEl.GetRawText() : "null";
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync($$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"protocolVersion":"2025-06-18","capabilities":{}}}""");
        });

        // Reality-over-plan: the plan's Step 12 flagged (its own inline NOTE) that PATCH runs
        // against the CALLER's own default Space, and this test's server is created via
        // SeedUserAsync (a DIFFERENT user/Space than KoratIntegrationFixture.DevSpaceOwnerUserId)
        // — confirmed here: authenticate as the SEEDED owner so the BOLA check
        // (server.SpaceId == spaceResolver.ResolveDefaultSpaceIdAsync(userId)) actually matches;
        // authenticating as DevSpaceOwnerUserId would 404 (correctly — it doesn't own this server).
        var seeded = await fixture.SeedUserAsync($"http-proxy-patch-{Guid.NewGuid():N}@example.com", "HTTP Proxy Patch Test");
        var space = fixture.ClusterClient.GetGrain<ISpaceGrain>(seeded.SpaceId);
        var server = await space.CreateHttpMcpServerAsync(
            $"http-srv-patch-{Guid.NewGuid():N}", stub.Url, McpServerAuthModes.None, authHeaderName: null, secretHint: null);

        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);
        var (sessionId, connectionId, writer) = await OpenConsumerConnectionAsync(server);

        // First dispatch — activates the grain against AuthMode="none", establishing
        // OnActivateAsync's cache. Reaches the stub normally: a real success response.
        await proxy.DispatchFrameAsync(
            Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"c","version":"1"}}}"""),
            connectionId, sessionId, default);
        var firstPushed = await writer.ReadNextAsync(PushTimeout);
        var firstResponseJson = JsonSerializer.Deserialize<JsonElement>(firstPushed.Frame.Ciphertext.ToByteArray());
        Assert.True(firstResponseJson.TryGetProperty("result", out _));
        Assert.Equal(1, hits);

        // PATCH authMode to "header" (no secret provided) via the real endpoint — Finding 16
        // M2's EvictAsync() must fire here. No RemoteUrl in the body, so SsrfGuard.ValidateUrl
        // is never invoked (its check is gated on `body.RemoteUrl is not null`).
        using var client = await fixture.CreateAuthenticatedClientAsync(seeded.UserId);
        var patchResp = await client.PatchAsJsonAsync($"/api/mcp-servers/{server.Id.Value}",
            new { authMode = McpServerAuthModes.Header, authHeaderName = "X-Test-Auth" });
        Assert.Equal(System.Net.HttpStatusCode.OK, patchResp.StatusCode);

        // Approve the changed definition for the next consumer. Checking only the
        // upstream count would allow a stale worker's authorization denial to pass.
        var repository = fixture.Services.GetRequiredService<Korat.Domain.Persistence.IMetadataRepository>();
        var updated = Assert.IsType<McpServer>(await repository.GetMcpServerAsync(server.Id));
        Assert.Equal(McpServerAuthModes.Header, updated.AuthMode);
        Assert.Equal("X-Test-Auth", updated.AuthHeaderName);
        var (sessionId2, connectionId2, writer2) = await OpenConsumerConnectionAsync(updated);
        await proxy.DispatchFrameAsync(
            Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{}}"""),
            connectionId2, sessionId2, default);
        var pushed = await writer2.ReadNextAsync(PushTimeout);
        var responseJson = JsonSerializer.Deserialize<JsonElement>(pushed.Frame.Ciphertext.ToByteArray());

        Assert.True(responseJson.TryGetProperty("error", out var error));
        Assert.Equal("Server configuration error.", error.GetProperty("message").GetString());
        Assert.Equal(1, hits);
    }

    /// <summary>
    /// Fable holistic review FIX 2 [SHOULD-FIX]: `McpServerGrain.DisableAsync` calls `EvictAsync()`
    /// on this proxy grain, but a LATER frame on the SAME still-open consumer session simply
    /// reactivates it — `OnActivateAsync` reloads `_server` fresh from the repository, landing on
    /// `Status = Disabled`. Before the fix, `BuildResponseAsync` only checked `_server is null`, so
    /// it served the reactivated frame anyway: a real dial to the remote with the owner's
    /// decrypted Bearer secret, AFTER the owner turned the server off. This test proves: (1) the
    /// happy path still works before disable (one real upstream hit, observed auth header), (2) a
    /// frame dispatched on the SAME session after disable gets a clean JSON-RPC error, and (3) the
    /// upstream is NEVER dialed again — no second hit, no second auth-header observation — proving
    /// the secret was never sent post-disable, and (4) enabling the server makes it work again.
    /// </summary>
    [Fact]
    public async Task DispatchFrameAsync_ServerDisabledAfterActivation_StopsServing_NeverDialsUpstreamUntilEnabled()
    {
        // Tracks only the "tools/call" leg — a single dispatched frame via the own-initialize
        // fallback path makes TWO upstream calls (a synthetic "initialize" then the real
        // "tools/call"); counting every method here would conflate that fallback's own -internal-
        // initialize hit with "the server was actually served again post-disable".
        var toolsCallHits = 0;
        string? observedAuthHeaderOnToolsCall = null;
        using var stub = await StartStubMcpServerAsync(async ctx =>
        {
            var reqDoc = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
            var method = reqDoc.TryGetProperty("method", out var m) ? m.GetString() : null;
            var id = reqDoc.TryGetProperty("id", out var idEl) ? idEl.GetRawText() : "null";
            if (method == "tools/call")
            {
                Interlocked.Increment(ref toolsCallHits);
                observedAuthHeaderOnToolsCall = ctx.Request.Headers.Authorization.ToString();
            }
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync($$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"protocolVersion":"2025-06-18","capabilities":{}}}""");
        });

        var (server, sessionId, connectionId, writer) = await SetUpConsumerSessionAsync(stub.Url, McpServerAuthModes.Bearer, "s3cr3t-token");
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);

        // Happy path first — the server IS enabled, own-initialize fallback dials upstream for
        // real, secret included.
        var firstRequest = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{}}""");
        await proxy.DispatchFrameAsync(firstRequest, connectionId, sessionId, default);
        var firstPushed = await writer.ReadNextAsync(PushTimeout);
        var firstResponseJson = JsonSerializer.Deserialize<JsonElement>(firstPushed.Frame.Ciphertext.ToByteArray());
        Assert.True(firstResponseJson.TryGetProperty("result", out _));
        Assert.Equal(1, toolsCallHits);
        Assert.Equal("Bearer s3cr3t-token", observedAuthHeaderOnToolsCall);

        // Owner disables the server — DisableAsync evicts THIS proxy grain activation.
        await fixture.ClusterClient.GetGrain<IMcpServerGrain>(server.Id.Value).DisableAsync(Korat.Domain.Auth.UserId.New());

        // A LATER frame on the SAME still-open session reactivates the proxy grain — must load
        // Status=Disabled and refuse to serve, never dialing upstream with the secret again.
        observedAuthHeaderOnToolsCall = null;
        var secondRequest = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{}}""");
        await proxy.DispatchFrameAsync(secondRequest, connectionId, sessionId, default);
        var secondPushed = await writer.ReadNextAsync(PushTimeout);
        var secondResponseJson = JsonSerializer.Deserialize<JsonElement>(secondPushed.Frame.Ciphertext.ToByteArray());

        Assert.True(secondResponseJson.TryGetProperty("error", out var error));
        Assert.Equal(-32000, error.GetProperty("code").GetInt32());
        Assert.Equal(1, toolsCallHits); // stub's tools/call was NEVER dialed again post-disable.
        Assert.Null(observedAuthHeaderOnToolsCall); // the secret was never sent upstream after disable.

        // Once the server is enabled again, the activation above must not go on with what it loaded.
        await fixture.ClusterClient.GetGrain<IMcpServerGrain>(server.Id.Value).EnableAsync(Korat.Domain.Auth.UserId.New());
        var thirdRequest = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{}}""");
        await proxy.DispatchFrameAsync(thirdRequest, connectionId, sessionId, default);
        var thirdPushed = await writer.ReadNextAsync(PushTimeout);
        var thirdResponseJson = JsonSerializer.Deserialize<JsonElement>(thirdPushed.Frame.Ciphertext.ToByteArray());
        Assert.True(thirdResponseJson.TryGetProperty("result", out _));
        Assert.Equal(2, toolsCallHits);
        Assert.Equal("Bearer s3cr3t-token", observedAuthHeaderOnToolsCall);
    }

    /// <summary>
    /// Fable holistic review FIX 3 [SHOULD-FIX]: `HttpMcpClient` used to stamp the pinned
    /// `2025-06-18` constant on every post-initialize request regardless of what the upstream
    /// actually negotiated. B2's pass-through forwards the CONSUMER's own "initialize" verbatim,
    /// so a consumer that negotiated an OLDER/different revision would still get the pinned
    /// constant sent upstream on every later call — a strict upstream that only agreed to its own
    /// negotiated revision could 400 every one of them. This stub's "initialize" response
    /// advertises "2025-03-26" (not the pinned constant); the very next upstream call (the
    /// "tools/call" triggered by the own-initialize fallback within the SAME dispatched frame) must
    /// carry `MCP-Protocol-Version: 2025-03-26`, not "2025-06-18".
    /// </summary>
    [Fact]
    public async Task DispatchFrameAsync_UpstreamNegotiatesOlderProtocolVersion_SubsequentRequestEchoesNegotiatedVersion_NotPinnedConstant()
    {
        string? observedProtocolVersionOnToolsCall = null;
        using var stub = await StartStubMcpServerAsync(async ctx =>
        {
            var reqDoc = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
            var method = reqDoc.TryGetProperty("method", out var m) ? m.GetString() : null;
            var id = reqDoc.TryGetProperty("id", out var idEl) ? idEl.GetRawText() : "null";

            if (method == "tools/call")
                observedProtocolVersionOnToolsCall = ctx.Request.Headers["MCP-Protocol-Version"].ToString();

            ctx.Response.ContentType = "application/json";
            string responseJson = method switch
            {
                // The upstream negotiates an OLDER revision than this client's own pinned constant.
                "initialize" => $$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"protocolVersion":"2025-03-26","capabilities":{}}}""",
                "tools/call" => $$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"content":[{"type":"text","text":"ok"}]}}""",
                _ => $$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"error":{"code":-32601,"message":"method not found"}}"""
            };
            await ctx.Response.WriteAsync(responseJson);
        });

        var (server, sessionId, connectionId, writer) = await SetUpConsumerSessionAsync(stub.Url, McpServerAuthModes.None, secret: null);
        var proxy = fixture.ClusterClient.GetGrain<IHttpMcpProxyGrain>(server.Id.Value);

        // Own-initialize fallback path (no consumer handshake needed) — a bare "tools/call"
        // triggers HttpMcpClient.InitializeWithOwnRequestAsync first (within THIS one dispatched
        // frame), which observes the upstream's negotiated "2025-03-26" from the initialize
        // response, then the actual "tools/call" upstream call must carry that negotiated value.
        var toolsCallRequest = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{}}""");
        await proxy.DispatchFrameAsync(toolsCallRequest, connectionId, sessionId, default);
        var pushed = await writer.ReadNextAsync(PushTimeout);
        var responseJson2 = JsonSerializer.Deserialize<JsonElement>(pushed.Frame.Ciphertext.ToByteArray());
        Assert.True(responseJson2.TryGetProperty("result", out _));

        Assert.Equal("2025-03-26", observedProtocolVersionOnToolsCall);
    }

    private async Task<Domain.Entities.McpServer> CreateServerAsync(string remoteUrl, string authMode, string? secret)
    {
        var seeded = await fixture.SeedUserAsync($"http-proxy-{Guid.NewGuid():N}@example.com", "HTTP Proxy Test");
        var space = fixture.ClusterClient.GetGrain<ISpaceGrain>(seeded.SpaceId);
        var server = await space.CreateHttpMcpServerAsync(
            $"http-srv-proxy-{Guid.NewGuid():N}", remoteUrl, authMode, authHeaderName: null, secretHint: null);

        if (secret is not null)
        {
            // Reality-over-plan (mirrors WebMcpServerContractTests.CreateKekAwareAuthenticatedClientAsync,
            // Task 3): the shared fixture.Factory has NO envelope KEK configured (fail-closed by
            // design — IEnvelopeCrypto.EncryptAsync throws InvalidOperationException against
            // fixture.Services directly). Use a WithWebHostBuilder factory configured with
            // ThreadGrainTestKek — the SAME KEK the test SILO's own IEnvelopeCrypto uses
            // (SiloConfigurator.Configure, KoratTestHost.cs) — so HttpMcpProxyGrain (which
            // activates in the silo and decrypts this same ciphertext at OnActivateAsync) can
            // actually decrypt what gets written here.
            var kekFactory = fixture.Factory.WithWebHostBuilder(b => b.ConfigureAppConfiguration(c =>
                c.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [$"Korat:Envelope:Keks:{ThreadGrainTestKek.KekId}"] = ThreadGrainTestKek.KekBase64,
                    ["Korat:Envelope:ActiveKekId"] = ThreadGrainTestKek.KekId,
                })));
            using var scope = kekFactory.Services.CreateScope();
            var envelopeCrypto = scope.ServiceProvider.GetRequiredService<Korat.Domain.Persistence.IEnvelopeCrypto>();
            var repository = scope.ServiceProvider.GetRequiredService<Korat.Domain.Persistence.IMetadataRepository>();
            var ciphertext = await envelopeCrypto.EncryptAsync(
                server.SpaceId, Korat.Cloud.Security.Envelope.McpServerSecretCrypto.Aad(server.Id), secret, default);
            await repository.SetMcpServerSecretAsync(server.Id, ciphertext, "…oken", default);
        }
        return server;
    }

    /// <summary>
    /// Commits a synthetic grant and HTTP session, then registers the test stream and route
    /// directly. HttpCloudMcpRoutingIntegrationTests covers the full gRPC admission flow.
    /// </summary>
    private async Task<(SessionId SessionId, ConnectionId ConnectionId, FakeAgentStreamWriter Writer)> OpenConsumerConnectionAsync(Domain.Entities.McpServer server)
    {
        var routingTable = fixture.Services.GetRequiredService<Korat.Cloud.Gateways.SessionRoutingTable>();
        var connectionId = ConnectionId.New();
        var sessionId = SessionId.New();
        var writer = new FakeAgentStreamWriter();

        var node = await fixture.OpenHttpProxySessionAsync(server, sessionId, connectionId);
        await routingTable.RegisterAgentStreamAsync(connectionId, writer, default);
        routingTable.OpenSession(sessionId, node, new NodeId(string.Empty), server.Id, server.SpaceId,
            connectionId, payloadPolicy: null, isHttpCloud: true);

        return (sessionId, connectionId, writer);
    }

    private async Task<(Domain.Entities.McpServer Server, SessionId SessionId, ConnectionId ConnectionId, FakeAgentStreamWriter Writer)> SetUpConsumerSessionAsync(
        string remoteUrl, string authMode, string? secret)
    {
        var server = await CreateServerAsync(remoteUrl, authMode, secret);
        var (sessionId, connectionId, writer) = await OpenConsumerConnectionAsync(server);
        return (server, sessionId, connectionId, writer);
    }

    private static async Task<StubMcpServer> StartStubMcpServerAsync(Func<HttpContext, Task> handler, Func<HttpContext, Task>? getHandler = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Environment.EnvironmentName = "Testing";
        var app = builder.Build();
        app.MapPost("/", handler);
        if (getHandler is not null) app.MapGet("/", getHandler);
        await app.StartAsync();
        var url = app.Urls.First();
        return new StubMcpServer(app, url);
    }

    private sealed class StubMcpServer(WebApplication app, string url) : IDisposable
    {
        public string Url => url;
        public void Dispose() => app.StopAsync().GetAwaiter().GetResult();
    }

    /// <summary>Captures GatewayToNodeMessage writes so a one-way grain push can be awaited/asserted on.</summary>
    private sealed class FakeAgentStreamWriter : IAsyncStreamWriter<GatewayToNodeMessage>
    {
        private readonly Channel<GatewayToNodeMessage> _channel = Channel.CreateUnbounded<GatewayToNodeMessage>();
        public WriteOptions? WriteOptions { get; set; }

        public Task WriteAsync(GatewayToNodeMessage message)
        {
            _channel.Writer.TryWrite(message);
            return Task.CompletedTask;
        }

        // The interface's own version refuses every token that can be cancelled.
        public Task WriteAsync(GatewayToNodeMessage message, CancellationToken cancellationToken) => WriteAsync(message);

        public async Task<GatewayToNodeMessage> ReadNextAsync(TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            return await _channel.Reader.ReadAsync(cts.Token);
        }
    }
}
