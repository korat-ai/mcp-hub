using System.Collections;
using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Korat.Relay.V1;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Orleans;
using Orleans.Runtime;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData("notifications/initialized")]
    [InlineData("GET")]
    [InlineData("reconnect")]
    public Task ServiceHttpNotificationsClosesOnlyTheSessionDeniedAtDispatch(string stage) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var employee = await OpenHttpDispatchSessionAsync(opening);
            var owner = await LegacyReceiverRequestAsync(opening, MintIntentHandle(), SessionId.New(), owner: true);
            await ReceiveAsync(Receiver(opening, owner.Id, enabled: false), owner);
            // Count POSTs, GETs and response handoffs. Lease checks use CheckPublisherAsync separately.
            var (deniedCheck, employeeHttp) = stage switch
            {
                "notifications/initialized" => (3, new[] { "initialize:10" }),
                "GET" => (4, new[] { "initialize:10", "notifications/initialized" }),
                "reconnect" => (6, new[] { "initialize:10", "notifications/initialized", "GET" }),
                _ => throw new ArgumentOutOfRangeException(nameof(stage))
            };
            using var transport = new NotificationsHttpTransport();
            var authority = new NotificationsDispatchFault(opening.Authority, employee.Id, deniedCheck, transport,
                denyWithoutException: stage == "notifications/initialized");
            await WithNotificationProxyAsync(opening, authority, transport, TimeProvider.System, async probe =>
            {
                probe.Initialize(owner, 20);
                Assert.Equal(20, (await probe.ReadFrame(owner))["id"]!.GetValue<int>());
                probe.Initialized(owner);
                probe.ListTools(owner, 21);
                Assert.IsType<JsonArray>((await probe.ReadFrame(owner))["result"]!["tools"]);
                var throughFailure = new[] { "initialize:20", "notifications/initialized", "tools/list" }
                    .Concat(employeeHttp).ToArray();

                probe.Initialize(employee, 10);
                var init = await probe.ReadFrame(employee);
                Assert.Equal(10, init["id"]!.GetValue<int>());
                Assert.True(init["result"]!["capabilities"]!["tools"]!["listChanged"]!.GetValue<bool>());
                probe.Initialized(employee);
                Assert.Equal(throughFailure, await authority.SentBeforeFault.Task.WaitAsync(probe.Token));
                if (stage == "reconnect")
                    Assert.Equal("notifications/tools/list_changed", (await probe.ReadFrame(employee))["method"]!.GetValue<string>());

                await probe.ExpectClosedAsync(opening, employee);
                Assert.Equal(throughFailure, transport.Sent.ToArray());
                Assert.Equal(deniedCheck, authority.Calls);

                probe.ListTools(owner, 22);
                var result = await probe.ReadFrame(owner);
                Assert.Equal(22, result["id"]!.GetValue<int>());
                Assert.Null(result["error"]);
                AssertRunbookToolList(result["result"], qualified: false);
                var (stillActive, _) = await ReadAdmissionReceiverAsync(opening, owner.Id);
                Assert.Equal(SessionStatus.Active, Assert.IsType<SessionRecord>(stillActive).Status);
                probe.AssertEmpty();
                Assert.Equal(throughFailure.Append("tools/list"), transport.Sent.ToArray());
                Assert.Equal(deniedCheck, authority.Calls);
            });
        });

    [Theory]
    [InlineData("during the pause")]
    [InlineData("before the ping")]
    public Task ServiceHttpWithoutAStreamKeepsWorkingUntilAccessIsWithdrawn(string withdrawn) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var employee = await OpenHttpDispatchSessionAsync(opening);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            var gets = 0;
            using var transport = new NotificationsHttpTransport(getResponse: async (_, _) =>
            {
                // After the third failure the hub asks whether requests still work.
                if (++gets == 3 && withdrawn == "before the ping") await opening.Withdraw();
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            await WithNotificationProxyAsync(opening, opening.Authority, transport, clock, async probe =>
            {
                async Task PassAsync(int seconds)
                {
                    var pause = TimeSpan.FromSeconds(seconds);
                    await clock.WaitForTimerAsync(pause, probe.Token);
                    // Nothing is open in a pause, so it takes no place from other sessions.
                    Assert.Equal(32, probe.AvailableNotificationSlots);
                    opening.Clock.Now += pause;
                    clock.Advance(pause);
                }

                probe.Initialize(employee, 10);
                Assert.Equal(10, (await probe.ReadFrame(employee))["id"]!.GetValue<int>());
                probe.Initialized(employee);
                await PassAsync(1);
                await PassAsync(2);
                var sent = new List<string> { "initialize:10", "notifications/initialized", "GET", "GET", "GET" };
                if (withdrawn == "during the pause")
                {
                    await clock.WaitForTimerAsync(TimeSpan.FromSeconds(4), probe.Token);
                    probe.ListTools(employee, 11);
                    var answer = await probe.ReadFrame(employee);
                    Assert.Equal(11, answer["id"]!.GetValue<int>());
                    AssertRunbookToolList(answer["result"], qualified: false);
                    await opening.Withdraw();
                    await PassAsync(4);
                    sent.AddRange(["ping", "tools/list"]);
                }

                await probe.ExpectClosedAsync(opening, employee);
                Assert.Equal(sent, transport.Sent.ToArray());
                probe.AssertEmpty();
            });
        });

    [Theory]
    [InlineData("notifications/initialized")]
    [InlineData("tools/list")]
    [InlineData("ping")]
    public Task ServiceHttpSessionEndedByTheServerSendsNothingMore(string endedOn) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var employee = await OpenHttpDispatchSessionAsync(opening);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            using var transport = new NotificationsHttpTransport(endedOn: endedOn, getResponse: (_, _) =>
                Task.FromResult(new HttpResponseMessage(endedOn == "ping" ? HttpStatusCode.NotFound : HttpStatusCode.MethodNotAllowed)));

            await WithNotificationProxyAsync(opening, opening.Authority, transport, clock, async probe =>
            {
                probe.Initialize(employee, 10);
                Assert.Equal(10, (await probe.ReadFrame(employee))["id"]!.GetValue<int>());
                probe.Initialized(employee);
                if (endedOn == "tools/list")
                {
                    probe.ListTools(employee, 11);
                    Assert.Equal(11, (await probe.ReadFrame(employee))["id"]!.GetValue<int>());
                }
                // Two pauses lead to the third refused GET, and that one to the ping.
                foreach (var pause in endedOn == "ping" ? [1, 2] : Array.Empty<int>())
                {
                    await clock.WaitForTimerAsync(TimeSpan.FromSeconds(pause), probe.Token);
                    opening.Clock.Now += TimeSpan.FromSeconds(pause);
                    clock.Advance(TimeSpan.FromSeconds(pause));
                }

                await probe.ExpectClosedAsync(opening, employee, "upstream_session_ended");
                var sent = transport.Sent.ToArray();
                Assert.Equal(endedOn == "notifications/initialized"
                    ? ["initialize:10", "notifications/initialized"]
                    : ["initialize:10", "notifications/initialized", endedOn], sent.Where(s => s != "GET"));
                // The GET runs beside the queue, so nothing is certain about it during a request.
                if (endedOn != "tools/list") Assert.Equal(endedOn == "ping" ? 3 : 0, sent.Count(s => s == "GET"));

                // A late request is refused by the hub itself.
                probe.ListTools(employee, 12);
                var refusal = await probe.ReadFrame(employee);
                Assert.Equal(12, refusal["id"]!.GetValue<int>());
                Assert.Equal("MCP server is not available.", refusal["error"]!["message"]!.GetValue<string>());
                Assert.Equal(sent, transport.Sent);
                probe.AssertEmpty();
            });
        });

    [Fact]
    public Task ServiceHttpEndedRequestChecksItsReplyIndependentlyOfTheFinishedStream() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            var stream = new IdleNotificationStream();
            var authority = new HeldOutputAuthority(opening.Authority);
            using var transport = new NotificationsHttpTransport(_ => stream, endedOn: "tools/list");
            await WithNotificationProxyAsync(opening, authority, transport, clock, async probe =>
            {
                var ct = probe.Token;
                probe.Initialize(session, 10);
                Assert.Equal(10, (await probe.ReadFrame(session))["id"]!.GetValue<int>());
                probe.Initialized(session);
                await stream.WaitForReadAsync(ct);
                var stopped = Assert.IsAssignableFrom<Task>(probe.NotificationCompletion(session));
                var elapsed = MemberDispatchProtocol.RenewAfter / 2;
                clock.Advance(elapsed);
                authority.Hold = () => transport.Sent.Contains("tools/list");
                try
                {
                    probe.ListTools(session, 11);
                    await authority.Held.Task.WaitAsync(ct);
                    await stopped.WaitAsync(ct);
                    // Past the former stream's deadline, still inside the reply's own window.
                    clock.Advance(MemberDispatchProtocol.Lifetime - elapsed / 2);
                }
                finally { authority.Resume.TrySetResult(); }
                var last = await probe.ReadFrame(session);
                Assert.Equal(11, last["id"]!.GetValue<int>());
                Assert.Equal("The MCP server ended this session.", last["error"]!["message"]!.GetValue<string>());
                await probe.ExpectClosedAsync(opening, session, "upstream_session_ended");
                probe.AssertEmpty();
            });
        });

    [Fact]
    public Task ServiceHttpEndedRequestKeepsItsFinalReplyWhileOpeningNotifications() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var checking = NewStopSignal();
            var releaseCheck = NewStopSignal();
            var releaseReply = NewStopSignal();
            var authority = new AfterHttpDispatchLeaseRead(opening.Authority, async token =>
            {
                checking.TrySetResult();
                await releaseCheck.Task.WaitAsync(token);
            });
            using var transport = new NotificationsHttpTransport(endedOn: "tools/list");
            async Task HoldReplyAsync(ConnectionId connection, GatewayToNodeMessage message, CancellationToken ct)
            {
                if (connection == session.AgentConnectionId && message.Frame is { } frame &&
                    JsonNode.Parse(frame.Ciphertext.ToByteArray())?["id"]?.GetValue<int>() == 11)
                    await releaseReply.Task.WaitAsync(ct);
            }

            await WithNotificationProxyAsync(opening, authority, transport, new IdleNotificationClock(opening.Clock.Now),
                async probe =>
                {
                    var ct = probe.Token;
                    probe.Initialize(session, 10);
                    Assert.Equal(10, (await probe.ReadFrame(session))["id"]!.GetValue<int>());
                    probe.Initialized(session);
                    try
                    {
                        await checking.Task.WaitAsync(ct);
                        var stopped = Assert.IsAssignableFrom<Task>(probe.NotificationCompletion(session));
                        probe.ListTools(session, 11);
                        await stopped.WaitAsync(ct);
                        Assert.Equal(32, probe.AvailableNotificationSlots);
                    }
                    finally
                    {
                        releaseCheck.TrySetResult();
                        releaseReply.TrySetResult();
                    }
                    var last = await probe.ReadFrame(session);
                    Assert.Equal(11, last["id"]!.GetValue<int>());
                    Assert.Equal("The MCP server ended this session.", last["error"]!["message"]!.GetValue<string>());
                    await probe.ExpectClosedAsync(opening, session, "upstream_session_ended");
                    Assert.Equal(["initialize:10", "notifications/initialized", "tools/list"], transport.Sent.ToArray());
                    probe.AssertEmpty();
                }, beforePublish: HoldReplyAsync);
        });

    [Fact]
    public Task ServiceHttpEndedRequestStopsNotificationsBeforeTheLastReplyReturns() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            var listening = NewStopSignal();
            var retried = NewStopSignal();
            var failGet = NewStopSignal();
            var writing = NewStopSignal();
            var release = NewStopSignal();
            using var transport = new NotificationsHttpTransport(endedOn: "tools/list", getResponse: async (_, ct) =>
            {
                if (!listening.TrySetResult()) retried.TrySetResult();
                await failGet.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });
            async Task HoldReplyAsync(ConnectionId connection, GatewayToNodeMessage message, CancellationToken ct)
            {
                if (connection != session.AgentConnectionId || message.Frame is not { } frame ||
                    JsonNode.Parse(frame.Ciphertext.ToByteArray())?["id"]?.GetValue<int>() != 11) return;
                writing.TrySetResult();
                await release.Task.WaitAsync(ct);
            }

            await WithNotificationProxyAsync(opening, opening.Authority, transport, clock, async probe =>
            {
                var ct = probe.Token;
                probe.Initialize(session, 10);
                Assert.Equal(10, (await probe.ReadFrame(session))["id"]!.GetValue<int>());
                probe.Initialized(session);
                await listening.Task.WaitAsync(ct);
                var stopped = Assert.IsAssignableFrom<Task>(probe.NotificationCompletion(session));
                try
                {
                    probe.ListTools(session, 11);
                    await writing.Task.WaitAsync(ct);
                    failGet.TrySetResult();
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var retry = clock.WaitForTimerAsync(TimeSpan.FromSeconds(1), wait.Token);
                    var first = await Task.WhenAny(stopped, retry).WaitAsync(ct);
                    wait.Cancel();
                    if (first == retry)
                    {
                        opening.Clock.Now += TimeSpan.FromSeconds(1);
                        clock.Advance(TimeSpan.FromSeconds(1));
                    }
                    await Task.WhenAny(stopped, retried.Task).WaitAsync(ct);
                    Assert.False(retried.Task.IsCompleted, "Another GET was sent before the last reply returned.");
                    await stopped;
                    Assert.Equal(32, probe.AvailableNotificationSlots);
                }
                finally
                {
                    failGet.TrySetResult();
                    release.TrySetResult();
                }
                var last = await probe.ReadFrame(session);
                Assert.Equal(11, last["id"]!.GetValue<int>());
                Assert.Equal("The MCP server ended this session.", last["error"]!["message"]!.GetValue<string>());
                await probe.ExpectClosedAsync(opening, session, "upstream_session_ended");
                Assert.Equal(["initialize:10", "notifications/initialized", "GET", "tools/list"], transport.Sent.ToArray());
                probe.AssertEmpty();
            }, beforePublish: HoldReplyAsync);
        });

    // The end of the session cancels the notification loop, but the loop's own tokens hear of it a
    // moment later. A GET whose permission returns in that moment must not go out any more.
    [Fact]
    public Task ServiceHttpEndedRequestSendsNoGetWhileItsCancellationStillSpreads() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var authority = new HeldOutputAuthority(opening.Authority);
            using var transport = new NotificationsHttpTransport(endedOn: "tools/list",
                getResponse: (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.MethodNotAllowed)));
            // The stream is reserved by another check. This one is for the GET.
            authority.Hold = () => transport.Sent.Contains("notifications/initialized");
            var writing = NewStopSignal();
            var release = NewStopSignal();
            async Task HoldReplyAsync(ConnectionId connection, GatewayToNodeMessage message, CancellationToken ct)
            {
                if (connection != session.AgentConnectionId || message.Frame is not { } frame ||
                    JsonNode.Parse(frame.Ciphertext.ToByteArray())?["id"]?.GetValue<int>() != 11) return;
                writing.TrySetResult();
                await release.Task.WaitAsync(ct);
            }

            await WithNotificationProxyAsync(opening, authority, transport, new IdleNotificationClock(opening.Clock.Now),
                async probe =>
                {
                    var ct = probe.Token;
                    probe.Initialize(session, 10);
                    Assert.Equal(10, (await probe.ReadFrame(session))["id"]!.GetValue<int>());
                    probe.Initialized(session);
                    var get = await authority.Held.Task.WaitAsync(ct);
                    var stopped = Assert.IsAssignableFrom<Task>(probe.NotificationCompletion(session));
                    var ended = NotificationLifetime(probe, session);
                    using var spread = new ManualResetEventSlim();
                    // The last registration runs first, so this one holds up those of the loop.
                    await using var held = ended.Register(() => spread.Wait(ct));
                    try
                    {
                        probe.ListTools(session, 11);
                        await writing.Task.WaitAsync(ct);
                        Assert.True(ended.IsCancellationRequested);
                        Assert.False(get.IsCancellationRequested);
                        authority.Resume.TrySetResult();
                        await stopped.WaitAsync(ct);
                        Assert.False(get.IsCancellationRequested);
                        Assert.Equal(32, probe.AvailableNotificationSlots);
                    }
                    finally
                    {
                        spread.Set();
                        authority.Resume.TrySetResult();
                        release.TrySetResult();
                    }
                    var last = await probe.ReadFrame(session);
                    Assert.Equal(11, last["id"]!.GetValue<int>());
                    Assert.Equal("The MCP server ended this session.", last["error"]!["message"]!.GetValue<string>());
                    await probe.ExpectClosedAsync(opening, session, "upstream_session_ended");
                    Assert.Equal(["initialize:10", "notifications/initialized", "tools/list"], transport.Sent.ToArray());
                    probe.AssertEmpty();
                }, beforePublish: HoldReplyAsync);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ServiceHttpEndedNotificationClosesTheSessionWithoutAReply(bool draining) =>
        WithEndedRequestAsync(draining, e =>
        {
            e.Probe.Notify(e.Session, "notifications/roots/list_changed");
            return Task.FromResult<Func<Task>>(() =>
                e.Probe.ExpectClosedAsync(e.Opening, e.Session, "upstream_session_ended"));
        }, endedOn: "notifications/roots/list_changed");

    // The server sent a change before it ended the session, and its permission is still being read.
    // Nothing but the reply gets through after the end. The change is dropped, in time or not, also
    // when a renewal that was due after the end meets it. It takes nothing from the reply.
    [Theory]
    [InlineData("in time")]
    [InlineData("renewal due")]
    [InlineData("stream deadline")]
    [InlineData("own deadline")]
    [InlineData("withdrawn")]
    public Task ServiceHttpEndedRequestDropsALateNotificationAndKeepsItsReply(string late) =>
        WithEndedRequestAsync(draining: false, async e =>
        {
            var elapsed = MemberDispatchProtocol.RenewAfter / 2;
            e.Clock.Advance(elapsed);
            e.Authority.Hold = () => true;
            Assert.True(e.Stream.SendChange());
            await e.Authority.Held.Task.WaitAsync(e.Probe.Token);
            var ended = NewStopSignal();
            using var spread = new ManualResetEventSlim();
            // The last registration runs first, so this one holds up those of the stream.
            await using var registration = NotificationLifetime(e.Probe, e.Session).Register(() =>
            {
                ended.TrySetResult();
                spread.Wait(e.Probe.Token);
            });
            try
            {
                e.Probe.ListTools(e.Session, 11);
                await ended.Task.WaitAsync(e.Probe.Token);
                if (late == "withdrawn") await e.Opening.Withdraw();
                if (late == "renewal due")
                {
                    var worker = HttpWorker(e.Probe, e.Session);
                    var window = NotificationDeadline(worker);
                    e.Clock.Advance(MemberDispatchProtocol.RenewAfter - elapsed);
                    await AssertNoLateRenewalAsync(worker, window, e.Probe.Token);
                    e.Clock.Advance(MemberDispatchProtocol.RenewAfter + elapsed / 2, fireTimers: false);
                }
                else if (late is "stream deadline" or "own deadline")
                    e.Clock.Advance(MemberDispatchProtocol.Lifetime - (late == "stream deadline" ? elapsed / 2 : TimeSpan.Zero));
                e.Authority.Resume.TrySetResult();
                await e.Authority.Returned.Task.WaitAsync(e.Probe.Token);
            }
            finally { spread.Set(); }
            return () => late == "withdrawn"
                ? e.Probe.ExpectClosedAsync(e.Opening, e.Session)
                : e.ExpectLastReplyAsync();
        });

    [Fact]
    public Task ServiceHttpEndedRequestDiscardsAnInFlightRenewal()
    {
        var reads = 0;
        var checking = NewStopSignal();
        var resume = NewStopSignal();
        var returned = NewStopSignal();
        return WithEndedRequestAsync(false, async e =>
        {
            var ct = e.Probe.Token;
            var worker = HttpWorker(e.Probe, e.Session);
            var original = NotificationDeadline(worker);
            var gate = PushTurn(e.Probe, e.Session);
            await gate.WaitAsync(ct);
            using var spread = new ManualResetEventSlim();
            var ended = NewStopSignal();
            await using var held = NotificationLifetime(e.Probe, e.Session).Register(() =>
            {
                ended.TrySetResult();
                spread.Wait(ct);
            });
            try
            {
                e.Clock.Advance(MemberDispatchProtocol.RenewAfter);
                await checking.Task.WaitAsync(ct);
                e.Probe.ListTools(e.Session, 11);
                await ended.Task.WaitAsync(ct);
                resume.TrySetResult();
                await returned.Task.WaitAsync(ct);
                await AssertNoLateRenewalAsync(worker, original, ct);
                Assert.Equal(2, Volatile.Read(ref reads));
            }
            finally
            {
                resume.TrySetResult();
                spread.Set();
                gate.Release();
            }
            return e.ExpectLastReplyAsync;
        }, afterLease: async token =>
        {
            if (Interlocked.Increment(ref reads) != 2) return;
            checking.TrySetResult();
            await resume.Task.WaitAsync(token);
            returned.TrySetResult();
        });
    }

    private static async Task AssertNoLateRenewalAsync(object worker, object? original, CancellationToken ct)
    {
        Assert.NotNull(original);
        // The reader is still held. Give a late positive read a chance to install a new window.
        for (var wait = 0; wait < 50 && ReferenceEquals(original, NotificationDeadline(worker)); wait++)
            await Task.Delay(10, ct);
        Assert.Same(original, NotificationDeadline(worker));
    }

    private sealed record EndedRequest(ApprovedOpening Opening, RelaySession Session, IdleNotificationClock Clock,
        IdleNotificationStream Stream, HeldOutputAuthority Authority, NotificationProbe Probe)
    {
        public async Task ExpectLastReplyAsync()
        {
            var last = await Probe.ReadFrame(Session);
            Assert.Equal(11, last["id"]?.GetValue<int>());
            Assert.Equal("The MCP server ended this session.", last["error"]!["message"]!.GetValue<string>());
            await Probe.ExpectClosedAsync(Opening, Session, "upstream_session_ended");
        }
    }

    /// <summary>
    /// Ends the session of an employee with an open stream. The scenario sends the last message and
    /// returns what to check once the stream is being stopped, and still drains if asked to.
    /// </summary>
    private static Task WithEndedRequestAsync(bool draining, Func<EndedRequest, Task<Func<Task>>> run,
        string endedOn = "tools/list", Func<CancellationToken, Task>? afterLease = null) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            var drained = NewStopSignal();
            if (!draining) drained.SetResult();
            using var stream = new IdleNotificationStream(drained.Task);
            var authority = new HeldOutputAuthority(afterLease is null ? opening.Authority :
                new AfterHttpDispatchLeaseRead(opening.Authority, afterLease));
            using var transport = new NotificationsHttpTransport(_ => stream, endedOn: endedOn);
            await WithNotificationProxyAsync(opening, authority, transport, clock, async probe =>
            {
                await InitializeHttpStopSessionAsync(probe, session, 10);
                Assert.True(await stream.WaitForReadAsync(probe.Token));
                var stopped = Assert.IsAssignableFrom<Task>(probe.NotificationCompletion(session));
                var execution = probe.Proxy.ObserveExecution(session.Id, session.AgentConnectionId);
                Assert.NotNull(execution);
                try
                {
                    var check = await run(new(opening, session, clock, stream, authority, probe));
                    // Stopped while it reads, or while it still hands on a change.
                    await Task.WhenAny(stream.Cancelled.Task, stream.Released.Task).WaitAsync(probe.Token);
                    if (!draining) await stopped.WaitAsync(probe.Token);
                    await check();
                    Assert.Equal(!draining, stopped.IsCompleted);
                    Assert.Equal(draining ? 31 : 32, probe.AvailableNotificationSlots);
                }
                finally
                {
                    authority.Resume.TrySetResult();
                    drained.TrySetResult();
                }
                await stopped.WaitAsync(probe.Token);
                await execution.Stopped.WaitAsync(probe.Token);
                Assert.Equal(32, probe.AvailableNotificationSlots);
                Assert.Equal(["initialize:10", "notifications/initialized", "GET", endedOn], transport.Sent.ToArray());
                probe.AssertEmpty();
            });
        });

    private static CancellationToken NotificationLifetime(NotificationProbe probe, RelaySession session)
    {
        var worker = HttpWorker(probe, session);
        return Assert.IsType<CancellationTokenSource>(
            worker.GetType().GetProperty("NotificationLifetime")!.GetValue(worker)).Token;
    }

    private static object? NotificationDeadline(object worker) =>
        worker.GetType().GetField("Window")!.GetValue(worker);

    private static object HttpWorker(NotificationProbe probe, RelaySession session)
    {
        var field = typeof(HttpMcpProxyGrain).GetField("_consumers", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return Assert.IsAssignableFrom<IDictionary>(field.GetValue(probe.Proxy))[session.Id.Value]!;
    }

    [Fact]
    public Task ServiceHttpReconnectInvalidatesThePreviousToolList() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenCoveredHttpSessionAsync(opening);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            using var first = new EndableNotificationStream();
            using var restored = new EndableNotificationStream();
            var gets = 0;
            using var transport = new NotificationsHttpTransport(getResponse: (_, _) =>
            {
                if (++gets is 2 or 3)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                var content = new StreamContent(gets == 1 ? first : restored);
                content.Headers.ContentType = new("text/event-stream");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            });
            await WithNotificationProxyAsync(opening, opening.Authority, transport, clock, async probe =>
            {
                var ct = probe.Token;
                async Task<MemberToolWorkerStamp> StampAsync() =>
                    Assert.IsType<MemberToolWorkerStamp>(await probe.Proxy.ReadMemberToolStampAsync(
                        session.Id.Value, session.AgentConnectionId.Value, opening.Pin.ActivationId, opening.Pin.GrantId, ct));
                probe.Initialize(session, 10);
                Assert.Equal(10, (await probe.ReadFrame(session))["id"]!.GetValue<int>());
                probe.Initialized(session);
                Assert.True(await first.WaitForReadAsync(ct));
                var before = await StampAsync();
                Assert.True(first.End());
                foreach (var seconds in new[] { 1, 2, 4 })
                {
                    var pause = TimeSpan.FromSeconds(seconds);
                    await clock.WaitForTimerAsync(pause, ct);
                    opening.Clock.Now += pause;
                    clock.Advance(pause);
                }
                Assert.True(await restored.WaitForReadAsync(ct));
                Assert.Equal("notifications/tools/list_changed",
                    (await probe.ReadFrame(session))["method"]!.GetValue<string>());
                var after = await StampAsync();
                Assert.Equal(before.ExecutionId, after.ExecutionId);
                Assert.NotEqual(before.StreamId, after.StreamId);
                Assert.NotEqual(before.ChangeVersion, after.ChangeVersion);
                Assert.Equal(4, gets);
                Assert.Single(transport.Sent, m => m == "ping");
                probe.AssertEmpty();
            }, toolStreams: new MemberToolStreams(opening.ReceiverDatabases));
        });

    [Fact]
    public Task ServiceHttpEndedActionRefusesOnceAndClosesItsOriginalSession() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var offer = QueuedOffer(await QueuedTicketAsync(source), 398);
            source.Transport.EndOnToolCall = true;
            await queue.SendAsync(offer);
            await source.ExpectWorkerClosedAsync("upstream_session_ended");
            await queue.ReplyAsync(398, allowed: false);
            await AssertStartedAsync(source, offer);
            Assert.Single(queue.OfferedReplies);
            queue.AssertReceived(source, 398);
        });

    private static async Task WithNotificationProxyAsync(ApprovedOpening opening, IMemberSessionAuthority authority,
        IOutboundHttpClientFactory transport, TimeProvider clock, Func<NotificationProbe, Task> run,
        Func<ConnectionId, GatewayToNodeMessage, CancellationToken, Task>? beforePublish = null,
        ConnectionId? localConnection = null, TimeSpan? scenarioTimeout = null,
        MemberToolStreams? toolStreams = null, Func<GatewayToNodeMessage, bool>? dropPublish = null,
        ILogger<HttpMcpProxyGrain>? logger = null, IServiceScopeFactory? actionScopes = null,
        ActionTransferNetwork? network = null, Func<SessionId, ISessionGrain>? sessionFactory = null)
    {
        var repository = new EfMetadataRepository(opening.ReceiverDatabases, authority);
        var captured = Channel.CreateUnbounded<(ConnectionId Connection, GatewayToNodeMessage Message)>();
        async Task<bool> PublishAsync(ConnectionId connection, GatewayToNodeMessage message, CancellationToken ct)
        {
            if (beforePublish is not null) await beforePublish(connection, message, ct);
            if (dropPublish?.Invoke(message) == true) return false;
            return captured.Writer.TryWrite((connection, message));
        }
        var backplane = InvalidationFake<IRelayBackplane>((method, args) =>
        {
            if (method.Name == nameof(IRelayBackplane.SubscribeConnectionAsync))
                return new NullRelayBackplane().SubscribeConnectionAsync((ConnectionId)args![0]!,
                    (Func<GatewayToNodeMessage, CancellationToken, Task>)args![1]!, (CancellationToken)args[2]!);
            if (method.Name != nameof(IRelayBackplane.PublishToConnectionAsync))
                throw new NotSupportedException(method.Name);
            var connection = (ConnectionId)args![0]!;
            if (localConnection == connection)
                throw new InvalidOperationException("Expected the registered local writer.");
            return PublishAsync(connection, (GatewayToNodeMessage)args[1]!, (CancellationToken)args[2]!);
        });

        ISessionGrain Session(string key) => sessionFactory?.Invoke(new SessionId(key)) ?? Receiver(opening, new SessionId(key));
        var grainFactory = InvalidationFake<IGrainFactory>((method, args) =>
            method.Name == nameof(IGrainFactory.GetGrain) && args?[0] is string key
                ? Session(key)
                : throw new NotSupportedException(method.Name));
        var inspector = new McpToolCallInspector(new NotificationsNoopSink(), NullLogger<McpToolCallInspector>.Instance);
        await using var routes = new SessionRoutingTable(network?.Publisher ?? backplane, null!, inspector,
            Session, _ => throw new NotSupportedException(), NullLogger<SessionRoutingTable>.Instance, network?.SourceStore);
        if (network is not null) network.Sender = routes;
        var proxy = new HttpMcpProxyGrain(repository, null!, transport, routes, grainFactory,
            logger ?? NullLogger<HttpMcpProxyGrain>.Instance, toolStreams, actionScopes) { NotificationClock = clock };
        SetReceiverContext(proxy, InvalidationFake<IGrainContext>((method, _) => method.Name == "get_GrainId"
            ? GrainId.Create("http-proxy", opening.Target.Server.Id.Value)
            : throw new NotSupportedException(method.Name)));
        using var timeout = new CancellationTokenSource(scenarioTimeout ?? TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        if (localConnection is { } id)
            await routes.RegisterAgentStreamAsync(id, new NotificationWriter((message, token) =>
                PublishAsync(id, message, token)), ct);
        await proxy.OnActivateAsync(ct);

        try { await run(new NotificationProbe(proxy, routes, captured.Reader, PublishAsync, ct, network)); }
        finally { await proxy.OnDeactivateAsync(default, CancellationToken.None); }
    }

    private sealed class NotificationWriter(Func<GatewayToNodeMessage, CancellationToken, Task> write)
        : Grpc.Core.IAsyncStreamWriter<GatewayToNodeMessage>
    {
        public Grpc.Core.WriteOptions? WriteOptions { get; set; }
        public Task WriteAsync(GatewayToNodeMessage message) => write(message, CancellationToken.None);
        public Task WriteAsync(GatewayToNodeMessage message, CancellationToken ct) => write(message, ct);
    }

    private sealed class SyntheticActionReplyWriter(
        Func<GatewayToNodeMessage, CancellationToken, Task> write, QueuedReads queue)
        : Grpc.Core.IAsyncStreamWriter<GatewayToNodeMessage>, IMemberActionReplyWriter
    {
        public Grpc.Core.WriteOptions? WriteOptions { get; set; }
        public Task WriteAsync(GatewayToNodeMessage message) => write(message, CancellationToken.None);
        public Task WriteAsync(GatewayToNodeMessage message, CancellationToken ct) => write(message, ct);
        public Task<bool> WriteReplyAsync(MemberActionReply reply) => queue.RecordReplyAsync(reply);
    }

    private sealed class NotificationProbe(HttpMcpProxyGrain proxy, SessionRoutingTable routes,
        ChannelReader<(ConnectionId Connection, GatewayToNodeMessage Message)> captured,
        Func<ConnectionId, GatewayToNodeMessage, CancellationToken, Task<bool>> publish, CancellationToken ct,
        ActionTransferNetwork? network = null)
    {
        public HttpMcpProxyGrain Proxy => proxy;
        internal SessionRoutingTable WorkerRoutes => routes;
        internal QueuedCallBoundary Restricted { get; } = new(proxy);
        public CancellationToken Token => ct;

        internal void SetOutputBudget(RelaySession session, long bytes) =>
            routes.OpenSession(session.Id, session.ClientNodeId, session.PublisherNodeId, session.McpServerId,
                session.SpaceId, session.AgentConnectionId, new() { SessionHardLimitBytes = bytes }, isHttpCloud: true);

        internal async Task ExpectOutputLimitAsync(RelaySession session, long bytes)
        {
            var (connection, message) = await captured.ReadAsync(ct);
            Assert.Equal(session.AgentConnectionId, connection);
            Assert.Equal(session.Id.Value, message.PayloadLimitExceeded.SessionId);
            Assert.Equal("session_hard_limit", message.PayloadLimitExceeded.LimitName);
            Assert.Equal((ulong)bytes, message.PayloadLimitExceeded.LimitBytes);
            var (closed, signal) = await captured.ReadAsync(ct);
            Assert.Equal(connection, closed);
            Assert.Equal(session.Id.Value, signal.CloseSession.SessionId);
            Assert.Equal("session_hard_limit", signal.CloseSession.Reason);
            AssertEmpty();
        }

        internal async Task<SessionRoutingTable.AgentStreamRegistration> RegisterReplyReceiverAsync(
            RelaySession session, MemberReceiverReservation receiver, QueuedReads queue, bool typed = true)
        {
            var originalAdmission = receiver.AdmitFrameAsync;
            Task WriteOrdinaryAsync(GatewayToNodeMessage message, CancellationToken token) =>
                publish(session.AgentConnectionId, message, token);
            Grpc.Core.IAsyncStreamWriter<GatewayToNodeMessage> writer = typed
                ? new SyntheticActionReplyWriter(WriteOrdinaryAsync, queue)
                : new NotificationWriter(WriteOrdinaryAsync);
            var registration = (network?.Recipient ?? routes).BeginMemberStreamRegistration(session.AgentConnectionId, writer,
                ct, receiver with
                {
                    AdmitFrameAsync = async (id, token) =>
                    {
                        if (queue.BeforeReplyAdmission is { } before) await before(token);
                        return await originalAdmission(id, token);
                    }
                });
            await registration.Registered.WaitAsync(ct);
            Assert.True(registration.TryBindBackend(session.Id.Value));
            if (network is not null) await network.ListenAsync(receiver.TransferTarget!.ReceiverId, ct);
            return registration;
        }

        public void AssertEmpty() => Assert.False(captured.TryRead(out _));
        public Task? NotificationCompletion(RelaySession session) => proxy.NotificationCompletion(session.Id);
        public int AvailableNotificationSlots => proxy.AvailableNotificationSlots;

        private void Enqueue(RelaySession session, string json) =>
            proxy.EnqueueFrame(Encoding.UTF8.GetBytes(json), session.AgentConnectionId, session.Id);

        public void Initialize(RelaySession session, int id) => Enqueue(session, $$"""
            {"jsonrpc":"2.0","id":{{id}},"method":"initialize","params":{
                "protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"synthetic","version":"1"}
            }
            }
            """);

        public void Initialized(RelaySession session) =>
            Enqueue(session, """{"jsonrpc":"2.0","method":"notifications/initialized"}""");

        public void ListTools(RelaySession session, int id) =>
            Enqueue(session, $$"""{"jsonrpc":"2.0","id":{{id}},"method":"tools/list"}""");

        public void Notify(RelaySession session, string method) =>
            Enqueue(session, $$"""{"jsonrpc":"2.0","method":"{{method}}"}""");

        public void ReadRunbook(RelaySession session, int id) =>
            Enqueue(session, RunbookCall(id, qualified: false));

        public Task<JsonNode> ReadFrame(RelaySession session) => ReadFrame(session.Id, session.AgentConnectionId);

        public async Task<JsonNode> ReadFrame(SessionId id, ConnectionId expected)
        {
            var (connection, message) = await captured.ReadAsync(ct);
            Assert.Equal(expected, connection);
            var frame = Assert.IsType<RelayFrame>(message.Frame);
            Assert.Equal(id.Value, frame.SessionId);
            return JsonNode.Parse(frame.Ciphertext.ToByteArray())!;
        }

        public async Task ExpectClosedAsync(ApprovedOpening opening, RelaySession employee,
            string reason = "upstream_notifications_unavailable", bool expectMemberReceipt = true)
        {
            var (closedConnection, message) = await captured.ReadAsync(ct);
            Assert.Equal(employee.AgentConnectionId, closedConnection);
            var close = Assert.IsType<Korat.Relay.V1.CloseSession>(message.CloseSession);
            Assert.Equal(employee.Id.Value, close.SessionId);
            Assert.Equal(reason, close.Reason);
            var (closed, receipt) = await ReadAdmissionReceiverAsync(opening, employee.Id);
            Assert.Equal(SessionStatus.Closed, Assert.IsType<SessionRecord>(closed).Status);
            Assert.Equal(SessionCloseReason.ServerUnavailable, closed!.CloseReason);
            if (expectMemberReceipt) Assert.True(Assert.IsType<MemberSessionReceipt>(receipt).Sealed);
            else Assert.Null(receipt);
        }
    }

    private sealed class NotificationsDispatchFault(IMemberSessionAuthority inner, SessionId denied, int deniedCheck,
        NotificationsHttpTransport transport, bool denyWithoutException) : IMemberSessionAuthority
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public TaskCompletionSource<string[]> SentBeforeFault { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Func<bool>?> CheckPublisherAsync(KoratDbContext db, RelaySession session, CancellationToken ct) =>
            inner.CheckPublisherAsync(db, session, ct);

        public Task<Func<bool>?> CheckAsync(KoratDbContext db, RelaySession session, bool opening, CancellationToken ct)
        {
            if (session.Id != denied || opening || Interlocked.Increment(ref _calls) < deniedCheck)
                return inner.CheckAsync(db, session, opening, ct);

            SentBeforeFault.TrySetResult(transport.Sent.ToArray());
            if (denyWithoutException) return Task.FromResult<Func<bool>?>(null);
            return Task.FromException<Func<bool>?>(new NpgsqlException("Synthetic notification authority read failure."));
        }
    }

    private sealed class NotificationsHttpTransport(Func<string, Stream>? openStream = null,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? getResponse = null,
        Func<int?, CancellationToken, Task>? beforePostResponse = null, Action<int>? clientDisposed = null,
        Func<CancellationToken, Task>? beforeGet = null, Func<JsonNode, string>? listTools = null,
        Action<HttpRequestMessage, JsonNode?>? inspect = null, string? endedOn = null, bool changeInPing = false,
        Func<CancellationToken, Task<HttpResponseMessage?>>? pingResponse = null)
        : HttpMessageHandler, IOutboundHttpClientFactory
    {
        private int _attempts;
        public int Attempts => Volatile.Read(ref _attempts);
        public ConcurrentQueue<string> Sent { get; } = new();
        public bool ChangeOnCall { get; set; }
        public int? OverrideCallResponseId { get; set; }
        public bool EndOnToolCall { get; set; }
        public string? OverrideCallResult { get; set; }
        public Func<int?, JsonNode>? OverrideCallError { get; set; }
        private int _createdClients;
        public HttpClient CreateClient(string purposeLabel) => clientDisposed is null
            ? new HttpClient(this, disposeHandler: false)
            : new TrackedNotificationHttpClient(this, Interlocked.Increment(ref _createdClients), clientDisposed);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _attempts);
            if (request.Method == HttpMethod.Get)
            {
                inspect?.Invoke(request, null);
                Sent.Enqueue("GET");
                if (beforeGet is not null) await beforeGet(ct);
                if (getResponse is not null) return await getResponse(request, ct);
                if (openStream is not null)
                {
                    var stream = openStream(request.Headers.GetValues("Mcp-Session-Id").Single());
                    var content = new StreamContent(stream);
                    content.Headers.ContentType = new("text/event-stream");
                    return new(HttpStatusCode.OK) { Content = content };
                }
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/tools/list_changed\"}\n\n",
                        Encoding.UTF8, "text/event-stream")
                };
            }

            Assert.Equal(HttpMethod.Post, request.Method);
            var body = JsonNode.Parse(await request.Content!.ReadAsByteArrayAsync(ct))!;
            inspect?.Invoke(request, body);
            var method = body["method"]!.GetValue<string>();
            // The hub's own ping has a text id, so that it cannot meet one of the app's.
            var id = method == "ping" ? null : body["id"]?.GetValue<int>();
            Sent.Enqueue(method == "initialize" ? $"initialize:{id}" : method);
            if ((getResponse is not null || endedOn is not null) && method != "initialize")
                Assert.Equal("upstream-10", request.Headers.GetValues("Mcp-Session-Id").Single());
            if (beforePostResponse is not null) await beforePostResponse(id, ct);
            if (method == "ping" && pingResponse is not null && await pingResponse(ct) is { } pong) return pong;
            if (method == endedOn || (EndOnToolCall && method == "tools/call"))
                return new(HttpStatusCode.NotFound);
            if (method == "notifications/initialized") return new(HttpStatusCode.Accepted);
            var result = method switch
            {
                "initialize" when id == 10 || openStream is not null => """{"protocolVersion":"2025-06-18","capabilities":{"tools":{"listChanged":true}}}""",
                "initialize" => """{"protocolVersion":"2025-06-18","capabilities":{}}""",
                "ping" => "{}",
                "tools/list" => listTools?.Invoke(body) ?? SyntheticRunbooks.ToolList,
                "tools/call" when SyntheticRunbooks.Matches(body["params"]) => OverrideCallResult ?? RunbookResult,
                _ => throw new NotSupportedException(method)
            };

            if ((ChangeOnCall && method == "tools/call") || (changeInPing && method == "ping"))
            {
                var eventResponseId = method == "ping" ? body["id"]!.ToJsonString() : id.ToString();
                var sse = "data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/tools/list_changed\"}\n\n" +
                    "data: " + $$"""{"jsonrpc":"2.0","id":{{eventResponseId}},"result":{{result}}}""" + "\n\n";
                return new(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
            }
            if (method == "tools/call" && OverrideCallResponseId is { } replacement) id = replacement;
            if (method == "tools/call" && OverrideCallError is { } error)
            {
                var json = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = error(id) };
                return new(HttpStatusCode.OK) { Content = new StringContent(json.ToJsonString()) };
            }
            var responseId = method == "ping" ? body["id"]!.ToJsonString() : id.ToString();
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"jsonrpc":"2.0","id":{{responseId}},"result":{{result}}}""")
            };
            if (method == "initialize" && (openStream is not null || getResponse is not null || endedOn is not null))
                response.Headers.Add("Mcp-Session-Id", $"upstream-{id}");
            return response;
        }
    }

    private sealed class TrackedNotificationHttpClient(HttpMessageHandler handler, int client, Action<int> disposed)
        : HttpClient(handler, disposeHandler: false)
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) disposed(client);
        }
    }

    private sealed class NotificationsNoopSink : IMcpToolCallSink
    {
        public void Record(in ToolCallEvent toolCall) { }
    }
}
