using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans.Runtime;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string InstalledHidden = "synthetic_hidden_publish_runbook";

    [Fact]
    public Task InstalledActionsFirstPublicationServesOnlyPermittedChoicesUntilNotification() =>
        WithEmployeeListStatusAsync(async seed =>
        {
            using var log = new ConsentLog();
            foreach (var (host, label) in new[] { (seed.ReaderServices, "reader"), (seed.WriterServices, "writer") })
            {
                var factory = host.GetRequiredService<ILoggerFactory>();
                factory.AddProvider(log);
                factory.CreateLogger("InstalledActions.Test").LogInformation("Installed actions control {Host}", label);
                Assert.True(log.Includes("Installed actions control " + label));
            }
            await WithInstalledConnectionAsync(seed, async source =>
            {
                Assert.True(log.Includes("Installed actions aggregator control"));
                Assert.True(log.Includes("Installed actions worker control"));
                var card = source.Card;
                Assert.NotEqual(seed.Scope.SessionId, card.Scope.SessionId);
                await source.AllowAsync();
                var saved = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
                Assert.NotNull(MemberToolSnapshot.Decode(saved.Snapshot!).GenerationOf(InstalledHidden));

                // Direct selection has no preceding employee list to trust.
                var direct = await source.SelectAsync();
                Assert.Equal(MemberActionClient.Selected, direct.Client);
                var ticket = Assert.IsType<MemberActionTicket>(direct.Ticket);
                Assert.Equal(card.Reads.Key, ticket.Key);
                Assert.Equal(card.Reads.Stamp, ticket.Witness!.Stamp);
                Assert.Equal(await ReaderDigestAsync(card), ticket.Witness.SnapshotDigest);
                var list = await source.ListAsync();
                Assert.Equal(MemberActionClient.Selected, list.Client);
                Assert.True(JsonNode.DeepEquals(SyntheticRunbooks.Load()["tool"],
                    JsonNode.Parse(Assert.Single(list.Tools).GetRawText())));
                var hidden = await source.SelectAsync(InstalledHidden);
                AssertReaderWithheld(hidden);
                Assert.Equal(await source.SelectAsync("synthetic_absent"), hidden);
                var rechecked = await source.RecheckAsync(ticket);
                Assert.Equal(MemberActionClient.Selected, rechecked.Client);
                Assert.Equal(ticket, rechecked.Ticket);

                var live = source.Live;
                Assert.NotNull(live.ReadLocal(card.Reads.Key));
                await source.NotifyAsync();
                Assert.Null(live.ReadLocal(card.Reads.Key));
                AssertReaderWithheld(await source.ListAsync());
                AssertReaderWithheld(await source.SelectAsync());
                AssertReaderWithheld(await source.RecheckAsync(ticket));

                // Capture another outbound discovery after private evidence and
                // an owner decision exist, in addition to the cold handshake.
                await source.RefreshAsync();
                Assert.Equal(MemberActionClient.Selected, (await source.SelectAsync()).Client);
                AssertReaderWithheld(await source.RecheckAsync(ticket));
                var output = JsonSerializer.Serialize(new { list, direct, hidden, rechecked });
                Assert.Equal(new[] { "initialize:1", "notifications/initialized", "GET", "tools/list", "tools/list" },
                    source.Transport.Sent.ToArray());
                Assert.Equal(4, source.Frames.Count);
                Assert.Equal(5, source.Http.Count);
                var key = card.Reads.Key;
                var privateValues = new[] { InstalledHidden, ticket.Witness.SnapshotDigest, key.Handle,
                    key.ReceiverId.ToString(), key.ObserverId.ToString(), key.Revision.ToString(),
                    key.SnapshotId.ToString(), key.StreamId.ToString(), ticket.Witness.Stamp.ExecutionId.ToString(),
                    ticket.Witness.Stamp.ChangeVersion.ToString(), ticket.Witness.Stamp.ActivationVersion.ToString(),
                    ticket.Revision.ToString(), ticket.Selection!.Generation.ToString(),
                    source.Card.Reads.Key.Revision.ToString(), source.Card.Reads.Stamp.ChangeVersion.ToString() };
                foreach (var value in privateValues.Concat(privateValues.Where(v => Guid.TryParse(v, out _))
                    .Select(v => Guid.Parse(v).ToString("N"))))
                {
                    Assert.DoesNotContain(value, output, StringComparison.OrdinalIgnoreCase);
                    Assert.All(source.Frames.Concat(source.Http), sent =>
                        Assert.DoesNotContain(value, sent, StringComparison.OrdinalIgnoreCase));
                    Assert.False(log.Includes(value));
                    Assert.False(log.Includes(value.ToLowerInvariant()));
                    Assert.False(log.Includes(value.ToUpperInvariant()));
                }
            });
        }, reviewSeconds: 3600);

    [Fact]
    public Task InstalledActionsReorderKeepsAcceptedBytesAndChangedDefinitionLosesPermission() =>
        WithInstalledActionsAsync(async source =>
        {
            var original = source.Card;
            var initial = await ReadToolObservationCompletionAsync(original.Db, original.Scope);
            var first = Assert.IsType<MemberActionTicket>((await source.SelectAsync()).Ticket);
            var listing = JsonNode.Parse(InstalledListing())!;
            var tools = listing["tools"]!.AsArray();
            var allowed = new JsonObject();
            foreach (var property in tools[0]!.AsObject().Reverse())
                allowed.Add(property.Key, property.Value!.DeepClone());
            tools.RemoveAt(0);
            tools.Add(allowed);
            source.Listing = _ => listing.ToJsonString();

            await source.NotifyAsync();
            await source.RefreshAsync();
            var kept = await ReadToolObservationCompletionAsync(original.Db, original.Scope);
            Assert.NotEqual(initial.Revision, kept.Revision);
            Assert.Equal(initial.SnapshotId, kept.SnapshotId);
            Assert.Equal(initial.Snapshot, kept.Snapshot);
            var next = Assert.IsType<MemberActionTicket>((await source.SelectAsync()).Ticket);
            Assert.Equal(first.Witness!.SnapshotDigest, next.Witness!.SnapshotDigest);
            Assert.Equal(first.Selection, next.Selection);
            AssertReaderWithheld(await source.RecheckAsync(first));
            Assert.Equal(MemberActionClient.Selected, (await source.RecheckAsync(next)).Client);

            allowed["description"] = "Updated synthetic release instructions.";
            await source.NotifyAsync();
            await source.RefreshAsync();
            var changed = await ReadToolObservationCompletionAsync(original.Db, original.Scope);
            Assert.NotEqual(kept.SnapshotId, changed.SnapshotId);
            Assert.NotEqual(next.Witness.SnapshotDigest, await ReaderDigestAsync(source.Card));
            var empty = await source.ListAsync();
            Assert.Equal(MemberActionClient.Selected, empty.Client);
            Assert.Empty(empty.Tools);
            AssertReaderWithheld(await source.SelectAsync());
            AssertReaderWithheld(await source.RecheckAsync(next));
            await source.AllowAsync();
            var current = Assert.IsType<MemberActionTicket>((await source.SelectAsync()).Ticket);
            Assert.NotEqual(next.Selection!.Generation, current.Selection!.Generation);
            AssertReaderWithheld(await source.RecheckAsync(next));
        });

    [Fact]
    public Task InstalledActionsPartialRefreshCannotAuthorizeTheFirstPage() =>
        WithInstalledActionsAsync(async source =>
        {
            var ticket = Assert.IsType<MemberActionTicket>((await source.SelectAsync()).Ticket);
            var cursors = new ConcurrentQueue<string?>();
            source.Listing = request =>
            {
                var cursor = request["params"]?["cursor"]?.GetValue<string>();
                cursors.Enqueue(cursor);
                if (cursor is not null) return """{"tools":null}""";
                var page = JsonNode.Parse(SyntheticRunbooks.ToolList)!;
                page["nextCursor"] = "synthetic-next";
                return page.ToJsonString();
            };
            // Start an ordinary refresh without an earlier invalidation. A
            // truncated second page alone must retire the prior confirmation.
            await source.RefreshAsync();
            Assert.Equal(new string?[] { null, "synthetic-next" }, cursors.ToArray());
            Assert.Null(source.Live.ReadLocal(source.Card.Reads.Key));
            AssertReaderWithheld(await source.ListAsync());
            AssertReaderWithheld(await source.SelectAsync());
            AssertReaderWithheld(await source.RecheckAsync(ticket));
            Assert.Equal("unavailable", (await ReadToolObservationCompletionAsync(source.Card.Db, source.Card.Scope)).Status);
        });

    private static string InstalledListing()
    {
        var tools = JsonNode.Parse(SyntheticRunbooks.ToolList)!;
        tools["tools"]!.AsArray().Add(new JsonObject
        {
            ["name"] = InstalledHidden, ["inputSchema"] = new JsonObject { ["type"] = "object" }
        });
        return tools.ToJsonString();
    }

    private static Task WithInstalledActionsAsync(Func<InstalledConnection, Task> run) =>
        WithEmployeeListStatusAsync(card => WithInstalledConnectionAsync(card, async source =>
        {
            await source.AllowAsync();
            await run(source);
        }), reviewSeconds: 3600);

    private static async Task WithInstalledConnectionAsync(EmployeeListCard seed, Func<InstalledConnection, Task> run,
        Func<JsonNode, string>? listing = null, bool queuedReads = false,
        Func<NotificationsHttpTransport, NotificationProbe>? shareProxy = null, string replyTarget = "typed",
        ActionTransferNetwork? network = null, string? registeredHandle = null, TimeProvider? notificationClock = null)
    {
        var opening = seed.Opening;
        var factory = seed.WriterServices.GetRequiredService<ILoggerFactory>();
        var aggregatorLog = factory.CreateLogger<SpaceMcpAggregatorGrain>();
        var workerLog = factory.CreateLogger<HttpMcpProxyGrain>();
        aggregatorLog.LogInformation("Installed actions aggregator control");
        workerLog.LogInformation("Installed actions worker control");
        var handle = registeredHandle ?? MintIntentHandle();
        var receiver = await ReserveReceiverAsync(opening, handle, default);
        Assert.True(await receiver.StartAsync(default));
        var id = SessionId.New();
        Assert.True(await opening.BackendAsync(handle, id));
        var repository = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority,
            new MemberHttpCoverage(Enabled: true));
        var session = await ReceiveAsync(Receiver(repository, id), ReceiverRequest(opening, handle, id));
        using var stream = new EndableNotificationStream();
        var http = new ConcurrentQueue<string>();
        InstalledConnection? source = null;
        using var transport = new NotificationsHttpTransport(_ => stream,
            listTools: request => source!.Listing(request),
            beforePostResponse: queuedReads ? (requestId, token) => source!.Queue.BeforeResponseAsync(requestId, token) : null,
            inspect: (request, body) =>
            {
                http.Enqueue($"{request.RequestUri} {request.Headers} {request.Content?.Headers} {body}");
                if (queuedReads && body?["method"]?.GetValue<string>() == "tools/call" &&
                    SyntheticRunbooks.Matches(body["params"]))
                    source!.Queue.Received.Enqueue(body);
            });
        if (shareProxy is not null)
            await InstallAsync(shareProxy(transport));
        else
            await WithNotificationProxyAsync(opening, opening.Authority, transport, notificationClock ?? TimeProvider.System, InstallAsync,
                toolStreams: new MemberToolStreams(opening.ReceiverDatabases),
                scenarioTimeout: TimeSpan.FromSeconds(registeredHandle is null ? 30 : 60),
                logger: workerLog, actionScopes: queuedReads ? seed.ReaderServices.GetRequiredService<IServiceScopeFactory>() : null,
                network: network);

        async Task InstallAsync(NotificationProbe probe)
        {
            var ct = probe.Token;
            await using var table = ObservedRoute(opening, session, probe, queuedReads);
            var (grain, backend) = MemberCatalogTests.ObservedDispatchSource(opening.Pin, opening.Consumer,
                opening.Policy, receiver, id, session.AgentConnectionId, table, seed.Observer,
                async token =>
                {
                    var stamp = await probe.Proxy.ReadMemberToolStampAsync(id.Value, session.AgentConnectionId.Value,
                        opening.Pin.ActivationId, opening.Pin.GrantId, token);
                    if (source?.BeforeStampReturn is { } hold) await hold(token);
                    return stamp;
                }, cold: true, logger: aggregatorLog, hub: seed.WriterServices.GetRequiredService<IHostApplicationLifetime>());
            source = new(seed, receiver, grain, backend, probe, session, stream, transport, http, table);
            if (listing is not null) source.Listing = listing;
            if (queuedReads && replyTarget != "missing")
                source.Queue.ReplyRegistration = await probe.RegisterReplyReceiverAsync(session, receiver, source.Queue,
                    typed: replyTarget != "ordinary");
            // DispatchFrameAsync registers an Orleans lifetime timer. Feed its normal
            // worker queue after backend send authorization and return frames in process.
            ToolObservationForward(backend) = async (_, frame, token) =>
            {
                Assert.Null(frame.Meta);
                var bytes = frame.Ciphertext.ToByteArray();
                source.Frames.Enqueue(Encoding.UTF8.GetString(bytes));
                var request = JsonNode.Parse(bytes)!;
                Assert.NotEqual("tools/call", request["method"]?.GetValue<string>());
                probe.Proxy.EnqueueFrame(bytes, session.AgentConnectionId, id);
                if (request["id"] is not null)
                {
                    var response = await probe.ReadFrame(session);
                    await backend.OnInboundBytesAsync(Encoding.UTF8.GetBytes(response.ToJsonString() + "\n"), 0, token);
                }
                return FrameForwardOutcome.Delivered;
            };

            try
            {
                await backend.InitializeAsync(ct);
                Assert.True(await stream.WaitForReadAsync(ct));
                var witness = await MemberCatalogTests.InstallFirstActionsAsync(grain, backend, ct);
                Assert.Single(transport.Sent, method => method == "tools/list");
                await source.UseWitnessAsync(witness);
                await run(source);
                if (!queuedReads) Assert.DoesNotContain("tools/call", transport.Sent);
                probe.AssertEmpty();
                source.Queue.AssertNoReply();
            }
            finally
            {
                if (source.Queue.ReplyRegistration is { } registration)
                    await registration.CloseAsync();
            }
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Runtime>k__BackingField")]
    private static extern ref IGrainRuntime InstalledProxyRuntime(Orleans.Grain grain);

    private sealed class InstalledConnection(EmployeeListCard seed, MemberReceiverReservation receiver,
        SpaceMcpAggregatorGrain grain, SpaceBackendSession backend, NotificationProbe probe, RelaySession session,
        EndableNotificationStream stream, NotificationsHttpTransport transport, ConcurrentQueue<string> http,
        SessionRoutingTable table)
    {
        internal QueuedReads Queue { get; } = new(probe, session, table, receiver);
        internal NotificationProbe Probe => probe;
        internal RelaySession Session => session;
        internal EmployeeListCard Card { get; private set; } = seed;
        internal MemberReceiverReservation Receiver => receiver;
        internal SpaceMcpAggregatorGrain Grain => grain;
        internal SpaceBackendSession Backend => backend;
        internal CancellationToken Token => probe.Token;
        internal SessionRoutingTable WorkerRoutes => probe.WorkerRoutes;
        internal NotificationsHttpTransport Transport => transport;
        internal ConcurrentQueue<string> Frames { get; } = new();
        internal ConcurrentQueue<string> Http => http;
        internal Func<CancellationToken, Task>? BeforeStampReturn { get; set; }
        internal Func<JsonNode, string> Listing { get; set; } = _ => InstalledListing();
        internal MemberActionAdmission Admission => ReaderAdmission(Card, MemberActionEnrollment.Restricted);
        internal MemberActionLive Live => Grain.BindMemberActionLive(Admission);

        internal async Task UseWitnessAsync(MemberToolWitness witness)
        {
            var key = MemberCatalogTests.InstalledKey(witness);
            Assert.Equal(session.Id.Value, key.SessionId);
            Assert.Equal(session.AgentConnectionId.Value, key.ConnectionId);
            Assert.Equal(receiver.TransferTarget!.ReceiverId, key.ReceiverId);
            Assert.Equal(receiver.TransferTarget.Handle, key.Handle);
            Assert.Equal(witness.Stamp, await backend.ReadWorkerStamp!(Token));
            var row = await ReadToolObservationCompletionAsync(Card.Db, witness.Scope);
            Assert.Equal(key.Revision, row.Revision);
            Assert.Equal(key.SnapshotId, row.SnapshotId);
            var completed = Assert.IsType<DateTimeOffset>(row.LastCompletedAt);
            if (Card.Clock.Now < completed) Card.Clock.Now = completed;
            // Owner review uses the fixture's cluster stand-in, populated only
            // from the confirmed installation. Employee reads use the live adapter.
            Card = Card with { Scope = witness.Scope, Reads = new(key, witness.Stamp), CompletedAt = completed };
            Assert.Equal(await ReaderDigestAsync(Card), witness.SnapshotDigest);
            Assert.Equal(new MemberActionWitness(witness.Stamp, witness.SnapshotDigest!), Live.ReadLocal(key));
        }

        internal async Task AllowAsync()
        {
            var review = await ReviewActionPolicyAsync(Card, Card.WriterServices, ct: Token);
            Assert.Equal(Card.Reads.Key, review.Basis.Witness);
            Assert.Equal(Card.Reads.Stamp.ExecutionId, review.Basis.ExecutionId);
            Assert.Equal(Card.Reads.Stamp.ChangeVersion, review.Basis.ChangeVersion);
            await SaveActionPolicyAsync(Card, Card.WriterServices, new(review.Basis, Guid.NewGuid(),
                MemberActionMode.Restricted, [ObservedRule(review, "get_runbook")]), ct: Token);
        }

        internal Task<MemberActionCatalog> ListAsync() => ReaderListAsync(Card, Live, Admission, ct: Token);
        internal Task<MemberActionCall> SelectAsync(string name = "get_runbook") =>
            ReaderSelectAsync(Card, Live, name, Admission, ct: Token);
        internal Task<MemberActionCall> RecheckAsync(MemberActionTicket? ticket) =>
            ReaderRecheckAsync(Card, Live, "get_runbook", ticket, Admission, ct: Token);

        internal async Task<Func<Task>> HoldNotificationAsync()
        {
            Assert.True(stream.SendChange());
            var notification = await probe.ReadFrame(session);
            Assert.Equal("notifications/tools/list_changed", notification["method"]!.GetValue<string>());
            return async () =>
            {
                await backend.OnInboundBytesAsync(Encoding.UTF8.GetBytes(notification.ToJsonString() + "\n"), 0, Token);
                MemberCatalogTests.AssertInstalledNotification(grain, backend);
                await backend.ToolWatch!.Settled.WaitAsync(Token);
            };
        }

        internal async Task NotifyAsync() => await (await HoldNotificationAsync())();

        internal Task ExpectWorkerClosedAsync(string reason = "upstream_notifications_unavailable") =>
            probe.ExpectClosedAsync(Card.Opening, session, reason);

        internal async Task CloseForIdleAsync()
        {
            var reader = Assert.IsAssignableFrom<Task>(probe.NotificationCompletion(session));
            var execution = Assert.IsType<HttpMcpProxyGrain.ConsumerExecution>(
                probe.Proxy.ObserveExecution(session.Id, session.AgentConnectionId));

            // This direct proxy has its own grain context but no Orleans activation runtime.
            // Closing its only consumer must still reach the normal keep-alive release.
            var delays = 0;
            InstalledProxyRuntime(probe.Proxy) = InvalidationFake<IGrainRuntime>((method, args) =>
            {
                Assert.Equal(nameof(IGrainRuntime.DelayDeactivation), method.Name);
                Assert.IsAssignableFrom<IGrainContext>(args![0]);
                Assert.Equal(TimeSpan.Zero, Assert.IsType<TimeSpan>(args[1]));
                delays++;
                return null;
            });
            await probe.Proxy.CloseConsumerSessionAsync(session.Id).WaitAsync(Token);
            Assert.Equal(1, delays);
            Assert.Null(probe.Proxy.ObserveExecution(session.Id, session.AgentConnectionId));
            await reader.WaitAsync(Token);
            await execution.Stopped.WaitAsync(Token);
            await OrganizationPublicationWebTests.Receiver(Card.Opening, session.Id).CloseAsync(SessionCloseReason.Completed);
            await Grain.OnDeliveryAsync(session.Id.Value, [], 0, "Completed").WaitAsync(Token);
            Assert.False(Backend.IsAlive);
            Assert.True(await Receiver.IsIndexedAsync(Token));
            var (closed, receipt) = await ReadAdmissionReceiverAsync(Card.Opening, session.Id);
            Assert.Equal(SessionStatus.Closed, Assert.IsType<SessionRecord>(closed).Status);
            Assert.Equal(SessionCloseReason.Completed, closed!.CloseReason);
            Assert.True(Assert.IsType<MemberSessionReceipt>(receipt).Sealed);
        }

        internal async Task RefreshAsync()
        {
            if (await MemberCatalogTests.RefreshInstalledAsync(grain, backend, Token) is { } witness)
                await UseWitnessAsync(witness);
        }
    }
}
