using System.Collections.Concurrent;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Cloud.Web.Mcp.Space;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static Task WithActionHttpEntryAsync(bool telemetry, Func<ActionHttpEntry, Task> run,
        bool enabled = true, IInterceptor? readerObserver = null, Action<WebApplication>? beforeReaderEntry = null,
        string? brokerUrl = null, bool datedAccess = false)
    {
        var routes = new RegisteredRunbookRoutes();
        var output = new ActionHttpOutputProbe();
        return WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            clock.AdvanceWithSystem = true;
            await using var writer = await start(true);
            await using var reader = await start(true, routes.Cluster, readerObserver, app =>
            {
                output.Attach(app);
                beforeReaderEntry?.Invoke(app);
            });
            Assert.Equal(telemetry, reader.Services.GetRequiredService<SpaceMcpTelemetry>().Enabled);
            Assert.Equal(enabled, reader.Services.GetRequiredService<SpaceMcpOptions>().MemberActionResponses);
            await using var db = Database(writer);
            var before = await db.AuthSessions.Select(s => s.Id).ToListAsync();
            using var owner = await SignInAsync(writer, "owner");
            var session = Assert.Single((await db.AuthSessions.Select(s => s.Id).ToListAsync()).Except(before));
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var client = CreateRenewalClient(reader);
            var (_, _, original, peer) = await ApproveRegisteredRunbooksAsync(
                writer, reader, client, owner, reviewer, employee, colleague, clock, restrictedEmployee: true,
                datedAccess: datedAccess);
            Assert.NotSame(writer.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>(),
                reader.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            Assert.Equal(original.Opening.Pin.ServerId, peer.Opening.Pin.ServerId);
            Assert.NotEqual(original.Opening.Pin.AccountId, peer.Opening.Pin.AccountId);

            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = budget.Token;
            var peerHandle = await routes.OpenAsync(client, "/mcp", peer.Tokens.Access!, peer.Principal,
                async key => await LocalRunbookResponseAsync(peer.Opening.Policy, peer.Principal, key, ct,
                    _ => Task.FromResult(AlternateRunbookResult)), ct);

            await WithMemberAsync(original, client, run);
            AssertNoClusterCalls(writer);

            async Task WithPeerAppAsync(string clientId, Func<ActionHttpEntry, Task> check)
            {
                await RegisterConsentClientAsync(writer, clientId);
                using var other = CreateRenewalClient(reader);
                var approval = await ApproveRegisteredRunbookAsync(writer, reader, other, owner, employee,
                    original.PublicationId, clock, original.Opening.Withdraw, restricted: true, clientId: clientId);
                await WithMemberAsync(approval, other, check);
            }

            async Task ReplaceAsync(Func<Task>? afterRevoke, Func<ActionHttpEntry, Task> check)
            {
                // Revoke only this grant. Keep the assignment, publication and application.
                var current = Assert.Single((await ReadRequestsAsync(owner)).Received,
                    row => row.Id == original.RequestId);
                Assert.Equal((employee.Id, original.PublicationId, original.Opening.Pin.ClientId, "approved"),
                    (current.EmployeeId, current.PublicationId, current.ClientId, current.Status));
                Assert.Equal(System.Net.HttpStatusCode.NoContent, await ActOnRequestAsync(owner, current, "revoke"));
                Assert.False(await original.Principal.CanDeliverAsync(ct));
                if (afterRevoke is not null) await afterRevoke();
                var replacement = await ApproveRegisteredRunbookAsync(writer, reader, client, owner, employee,
                    current.PublicationId, clock, original.Opening.Withdraw, restricted: true);
                Assert.True(await replacement.Principal.CanDeliverAsync(ct));
                Assert.False(await original.Principal.CanDeliverAsync(ct));
                await WithMemberAsync(replacement, client, check);
            }

            async Task WithMemberAsync(RegisteredRunbookApproval member, HttpClient transport, Func<ActionHttpEntry, Task> check)
            {
                // Seed the owner review fixture. The live installation below replaces this
                // observation basis with its own independently completed worker witness.
                var (observer, scope, reads) = await PrepareEmployeeListScopeAsync(writer, member.Opening, stream: true);
                var pending = await observer.BeginAsync(scope, ct);
                Assert.Equal(MemberToolStatus.Pending, pending.Status);
                var current = await observer.CompleteAsync(scope, pending.Revision, ObserveDefinitions(PolicyListing), ct);
                Assert.Equal(MemberToolStatus.Current, current.Status);
                var observation = await ReadToolObservationCompletionAsync(db, scope);
                var completed = Assert.IsType<DateTimeOffset>(observation.LastCompletedAt);
                if (clock.Now < completed) clock.Now = completed;
                var seed = new EmployeeListCard(owner, session, "", db, completed, reads(current), member.Opening.Withdraw,
                    observer, scope, clock, writer.Services, null, member.Opening, reader.Services);

                // The registered initializer supplies the actual handle. Keep the
                // real observed aggregator, FIFO worker and receipt receiver alive
                // until all the registered POSTs have finished.
                var ready = new TaskCompletionSource<(InstalledConnection Source, ActionTransferNetwork? Network)>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var finished = NewStopSignal();
                Task? installation = null;
                ActionHttpEntry? fixture = null;
                try
                {
                    var handle = await routes.OpenAsync(transport, "/mcp", member.Tokens.Access!, member.Principal, async key =>
                    {
                        installation = brokerUrl is null
                            ? WithInstalledConnectionAsync(seed, async source =>
                            {
                                await source.AllowAsync();
                                await HoldInstallationAsync(source, null);
                            }, queuedReads: true, registeredHandle: key)
                            : WithActionTransferConnectionAsync(brokerUrl, seed,
                                (source, _, network) => HoldInstallationAsync(source, network), registeredHandle: key);
                        if (await Task.WhenAny(ready.Task, installation).WaitAsync(ct) == installation)
                            await installation;
                        var (installed, network) = await ready.Task.WaitAsync(ct);
                        fixture = new(writer, reader, member, peer, transport, routes, key, peerHandle, installed, output,
                            ReplaceAsync, WithPeerAppAsync, next => WithMemberAsync(member, transport, next), network);
                        return fixture.Aggregator;
                    }, ct);
                    var entry = Assert.IsType<ActionHttpEntry>(fixture);
                    Assert.Equal(handle, entry.Handle);
                    await check(entry).WaitAsync(ct);
                }
                finally
                {
                    finished.TrySetResult();
                    if (installation is not null) await installation;
                }

                async Task HoldInstallationAsync(InstalledConnection source, ActionTransferNetwork? network)
                {
                    ConnectActionReceiver(source, source.Queue);
                    ready.TrySetResult((source, network));
                    await finished.Task.WaitAsync(ct);
                    source.Queue.AssertNoOrdinaryReply();
                }
            }
        }, dcr: false, memberHttpCoverage: true, configureStartup: settings =>
            {
                EnrolledActionSettings(settings);
                if (!enabled) settings["Korat:Cloud:SpaceMcp:MemberActionResponses"] = "true";
            },
            configureServices: services =>
            {
                // Exercise the actual options binding in the negative case.
                if (enabled) services.AddSingleton(new SpaceMcpOptions { MemberActionResponses = true });
                // In-process measurements only, with no OTLP exporter or external receiver.
                services.AddSingleton(new SpaceMcpTelemetry(telemetry));
            });
    }

    private sealed class ActionHttpEntry(WebApplication writer, WebApplication reader,
        RegisteredRunbookApproval member, RegisteredRunbookApproval peer,
        HttpClient client, RegisteredRunbookRoutes routes, string handle, string peerHandle,
        InstalledConnection source, ActionHttpOutputProbe output,
        Func<Func<Task>?, Func<ActionHttpEntry, Task>, Task> replace,
        Func<string, Func<ActionHttpEntry, Task>, Task> withPeerApp,
        Func<Func<ActionHttpEntry, Task>, Task> withSameApproval, ActionTransferNetwork? network)
    {
        internal WebApplication Writer => writer;
        internal WebApplication Reader => reader;
        internal RegisteredRunbookApproval Member => member;
        internal RegisteredRunbookApproval Peer => peer;
        internal HttpClient Client => client;
        internal RegisteredRunbookRoutes Routes => routes;
        internal string Handle => handle;
        internal string PeerHandle => peerHandle;
        internal InstalledConnection Source => source;
        internal QueuedReads Queue => source.Queue;
        internal CancellationToken Token => source.Token;
        internal ReviewClock Clock => source.Card.Clock;
        internal ConcurrentQueue<string> Dispatches { get; } = new();
        internal ConcurrentQueue<MemberActionResult> Selected { get; } = new();
        internal ConcurrentQueue<SpaceMcpToolCallResult> Ordinary { get; } = new();
        internal Func<MemberToolDispatch, Task>? AfterDispatch { get; set; }
        internal Func<Task>? BeforeBinding { get; set; }
        internal Func<Task>? AfterWitness { get; set; }
        internal Func<Task>? AfterWorker { get; set; }
        internal Action? BeforeCall { get; set; }

        internal ActionHttpOutputProbe Output => output;
        internal ActionTransferNetwork? Network => network;
        internal Task WithSameApprovalAsync(Func<ActionHttpEntry, Task> check) => withSameApproval(check);
        internal Task WithPeerAppAsync(string clientId, Func<ActionHttpEntry, Task> check) => withPeerApp(clientId, check);
        internal Task WithReplacementAsync(Func<ActionHttpEntry, Task> check, Func<Task>? afterRevoke = null) =>
            replace(afterRevoke, check);

        internal async Task<RegisteredRunbookResponse> SendAsync(string? body = null, CancellationToken? ct = null)
        {
            var token = ct ?? Token;
            using var request = RegisteredRunbookRequest("/mcp", member.Tokens.Access!, body ?? ReadRunbook, handle);
            request.Headers.Add(ActionHttpOutputProbe.Header, "true");
            using var response = await client.SendAsync(request, token);
            var handles = response.Headers.TryGetValues("Mcp-Session-Id", out var values) ? values.ToArray() : [];
            return new((int)response.StatusCode, await response.Content.ReadAsByteArrayAsync(token), handles);
        }

        internal async Task AssertPeerAsync() =>
            AssertRunbook(await ReadRegisteredRunbookAsync(client, "/mcp", peer.Tokens.Access!, peerHandle, Token),
                alternate: true);

        internal ISpaceMcpAggregatorGrain Aggregator => InvalidationFake<ISpaceMcpAggregatorGrain>((method, args) =>
        {
            switch (method.Name)
            {
                case nameof(ISpaceMcpAggregatorGrain.GetBindingAsync):
                    return ReadBindingAsync();
                case nameof(ISpaceMcpAggregatorGrain.ReadMemberActionWorkerAsync):
                    return ReadActionWorkerAsync(Assert.IsType<MemberToolWitnessKey>(args![0]),
                        Assert.IsType<CancellationToken>(args[1]));
                case nameof(ISpaceMcpAggregatorGrain.ReadMemberToolWitnessAsync):
                    return ReadWitnessAsync(Assert.IsType<MemberToolWitnessKey>(args![0]),
                        Assert.IsType<CancellationToken>(args[1]));
                case nameof(ISpaceMcpAggregatorGrain.TerminateMemberAsync):
                    return source.Grain.TerminateMemberAsync(Assert.IsType<MemberServicePin>(args![0]));
                case nameof(ISpaceMcpAggregatorGrain.DispatchMemberToolCallAsync):
                    Dispatches.Enqueue(method.Name);
                    return DispatchAsync(Assert.IsType<string>(args![0]), Assert.IsType<CancellationToken>(args[1]));
                case nameof(ISpaceMcpAggregatorGrain.DispatchToolCallAsync):
                    Dispatches.Enqueue(method.Name);
                    return source.Grain.DispatchToolCallAsync(Assert.IsType<string>(args![0]));
                case nameof(ISpaceMcpAggregatorGrain.DispatchAsync):
                    Dispatches.Enqueue(method.Name);
                    return source.Grain.DispatchAsync(Assert.IsType<string>(args![0]));
                default:
                    throw new InvalidOperationException(method.Name);
            }
        });

        private async Task<MemberToolWorkerStamp?> ReadActionWorkerAsync(MemberToolWitnessKey key, CancellationToken token)
        {
            var stamp = await source.Grain.ReadMemberActionWorkerAsync(key, token);
            if (stamp is not null && AfterWorker is { } hold) await hold();
            return stamp;
        }

        private async Task<MemberToolWorkerStamp?> ReadWitnessAsync(MemberToolWitnessKey key, CancellationToken token)
        {
            var stamp = await source.Grain.ReadMemberToolWitnessAsync(key, token);
            if (stamp is not null && AfterWitness is { } hold) await hold();
            return stamp;
        }

        private async Task<SpaceMcpBinding?> ReadBindingAsync()
        {
            if (BeforeBinding is { } hold) await hold();
            return await source.Grain.GetBindingAsync();
        }

        private async Task<MemberToolDispatch> DispatchAsync(string json, CancellationToken ct)
        {
            BeforeCall?.Invoke();
            var result = await source.Grain.DispatchMemberToolCallAsync(json, ct);
            if (result.ReadSelected(json) is { } selected) Selected.Enqueue(selected);
            if (result.Ordinary is { } ordinary) Ordinary.Enqueue(ordinary);
            if (AfterDispatch is { } hold) await hold(result);
            return result;
        }

        internal async Task<MemberResponseWrite[]> WritesAsync()
        {
            await using var db = Database(writer);
            return await db.Set<MemberResponseWrite>().AsNoTracking().Where(w => w.Handle == handle)
                .OrderBy(w => w.ReservedAt).ThenBy(w => w.AttemptId).ToArrayAsync(Token);
        }
    }

    private sealed class ActionHttpOutputProbe
    {
        internal const string Header = "X-Test-Action-Http-Output";
        internal ConcurrentQueue<byte[]> Offered { get; } = new();
        internal ConcurrentQueue<byte[]> Returned { get; } = new();
        internal Task? BeforeWrite { get; set; }

        internal void Attach(WebApplication app) => app.Use(async (context, next) =>
        {
            if (context.Request.Headers[Header] != "true")
            {
                await next(context);
                return;
            }
            var original = context.Response.Body;
            context.Response.Body = new ResponseBody(original, this);
            try { await next(context); }
            finally { context.Response.Body = original; }
        });

        private sealed class ResponseBody(Stream inner, ActionHttpOutputProbe probe) : Stream
        {
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => inner.CanWrite;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush() => inner.Flush();
            public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
                WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
            {
                probe.Offered.Enqueue(buffer.ToArray());
                if (probe.BeforeWrite is { } pause) await pause;
                await inner.WriteAsync(buffer, ct);
                probe.Returned.Enqueue(buffer.ToArray());
            }
        }
    }
}
