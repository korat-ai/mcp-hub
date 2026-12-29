using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Cloud.Web.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Korat.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Orleans;
using Orleans.Serialization;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed class SpaceMcpTelemetryTests
{
    private const string RequestJson = """
        {"jsonrpc":"2.0","id":"private-rpc-id","method":"tools/call","params":{"name":"runbooks__read","arguments":{"note":"private-arguments"}}}
        """;
    private const string InitializeJson = """{"jsonrpc":"2.0","id":1,"method":"initialize"}""";
    private const string SessionHeader = "Mcp-Session-Id";
    private const string PrivateSession = "private-session-id";
    private const string BufferedResponseJson = """{"jsonrpc":"2.0","id":"private-buffered-id","result":{"content":[{"type":"text","text":"Synthetic release rollback runbook"}]}}""";
    private const string MemberResponsesName = "korat.space_mcp.member.tool_responses";

    [Theory]
    [InlineData(true, "tools/call")]
    [InlineData(false, "tools/call")]
    [InlineData(true, "tools/list")]
    public async Task MemberDispatch_WithdrawalDuringWaitSuppressesBytesAndSuccess(bool telemetryEnabled, string method)
    {
        using var signals = new RecordedSignals();
        var permitted = true;
        var member = MemberPrincipal(_ => Task.FromResult(permitted));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var grain = MemberGrain(member);
        grain.BeforeDispatch = async () => { entered.SetResult(); await resume.Task.WaitAsync(TimeSpan.FromSeconds(10)); };
        var request = RequestJson.Replace("tools/call", method, StringComparison.Ordinal);
        var pending = Submit(Dispatcher(grain, telemetryEnabled), member, request: request);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        permitted = false;
        resume.SetResult();
        Assert.Equal((404, ""), await pending);
        Assert.DoesNotContain(signals.Spans, span => Equals(span[SpaceMcpTelemetry.OutcomeKey], "succeeded"));
        Assert.DoesNotContain(signals.Measurements, measurement => measurement.Tags.Any(tag => Equals(tag.Value, "succeeded")));
        Assert.Equal((404, ""), await Submit(Dispatcher(grain, telemetryEnabled), member));
        Assert.Equal(1, grain.LegacyCalls + grain.ObservedCalls);

        // A separate approval can share the consumer and Space. It still completes independently.
        var other = member with
        {
            Member = member.Member! with { ActivationId = Guid.NewGuid(), GrantId = "other" },
            CheckMember = _ => Task.FromResult(true),
            AdmitResponse = (_, _) => Task.FromResult<MemberResponseAdmission?>(new(_ => Task.FromResult(true)))
        };
        var otherGrain = MemberGrain(other);
        Assert.Equal((200, otherGrain.Result.Response), await Submit(Dispatcher(otherGrain, telemetryEnabled), other));
        var owner = Principal("owner");
        var ownerGrain = new TestGrain { Binding = new(owner.ConsumerIdentity.Value, owner.SpaceId.Value), Result = otherGrain.Result };
        Assert.Equal((200, ownerGrain.Result.Response), await Submit(Dispatcher(ownerGrain, telemetryEnabled), owner));
    }

    [Fact]
    public async Task MemberDispatch_FreshDecisionImmediatelyBeforeDeliveryAndActorTelemetry()
    {
        using var signals = new RecordedSignals();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var approval = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        var member = MemberPrincipal(async _ => {
            if (++checks == 2) { entered.SetResult(); return await approval.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
            return true;
        });
        var grain = MemberGrain(member);
        var ctx = SessionContext();
        var pending = Dispatcher(grain).HandleSessionPostAsync(ctx, member, JsonRpcMessage.Parse(RequestJson), RequestJson, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, ctx.Response.Body.Length);
        Assert.Empty(signals.Spans);
        approval.SetResult(true);
        await pending;
        Assert.True(ctx.Response.Body.Length > 0);
        var span = Assert.Single(signals.Spans);
        Assert.Equal(member.Member!.AccountId.ToString("D"), span["korat.caller.user.id"]);
        Assert.NotEqual(member.Owner.Value.ToString("D"), span["korat.caller.user.id"]);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task MemberDispatch_RecheckBindingAfterFinalAccessRead(bool initialize, bool replace)
    {
        TestGrain? grain = null;
        var checks = 0;
        var member = MemberPrincipal(_ =>
        {
            if (++checks == 2)
            {
                var current = grain!.Binding!;
                grain.Binding = replace ? current with { Member = current.Member! with { GrantId = "new" } } : null;
            }
            return Task.FromResult(true);
        });
        grain = MemberGrain(member);
        var ctx = SessionContext();
        ctx.Request.Headers.Remove(SessionHeader);
        var dispatcher = Dispatcher(grain);
        if (initialize)
        {
            const string json = """{"jsonrpc":"2.0","id":1,"method":"initialize"}""";
            await dispatcher.HandleInitializeAsync(ctx, member, JsonRpcMessage.Parse(json), json, default);
            Assert.False(ctx.Response.Headers.ContainsKey(SessionHeader));
        }
        else
        {
            ctx.Request.Headers[SessionHeader] = PrivateSession;
            await dispatcher.HandleSessionPostAsync(ctx, member, JsonRpcMessage.Parse(RequestJson), RequestJson, default);
        }
        Assert.Equal(2, checks);
        Assert.Equal(404, ctx.Response.StatusCode);
        Assert.Equal(0, ctx.Response.Body.Length);
        Assert.Equal(0, grain.Terminations);
    }

    [Theory]
    [InlineData("initialize", false)]
    [InlineData("initialize", true)]
    [InlineData("reply", false)]
    [InlineData("reply", true)]
    [InlineData("error", false)]
    [InlineData("error", true)]
    public async Task MemberOutputFollowsWithdrawalDuringTheLastBindingRead(string resultKind, bool withdrawn)
    {
        var allowed = true;
        var prepared = false;
        var lookedUp = false;
        var confirmations = 0;
        long bytesAtConfirmation = 0;
        var context = SessionContext();
        var member = MemberPrincipal(_ => Task.FromResult(allowed), _ =>
        {
            confirmations++;
            bytesAtConfirmation = context.Response.Body.Length;
            return Task.FromResult(true);
        });
        var grain = MemberGrain(member);
        grain.BeforeInitialize = () => prepared = true;
        grain.BeforeDispatch = () => { prepared = true; return Task.CompletedTask; };
        grain.OnBinding = () =>
        {
            if (!prepared) return;
            lookedUp = true;
            if (withdrawn) allowed = false;
        };
        var dispatcher = Dispatcher(grain);
        var initializing = resultKind == "initialize";
        if (initializing)
        {
            context.Request.Headers.Remove(SessionHeader);
            await dispatcher.HandleInitializeAsync(context, member, JsonRpcMessage.Parse(InitializeJson), InitializeJson, default);
        }
        else
        {
            if (resultKind == "error")
                grain.Result = new(JsonRpcMessage.Error(JsonRpcMessage.Parse(RequestJson).Id, -32000, "Server unavailable."),
                    SpaceMcpToolCallReason.BackendUnavailable);
            await dispatcher.HandleSessionPostAsync(context, member, JsonRpcMessage.Parse(RequestJson), RequestJson, default);
        }

        Assert.True(prepared && lookedUp);
        Assert.Equal((withdrawn ? 404 : 200, !withdrawn, initializing && !withdrawn, initializing && withdrawn ? 1 : 0),
            (context.Response.StatusCode, context.Response.Body.Length > 0,
                context.Response.Headers.ContainsKey(SessionHeader), grain.Terminations));
        Assert.Equal(withdrawn ? 0 : 1, confirmations);
        Assert.Equal(context.Response.Body.Length, bytesAtConfirmation);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("denied")]
    [InlineData("unknown")]
    [InlineData("expired")]
    [InlineData("cancelled")]
    public async Task MemberResponse_UncertainAdmissionNeverWritesOrRecordsSuccess(string reason)
    {
        using var signals = new RecordedSignals();
        using var cancellation = new CancellationTokenSource();
        var inTime = true;
        var decisions = 0;
        var confirmations = 0;
        var member = MemberPrincipal(_ => Task.FromResult(true)) with
        {
            WithinDeadline = () => inTime,
            AdmitResponse = reason == "missing" ? null : Decide
        };
        var grain = MemberGrain(member);
        var context = SessionContext();
        await Dispatcher(grain).HandleSessionPostAsync(context, member,
            JsonRpcMessage.Parse(RequestJson), RequestJson, cancellation.Token);
        Assert.Equal(1, grain.ObservedCalls);
        Assert.Equal(reason == "missing" ? 0 : 1, decisions);
        Assert.Equal(0, confirmations);
        Assert.Equal(404, context.Response.StatusCode);
        Assert.Equal(0, context.Response.Body.Length);
        Assert.DoesNotContain(signals.Spans, span => Equals(span[SpaceMcpTelemetry.OutcomeKey], "succeeded"));
        AssertBufferedMemberResponse(signals, "withheld", "completed");

        Task<MemberResponseAdmission?> Decide(string handle, CancellationToken ct)
        {
            if (handle != PrivateSession || ct != cancellation.Token) return Task.FromResult<MemberResponseAdmission?>(null);
            decisions++;
            if (reason == "denied") return Task.FromResult<MemberResponseAdmission?>(null);
            if (reason == "unknown") return Task.FromException<MemberResponseAdmission?>(new IOException("Synthetic decision failure"));
            if (reason == "expired") inTime = false;
            if (reason == "cancelled") cancellation.Cancel();
            return Task.FromResult<MemberResponseAdmission?>(new(_ =>
            {
                confirmations++;
                return Task.FromResult(true);
            }));
        }
    }

    [Fact]
    public async Task MemberDispatch_ExpiryDuringFinalBindingLookupSuppressesDelivery()
    {
        var deadline = false;
        var checks = 0;
        var member = MemberPrincipal(_ => { checks++; return Task.FromResult(true); })
            with { WithinDeadline = () => !deadline };
        var grain = MemberGrain(member);
        grain.OnBinding = () => deadline = checks == 2;
        Assert.Equal((404, ""), await Submit(Dispatcher(grain), member));
        Assert.Equal(1, grain.ObservedCalls);
        Assert.True(deadline);
    }

    [Fact]
    public async Task MemberDispatch_ReplacementOrForeignSessionNeverDispatchesOrTerminates()
    {
        var member = MemberPrincipal(_ => Task.FromResult(true));
        var pin = member.Member!;
        MemberServicePin[] variants = [
            pin with { ActivationId = Guid.NewGuid() }, pin with { AuthorizationId = "other" },
            pin with { AccountId = Guid.NewGuid() }, pin with { ApplicationId = "other" },
            pin with { ClientId = "other" }, pin with { SpaceId = "other" },
            pin with { ServerId = "other" }, pin with { GrantId = "other" },
            pin with { OwnerId = Guid.NewGuid() }, pin with { Stamp = "other" }
        ];
        foreach (var variant in variants)
        {
            var grain = MemberGrain(member);
            grain.Binding = grain.Binding! with { Member = variant };
            Assert.Equal((404, ""), await Submit(Dispatcher(grain), member));
            var ctx = SessionContext();
            await Dispatcher(grain).HandleSessionDeleteAsync(ctx, member, default);
            Assert.Equal(404, ctx.Response.StatusCode);
            Assert.Equal(0, grain.LegacyCalls + grain.ObservedCalls + grain.Terminations);
        }
        var ownerGrain = MemberGrain(member);
        ownerGrain.Binding = ownerGrain.Binding! with { Member = null };
        Assert.Equal((404, ""), await Submit(Dispatcher(ownerGrain), member));
        Assert.Equal((404, ""), await Submit(Dispatcher(MemberGrain(member)), member with { Member = null }));
    }

    [Theory]
    [InlineData("resources/list")]
    [InlineData("resources/read")]
    [InlineData("resources/subscribe")]
    [InlineData("prompts/list")]
    [InlineData("prompts/get")]
    [InlineData("completion/complete")]
    [InlineData("notifications/cancelled")]
    public async Task MemberDispatch_UnsupportedMethodsNeverReachGrain(string method)
    {
        var member = MemberPrincipal(_ => Task.FromResult(true));
        var grain = MemberGrain(member);
        Assert.Equal((400, ""), await Submit(Dispatcher(grain), member, request: RequestJson.Replace("tools/call", method)));
        Assert.Equal(0, grain.LegacyCalls + grain.ObservedCalls);
    }

    [Fact]
    public async Task MemberDispatch_GetDisallowsSseAndDeleteChecksFreshAuthority()
    {
        var live = true;
        var member = MemberPrincipal(_ => Task.FromResult(live));
        var grain = MemberGrain(member);
        var ctx = SessionContext();
        ctx.Request.Headers.Accept = "text/event-stream";
        await Dispatcher(grain).HandleSessionGetAsync(ctx, member, default);
        Assert.Equal(405, ctx.Response.StatusCode);
        Assert.Equal(0, ctx.Response.Body.Length);
        live = false;
        ctx = SessionContext();
        await Dispatcher(grain).HandleSessionDeleteAsync(ctx, member, default);
        Assert.Equal(404, ctx.Response.StatusCode);
        Assert.Equal(0, grain.Terminations);
        live = true;
        ctx = SessionContext();
        await Dispatcher(grain).HandleSessionDeleteAsync(ctx, member, default);
        Assert.Equal(204, ctx.Response.StatusCode);
        Assert.Equal(1, grain.Terminations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MemberDispatch_InitializeCleansOnlyItsNewSessionOnWithdrawalOrMissingBinding(bool missingBinding)
    {
        var live = true;
        var member = MemberPrincipal(_ => Task.FromResult(live));
        var grain = MemberGrain(member);
        grain.BeforeInitialize = () => { if (missingBinding) grain.Binding = null; else live = false; };
        var ctx = SessionContext();
        const string json = """{"jsonrpc":"2.0","id":1,"method":"initialize"}""";
        await Dispatcher(grain).HandleInitializeAsync(ctx, member, JsonRpcMessage.Parse(json), json, default);
        Assert.Equal(404, ctx.Response.StatusCode);
        Assert.False(ctx.Response.Headers.ContainsKey(SessionHeader));
        Assert.Equal(0, ctx.Response.Body.Length);
        Assert.Equal(missingBinding ? 0 : 1, grain.Terminations);
    }

    [Fact]
    public async Task MemberDispatch_DeleteDoesNotCloseAReplacedSession()
    {
        var member = MemberPrincipal(_ => Task.FromResult(true));
        var grain = MemberGrain(member);
        grain.BeforeTerminate = () => grain.Binding = grain.Binding! with { Member = member.Member! with { GrantId = "other" } };
        var ctx = SessionContext();
        await Dispatcher(grain).HandleSessionDeleteAsync(ctx, member, default);
        Assert.Equal(404, ctx.Response.StatusCode);
        Assert.Equal(0, grain.Terminations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MemberDispatch_CancelDuringRegistrationClosesOnlyTheNewHandleBeforeTheWaitFinishes(bool lateBind)
    {
        using var cancel = new CancellationTokenSource();
        var member = MemberPrincipal(_ => Task.FromResult(true));
        var grain = MemberGrain(member);
        var binding = grain.Binding;
        if (lateBind) grain.Binding = null;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        grain.Registration = registration;
        grain.BeforeInitialize = () => entered.SetResult();
        var attempts = 0;
        grain.BeforeTerminate = () => { if (++attempts == 2) lateCleanup.TrySetResult(); };
        var ctx = SessionContext();
        ctx.Request.Headers.Remove(SessionHeader);
        const string json = """{"jsonrpc":"2.0","id":1,"method":"initialize"}""";
        var pending = Dispatcher(grain).HandleInitializeAsync(ctx, member, JsonRpcMessage.Parse(json), json, cancel.Token);
        var timeout = TimeSpan.FromSeconds(10);
        try
        {
            await entered.Task.WaitAsync(timeout);
            cancel.Cancel();
            await pending.WaitAsync(timeout);
            Assert.True(grain.RegistrationToken.IsCancellationRequested);
            Assert.False(registration.Task.IsCompleted);
            Assert.Equal(1, attempts);
            Assert.Equal(lateBind ? 0 : 1, grain.Terminations);
            Assert.Equal(404, ctx.Response.StatusCode);
            Assert.False(ctx.Response.Headers.ContainsKey(SessionHeader));
            Assert.Equal(0, ctx.Response.Body.Length);
            // The first attempt may have run before binding. A replacement must survive.
            grain.Binding = lateBind ? binding : binding! with { Member = member.Member! with { GrantId = "replacement" } };
        }
        finally { registration.TrySetResult("{}"); }
        await lateCleanup.Task.WaitAsync(timeout);
        await grain.CompletedTermination.Task.WaitAsync(timeout);
        Assert.Equal(1, grain.Terminations);
        Assert.Equal(0, ctx.Response.Body.Length);
    }

    [Fact]
    public async Task MemberDispatch_InitializeRejectsForeignBindingWithoutTeardown()
    {
        var member = MemberPrincipal(_ => Task.FromResult(true));
        var grain = MemberGrain(member);
        grain.BeforeInitialize = () => grain.Binding = grain.Binding! with { Member = member.Member! with { GrantId = "other" } };
        var ctx = SessionContext();
        const string json = """{"jsonrpc":"2.0","id":1,"method":"initialize"}""";
        await Dispatcher(grain).HandleInitializeAsync(ctx, member, JsonRpcMessage.Parse(json), json, default);
        Assert.Equal(404, ctx.Response.StatusCode);
        Assert.Equal(0, grain.Terminations);
        Assert.False(ctx.Response.Headers.ContainsKey(SessionHeader));
    }

    [Fact]
    public async Task MemberDispatch_UncertainOrMissingLiveCheckFailsClosed()
    {
        var member = MemberPrincipal(_ => throw new InvalidOperationException("private-fault"));
        var grain = MemberGrain(member);
        Assert.Equal((404, ""), await Submit(Dispatcher(grain), member));
        Assert.Equal((404, ""), await Submit(Dispatcher(grain), member with { CheckMember = null }));
        Assert.Equal(0, grain.LegacyCalls + grain.ObservedCalls);
    }

    [Fact]
    public async Task MemberDispatch_InitializeAndAllowedControlMessagesSucceed()
    {
        var checks = 0;
        var confirmations = 0;
        var member = MemberPrincipal(_ => Task.FromResult(true)) with
        {
            AdmitResponse = (_, _) =>
            {
                checks++;
                return Task.FromResult<MemberResponseAdmission?>(new(_ =>
                {
                    confirmations++;
                    return Task.FromResult(true);
                }));
            }
        };
        var grain = MemberGrain(member);
        var ctx = SessionContext();
        await Dispatcher(grain).HandleInitializeAsync(ctx, member, JsonRpcMessage.Parse(InitializeJson), InitializeJson, default);
        Assert.Equal(200, ctx.Response.StatusCode);
        Assert.True(ctx.Response.Body.Length > 0);
        Assert.False(ctx.Response.Headers[SessionHeader].ToString() == PrivateSession);
        Assert.Equal(0, grain.Terminations);
        Assert.Equal(200, (await Submit(Dispatcher(grain), member, request: RequestJson.Replace("tools/call", "ping"))).Status);
        var reply = grain.Result;
        grain.Result = grain.Result with { Response = null };
        var notification = await Submit(Dispatcher(grain), member,
            request: """{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        Assert.Equal((202, 0), (notification.Status, notification.Body.Length));
        Assert.Equal(2, checks);
        Assert.Equal(2, confirmations);

        var owner = member with { Member = null };
        var ownerGrain = new TestGrain
        {
            Binding = new(owner.ConsumerIdentity.Value, owner.SpaceId.Value),
            Result = reply,
        };
        var (status, body) = await Submit(Dispatcher(ownerGrain), owner);
        Assert.Equal(200, status);
        Assert.True(body.Length > 0);
        Assert.Equal(2, checks);
        Assert.Equal(2, confirmations);
    }

    [Fact]
    public async Task MemberDispatch_CancellationOrBindingReplacementAfterWaitSuppressesResult()
    {
        foreach (var replaceBinding in new[] { false, true })
        {
            using var cancellation = new CancellationTokenSource();
            using var signals = new RecordedSignals();
            var member = MemberPrincipal(_ => Task.FromResult(true));
            var grain = MemberGrain(member);
            grain.BeforeDispatch = () => {
                if (replaceBinding) grain.Binding = grain.Binding! with { Member = member.Member! with { Stamp = "replacement" } };
                else cancellation.Cancel();
                return Task.CompletedTask;
            };
            var ctx = SessionContext();
            await Dispatcher(grain).HandleSessionPostAsync(ctx, member, JsonRpcMessage.Parse(RequestJson), RequestJson, cancellation.Token);
            Assert.Equal(404, ctx.Response.StatusCode);
            Assert.Equal(0, ctx.Response.Body.Length);
            Assert.DoesNotContain(signals.Spans, span => Equals(span[SpaceMcpTelemetry.OutcomeKey], "succeeded"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MemberResponse_WithdrawalDuringAnAdmittedWriteNeverRetriesOrReportsEarly(bool failWrite)
    {
        using var signals = new RecordedSignals();
        var allowed = true;
        var decisions = 0;
        var confirmations = 0;
        var member = MemberPrincipal(_ => Task.FromResult(allowed)) with
        {
            AdmitResponse = (handle, _) =>
            {
                decisions++;
                return Task.FromResult<MemberResponseAdmission?>(allowed && handle == PrivateSession ? new(_ =>
                {
                    confirmations++;
                    return Task.FromResult(true);
                }) : null);
            }
        };
        var grain = MemberGrain(member);
        var ctx = SessionContext();
        await using var stream = new HeldResponseStream(failWrite);
        ctx.Response.Body = stream;
        var dispatcher = Dispatcher(grain);
        var writing = dispatcher.HandleSessionPostAsync(ctx, member, JsonRpcMessage.Parse(RequestJson), RequestJson, default);
        try
        {
            await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, decisions);
            Assert.Equal(0, confirmations);
            Assert.Empty(signals.Spans);
            allowed = false;
            var (status, body) = await Submit(dispatcher, member).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal((404, 0), (status, body.Length));
            Assert.False(writing.IsCompleted);
            Assert.DoesNotContain(signals.Spans, s => Equals(s[SpaceMcpTelemetry.OutcomeKey], "succeeded"));
        }
        finally
        {
            stream.Release.TrySetResult();
        }

        if (failWrite)
            await Assert.ThrowsAsync<IOException>(() => writing.WaitAsync(TimeSpan.FromSeconds(10)));
        else
            await writing.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, decisions);
        Assert.Equal(1, stream.Attempts);
        Assert.Equal(1, grain.ObservedCalls);
        Assert.Equal(failWrite ? 0 : 1, confirmations);
        var expected = Encoding.UTF8.GetBytes(grain.Result.Response!);
        if (failWrite) expected = expected[..(expected.Length / 2)];
        Assert.True(stream.ToArray().AsSpan().SequenceEqual(expected), "Unexpected response bytes");
        Assert.Equal(failWrite ? 0 : 1, signals.Spans.Count(s => Equals(s[SpaceMcpTelemetry.OutcomeKey], "succeeded")));
        AssertBufferedMemberResponse(signals, failWrite ? "write_interrupted" : "write_returned_confirmed", "completed");
    }

    private sealed class HeldResponseStream(bool fail, Action<CancellationToken>? interrupt = null) : MemoryStream
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Attempts { get; private set; }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            Attempts++;
            Started.TrySetResult();
            // A scripted interruption consumes part of the payload before observing
            // cancellation. Other writes remain cancellable while waiting for release.
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(10), interrupt is null ? ct : CancellationToken.None);
            if (fail)
            {
                base.Write(buffer.Span[..(buffer.Length / 2)]);
                interrupt?.Invoke(ct);
                throw new IOException("Synthetic interrupted write");
            }
            base.Write(buffer.Span);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MemberDispatch_FailedResponseWriteNeverRecordsSuccess(bool initialize)
    {
        using var signals = new RecordedSignals();
        var confirmations = 0;
        var member = MemberPrincipal(_ => Task.FromResult(true), _ =>
        {
            confirmations++;
            return Task.FromResult(true);
        });
        var grain = MemberGrain(member);
        var ctx = SessionContext();
        using var stream = new FailingResponseStream();
        ctx.Response.Body = stream;
        var dispatcher = Dispatcher(grain);
        if (initialize)
        {
            ctx.Request.Headers.Remove(SessionHeader);
            await dispatcher.HandleInitializeAsync(ctx, member, JsonRpcMessage.Parse(InitializeJson), InitializeJson, default);
            Assert.Equal((500, 1), (ctx.Response.StatusCode, grain.Terminations));
            Assert.False(ctx.Response.Headers.ContainsKey(SessionHeader));
        }
        else
        {
            await Assert.ThrowsAsync<IOException>(() => dispatcher.HandleSessionPostAsync(ctx, member,
                JsonRpcMessage.Parse(RequestJson), RequestJson, default));
            Assert.Equal(0, grain.Terminations);
        }
        Assert.Equal(0, confirmations);
        Assert.DoesNotContain(signals.Spans, span => Equals(span[SpaceMcpTelemetry.OutcomeKey], "succeeded"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MemberResponse_ConfirmationFaultPreservesResponseAndSession(bool initialize)
    {
        using var signals = new RecordedSignals();
        using var request = new CancellationTokenSource();
        using var stream = new MemoryStream();
        var first = SessionContext();
        first.Response.Body = stream;
        var confirmations = 0;
        var sameHandle = false;
        var confirmationStayedLive = false;
        var member = MemberPrincipal(_ => Task.FromResult(true)) with
        {
            AdmitResponse = (handle, _) => Task.FromResult<MemberResponseAdmission?>(new(ct =>
            {
                if (++confirmations != 1) return Task.FromResult(true);
                sameHandle = handle == (initialize ? first.Response.Headers[SessionHeader].ToString() : PrivateSession);
                request.Cancel();
                confirmationStayedLive = ct.CanBeCanceled && !ct.IsCancellationRequested;
                return Task.FromException<bool>(new IOException("Synthetic confirmation failure"));
            }))
        };
        var grain = MemberGrain(member);
        var dispatcher = Dispatcher(grain);
        if (initialize)
        {
            first.Request.Headers.Remove(SessionHeader);
            await dispatcher.HandleInitializeAsync(first, member, JsonRpcMessage.Parse(InitializeJson), InitializeJson, request.Token);
            Assert.True(first.Response.Headers.ContainsKey(SessionHeader));
        }
        else
        {
            await dispatcher.HandleSessionPostAsync(first, member, JsonRpcMessage.Parse(RequestJson), RequestJson, request.Token);
        }

        var expected = initialize ? JsonRpcMessage.Result(JsonRpcMessage.Parse(InitializeJson).Id, "{}") : grain.Result.Response!;
        Assert.True(stream.ToArray().AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(expected)), "Unexpected response bytes");
        Assert.Equal((200, 1, 0), (first.Response.StatusCode, confirmations, grain.Terminations));
        Assert.True(sameHandle);
        Assert.True(confirmationStayedLive);
        if (initialize)
            Assert.DoesNotContain(signals.Measurements, metric => metric.Instrument == MemberResponsesName);
        else
            AssertBufferedMemberResponse(signals, "write_returned_confirmation_unknown", "completed");

        var session = initialize ? first.Response.Headers[SessionHeader].ToString() : PrivateSession;
        var next = await Submit(dispatcher, member, session: session);
        Assert.Equal((200, 2, 0), (next.Status, confirmations, grain.Terminations));
        Assert.True(next.Body == grain.Result.Response, "Unexpected response bytes");
    }

    [Fact]
    public async Task MemberResponse_ConfirmationWaitEndsWhenCallbackIgnoresCancellation()
    {
        var heldConfirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken confirmationToken = default;
        var confirmations = 0;
        var member = MemberPrincipal(_ => Task.FromResult(true), ct =>
        {
            confirmationToken = ct;
            confirmations++;
            return heldConfirmation.Task;
        });
        var grain = MemberGrain(member);
        try
        {
            var reply = await Submit(Dispatcher(grain), member).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal((200, 1, 0), (reply.Status, confirmations, grain.Terminations));
            Assert.True(reply.Body == grain.Result.Response, "Unexpected response bytes");
            Assert.True(confirmationToken.IsCancellationRequested);
            Assert.False(heldConfirmation.Task.IsCompleted);
        }
        finally
        {
            heldConfirmation.TrySetResult(true);
        }
    }

    [Fact]
    public async Task MemberResponse_ConcurrentWritesConfirmTheirOwnAttempts()
    {
        var decisions = 0;
        var confirmed = new List<int>();
        var member = MemberPrincipal(_ => Task.FromResult(true)) with
        {
            AdmitResponse = (_, _) =>
            {
                var attempt = ++decisions;
                return Task.FromResult<MemberResponseAdmission?>(new(_ =>
                {
                    confirmed.Add(attempt);
                    return Task.FromResult(true);
                }));
            }
        };
        var grain = MemberGrain(member);
        var dispatcher = Dispatcher(grain, enabled: false);
        var first = SessionContext();
        await using var stream = new HeldResponseStream(fail: false);
        first.Response.Body = stream;
        var pending = dispatcher.HandleSessionPostAsync(first, member, JsonRpcMessage.Parse(RequestJson), RequestJson, default);
        var timeout = TimeSpan.FromSeconds(10);
        try
        {
            await stream.Started.Task.WaitAsync(timeout);
            Assert.Empty(confirmed);
            var second = await Submit(dispatcher, member).WaitAsync(timeout);
            Assert.Equal(200, second.Status);
            Assert.True(second.Body == grain.Result.Response, "Unexpected response bytes");
            Assert.Equal(2, Assert.Single(confirmed));
        }
        finally
        {
            stream.Release.TrySetResult();
            await pending.WaitAsync(timeout);
        }
        Assert.Equal((200, 1, 2, 2), (first.Response.StatusCode, stream.Attempts, decisions, grain.LegacyCalls));
        Assert.Equal(new[] { 2, 1 }, confirmed);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("owner")]
    [InlineData("unobserved")]
    public async Task BufferedResponse_DoesNotRecordAnIneligibleMemberResponse(string scenario)
    {
        using var signals = new RecordedSignals("Korat.Cloud.SpaceMcp");
        using var stream = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Response.Body = stream;
        var accessReads = 0;
        var confirmations = 0;
        var isOwner = scenario == "owner";
        var principal = isOwner ? Principal("owner") : MemberPrincipal(_ =>
        {
            accessReads++;
            return Task.FromResult(true);
        });
        MemberResponseAdmission? admission = isOwner ? null : new(_ =>
        {
            confirmations++;
            return Task.FromResult(true);
        });
        var observedCall = scenario == "unobserved" ? null : BufferedCall(SpaceMcpToolCallReason.Completed);

        await SpaceMcpDispatcher.WriteBufferedResponseAsync(context.Response, principal, BufferedResponseJson,
            admission, observedCall, Stopwatch.GetTimestamp(), new(scenario != "disabled"), default);

        AssertBufferedBody(context, stream);
        Assert.Equal(0, accessReads);
        Assert.Equal(isOwner ? 0 : 1, confirmations);
        Assert.DoesNotContain(signals.Measurements, metric => metric.Instrument == MemberResponsesName);
        if (isOwner)
            AssertBufferedLegacyOutcome(signals, "succeeded", "completed");
        else
        {
            Assert.Empty(signals.Measurements);
            Assert.Empty(signals.Spans);
        }
    }

    [Fact]
    public async Task BufferedResponse_WithheldRecordsDispatchReasonButDoesNotWrite()
    {
        using var signals = new RecordedSignals();
        using var stream = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Response.Body = stream;
        var accessReads = 0;
        var principal = MemberPrincipal(_ =>
        {
            accessReads++;
            return Task.FromResult(true);
        });

        await SpaceMcpDispatcher.WriteBufferedResponseAsync(context.Response, principal, BufferedResponseJson,
            null, BufferedCall(SpaceMcpToolCallReason.BackendError), Stopwatch.GetTimestamp(), new(true), default);

        Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
        Assert.Null(context.Response.ContentType);
        Assert.Equal(0, stream.Length);
        Assert.Equal(0, accessReads);
        AssertBufferedMemberResponse(signals, "withheld", "backend_error");
        AssertBufferedLegacyOutcome(signals, "denied", "grant_unavailable");
    }

    [Theory]
    [InlineData("confirmed", SpaceMcpToolCallReason.Completed, "completed", "succeeded", "write_returned_confirmed")]
    [InlineData("confirmed", SpaceMcpToolCallReason.BackendError, "backend_error", "failed", "write_returned_confirmed")]
    [InlineData("false", SpaceMcpToolCallReason.Completed, "completed", "succeeded", "write_returned_confirmation_unknown")]
    [InlineData("throw", SpaceMcpToolCallReason.BackendError, "backend_error", "failed", "write_returned_confirmation_unknown")]
    [InlineData("faulted", SpaceMcpToolCallReason.GrantUnavailable, "grant_unavailable", "denied", "write_returned_confirmation_unknown")]
    public async Task BufferedResponse_ConfirmationOutcomePreservesWrittenBody(string confirmation,
        SpaceMcpToolCallReason dispatchReason, string reason, string outcome, string responseOutcome)
    {
        using var signals = new RecordedSignals();
        using var request = new CancellationTokenSource();
        using var stream = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Response.Body = stream;
        var confirmations = 0;
        var confirmationStayedLive = false;
        byte[] bytesAtConfirmation = [];
        var admission = new MemberResponseAdmission(ct =>
        {
            confirmations++;
            bytesAtConfirmation = stream.ToArray();
            request.Cancel();
            confirmationStayedLive = ct.CanBeCanceled && !ct.IsCancellationRequested;
            return confirmation switch
            {
                "confirmed" => Task.FromResult(true),
                "false" => Task.FromResult(false),
                "throw" => throw new IOException("Synthetic synchronous confirmation failure"),
                _ => Task.FromException<bool>(new IOException("Synthetic asynchronous confirmation failure")),
            };
        });

        await SpaceMcpDispatcher.WriteBufferedResponseAsync(context.Response, MemberPrincipal(_ => Task.FromResult(true)),
            BufferedResponseJson, admission, BufferedCall(dispatchReason), Stopwatch.GetTimestamp(), new(true), request.Token);

        AssertBufferedBody(context, stream);
        Assert.Equal(stream.ToArray(), bytesAtConfirmation);
        Assert.Equal(1, confirmations);
        Assert.True(confirmationStayedLive);
        AssertBufferedMemberResponse(signals, responseOutcome, reason);
        AssertBufferedLegacyOutcome(signals, outcome, reason);
    }

    [Fact]
    public async Task BufferedResponse_LateConfirmationCannotCountASecondResponse()
    {
        using var signals = new RecordedSignals();
        using var stream = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Response.Body = stream;
        var held = new TaskCompletionSource<bool>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken confirmationToken = default;
        var confirmations = 0;
        var emittedBeforeConfirmation = false;
        var admission = new MemberResponseAdmission(ct =>
        {
            confirmationToken = ct;
            confirmations++;
            emittedBeforeConfirmation = signals.Measurements.Any(metric => metric.Instrument == MemberResponsesName);
            entered.TrySetResult();
            return held.Task;
        });

        var started = Stopwatch.GetTimestamp();
        var writing = SpaceMcpDispatcher.WriteBufferedResponseAsync(context.Response, MemberPrincipal(_ => Task.FromResult(true)),
            BufferedResponseJson, admission, BufferedCall(SpaceMcpToolCallReason.Completed), started, new(true), default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            AssertBufferedBody(context, stream);
            Assert.False(emittedBeforeConfirmation);
            await writing.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(2.5));
            Assert.True(confirmationToken.IsCancellationRequested);
            Assert.False(held.Task.IsCompleted);
            AssertBufferedMemberResponse(signals, "write_returned_confirmation_unknown", "completed");
            AssertBufferedLegacyOutcome(signals, "succeeded", "completed");
        }
        finally
        {
            held.TrySetResult(true);
        }

        await held.Task;
        await Task.Yield();
        Assert.Equal(1, confirmations);
        AssertBufferedBody(context, stream);
        AssertBufferedMemberResponse(signals, "write_returned_confirmation_unknown", "completed");
        AssertBufferedLegacyOutcome(signals, "succeeded", "completed");
    }

    [Theory]
    [InlineData("none")]
    [InlineData("fault")]
    [InlineData("cancel")]
    public async Task BufferedResponse_WaitsForWriteAndNeverRetriesAnInterruption(string interruption)
    {
        using var signals = new RecordedSignals();
        using var cancellation = new CancellationTokenSource();
        var context = new DefaultHttpContext();
        var fault = new IOException("Synthetic partial write failure");
        var confirms = 0;
        var cancellationObserved = false;
        await using var stream = new HeldResponseStream(interruption != "none", token =>
        {
            if (interruption == "cancel")
            {
                cancellationObserved = token.IsCancellationRequested;
                token.ThrowIfCancellationRequested();
            }
            throw fault;
        });
        context.Response.Body = stream;
        var admission = new MemberResponseAdmission(_ =>
        {
            confirms++;
            return Task.FromResult(true);
        });
        var writing = SpaceMcpDispatcher.WriteBufferedResponseAsync(context.Response, MemberPrincipal(_ => Task.FromResult(true)),
            BufferedResponseJson, admission, BufferedCall(SpaceMcpToolCallReason.Completed), Stopwatch.GetTimestamp(), new(true), cancellation.Token);
        var timeout = TimeSpan.FromSeconds(10);
        try
        {
            await stream.Started.Task.WaitAsync(timeout);
            Assert.False(writing.IsCompleted);
            Assert.Equal(1, stream.Attempts);
            Assert.Equal(0, confirms);
            Assert.Empty(signals.Measurements);
            Assert.Empty(signals.Spans);
            if (interruption == "cancel") cancellation.Cancel();
        }
        finally
        {
            stream.Release.TrySetResult();
        }

        if (interruption == "none")
        {
            await writing.WaitAsync(timeout);
            AssertBufferedBody(context, stream);
            Assert.Equal(1, confirms);
            AssertBufferedMemberResponse(signals, "write_returned_confirmed", "completed");
            AssertBufferedLegacyOutcome(signals, "succeeded", "completed");
        }
        else
        {
            if (interruption == "cancel")
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing.WaitAsync(timeout));
                Assert.True(cancellationObserved);
            }
            else
                Assert.Same(fault, await Assert.ThrowsAsync<IOException>(() => writing.WaitAsync(timeout)));
            var bytes = Encoding.UTF8.GetBytes(BufferedResponseJson);
            Assert.Equal(bytes[..(bytes.Length / 2)], stream.ToArray());
            Assert.Equal(0, confirms);
            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
            Assert.Equal("application/json", context.Response.ContentType);
            AssertBufferedMemberResponse(signals, "write_interrupted", "completed");
            Assert.Single(signals.Measurements);
            Assert.Empty(signals.Spans);
        }
        Assert.Equal(1, stream.Attempts);
    }

    [Theory]
    [InlineData("confirmed")]
    [InlineData("withheld")]
    [InlineData("interrupted")]
    public async Task BufferedResponse_ThrowingMeasurementListenerPreservesResponseAndLegacyOutcome(string scenario)
    {
        using var signals = new RecordedSignals();
        using var listener = new MeterListener
        {
            InstrumentPublished = (metric, observer) =>
            {
                if (metric.Meter.Name == "Korat.Cloud.SpaceMcp" && metric.Name == MemberResponsesName)
                    observer.EnableMeasurementEvents(metric);
            },
        };
        var listenerCalls = 0;
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            listenerCalls++;
            throw new InvalidOperationException("Synthetic member response listener failure");
        });
        listener.Start();
        using MemoryStream stream = scenario == "interrupted" ? new FailingResponseStream() : new MemoryStream();
        var context = new DefaultHttpContext();
        context.Response.Body = stream;
        var confirms = 0;
        MemberResponseAdmission? admission = scenario == "withheld" ? null : new(_ =>
        {
            confirms++;
            return Task.FromResult(true);
        });

        var writing = SpaceMcpDispatcher.WriteBufferedResponseAsync(context.Response, MemberPrincipal(_ => Task.FromResult(true)),
            BufferedResponseJson, admission, BufferedCall(SpaceMcpToolCallReason.Completed), Stopwatch.GetTimestamp(), new(true), default);

        if (scenario == "interrupted")
        {
            var error = await Assert.ThrowsAsync<IOException>(() => writing);
            Assert.Equal("synthetic transport failure", error.Message);
            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
            Assert.Equal(0, stream.Length);
            Assert.Equal(0, confirms);
            Assert.Empty(signals.Spans);
            Assert.DoesNotContain(signals.Measurements, metric => metric.Instrument != MemberResponsesName);
        }
        else
        {
            await writing;
            if (scenario == "withheld")
            {
                Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
                Assert.Equal(0, stream.Length);
                Assert.Equal(0, confirms);
                AssertBufferedLegacyOutcome(signals, "denied", "grant_unavailable");
            }
            else
            {
                AssertBufferedBody(context, stream);
                Assert.Equal(1, confirms);
                AssertBufferedLegacyOutcome(signals, "succeeded", "completed");
            }
        }
        Assert.Equal(1, listenerCalls);
    }

    private static SpaceMcpToolCallResult BufferedCall(SpaceMcpToolCallReason reason) =>
        new(BufferedResponseJson, reason, "private-buffered-server", "private-buffered-tool");

    private static void AssertBufferedBody(DefaultHttpContext context, MemoryStream stream)
    {
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal("application/json", context.Response.ContentType);
        Assert.Equal(Encoding.UTF8.GetBytes(BufferedResponseJson), stream.ToArray());
    }

    private static void AssertBufferedMemberResponse(RecordedSignals signals, string response, string dispatchReason)
    {
        var metric = Assert.Single(signals.Measurements, measurement => measurement.Instrument == MemberResponsesName);
        Assert.Equal(1, metric.Value);
        Assert.Equal(new KeyValuePair<string, object?>[]
        {
            new("korat.dispatch.reason", dispatchReason),
            new("korat.response", response),
        }, metric.Tags.OrderBy(tag => tag.Key, StringComparer.Ordinal));
    }

    private static void AssertBufferedLegacyOutcome(RecordedSignals signals, string outcome, string reason)
    {
        var span = Assert.Single(signals.Spans);
        Assert.Equal(outcome, span[SpaceMcpTelemetry.OutcomeKey]);
        Assert.Equal(reason, span[SpaceMcpTelemetry.ReasonKey]);
        var metrics = signals.Measurements.Where(measurement => measurement.Instrument != MemberResponsesName).ToArray();
        Assert.Equal(2, metrics.Length);
        var calls = Assert.Single(metrics, measurement => measurement.Instrument == SpaceMcpTelemetry.CallsName);
        Assert.Equal(1, calls.Value);
        var duration = Assert.Single(metrics, measurement => measurement.Instrument == SpaceMcpTelemetry.DurationName);
        Assert.True(duration.Value >= 0);
        foreach (var metric in metrics)
            Assert.Equal(new KeyValuePair<string, object?>(SpaceMcpTelemetry.OutcomeKey, outcome), Assert.Single(metric.Tags));
    }

    private sealed class FailingResponseStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new IOException("synthetic transport failure"));
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromException(new IOException("synthetic transport failure"));
    }

    private static SpaceMcpPrincipal MemberPrincipal(
        Func<CancellationToken, Task<bool>> check, Func<CancellationToken, Task<bool>>? confirm = null)
    {
        var owner = Principal("member-app");
        return owner with {
            Member = new(Guid.NewGuid(), "authorization", Guid.NewGuid(), "member-app", "client", owner.SpaceId.Value,
                "server", "grant", owner.Owner.Value, "original-approval-stamp"),
            CheckMember = check,
            AdmitResponse = async (_, ct) => await check(ct) ? new(confirm ?? (static _ => Task.FromResult(true))) : null,
            WithinDeadline = () => true
        };
    }

    private static TestGrain MemberGrain(SpaceMcpPrincipal member) => new() {
        Binding = new(member.ConsumerIdentity.Value, member.SpaceId.Value) { Member = member.Member },
        Result = new("""{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"Synthetic release rollback runbook"}]}}""", SpaceMcpToolCallReason.Completed)
    };

    private static DefaultHttpContext SessionContext()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers[SessionHeader] = PrivateSession;
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData(" ", "true", false)]
    [InlineData("http://collector.example.invalid:4317", null, false)]
    [InlineData("http://collector.example.invalid:4317", "false", false)]
    [InlineData("http://collector.example.invalid:4317", "invalid-flag", false)]
    [InlineData("http://collector.example.invalid:4317", "true", true)]
    public void ToolOutcomesRequireCollectorAndExplicitOptIn(string? collector, string? enabled, bool expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = collector,
            [SpaceMcpTelemetry.ExportToolOutcomesKey] = enabled,
        }).Build();
        var services = new ServiceCollection();
        SpaceMcpTelemetry.AddCloudTelemetry(services, configuration);
        using var provider = services.BuildServiceProvider();

        Assert.Equal(expected, provider.GetRequiredService<SpaceMcpTelemetry>().Enabled);
        if (string.IsNullOrWhiteSpace(collector))
        {
            Assert.Null(provider.GetService<TracerProvider>());
            Assert.Null(provider.GetService<MeterProvider>());
        }
    }

    [Fact]
    public async Task SessionGateAndToolOutcomesEmitOnlyAllowlistedFieldsAndPreserveResponses()
    {
        using var signals = new RecordedSignals();
        var firstUser = Principal("synthetic-client");
        var secondUser = Principal("synthetic-client");
        var unspecifiedApp = Principal(null);
        var grain = new TestGrain
        {
            Binding = new(firstUser.ConsumerIdentity.Value, firstUser.SpaceId.Value),
            Result = new("""{"jsonrpc":"2.0","id":"private-rpc-id","result":{"content":[{"type":"text","text":"private-output"}]}}""",
                SpaceMcpToolCallReason.Completed, "trusted-server", new string('a', 64)),
        };

        var disabled = await Submit(Dispatcher(grain, enabled: false), firstUser);
        Assert.Equal((200, grain.Result.Response), disabled);
        Assert.Empty(signals.Spans);
        Assert.Empty(signals.Measurements);
        Assert.Equal(1, grain.LegacyCalls);

        Assert.Equal(disabled, await Submit(Dispatcher(grain), firstUser));
        Assert.Equal((404, ""), await Submit(Dispatcher(grain), secondUser));
        Assert.Equal((400, ""), await Submit(Dispatcher(grain), unspecifiedApp, session: null));
        Assert.Equal(1, grain.ObservedCalls);

        grain.Result = new("""{"jsonrpc":"2.0","id":"private-rpc-id","error":{"code":-32000,"message":"Server unavailable."}}""",
            SpaceMcpToolCallReason.GrantUnavailable, "trusted-server", new string('a', 64));
        Assert.Equal((200, grain.Result.Response), await Submit(Dispatcher(grain), firstUser));

        grain.Result = new("""{"jsonrpc":"2.0","id":"private-rpc-id","error":{"code":-32001,"message":"private-backend-error"}}""",
            SpaceMcpToolCallReason.BackendError, "trusted-server", new string('a', 64));
        Assert.Equal((200, grain.Result.Response), await Submit(Dispatcher(grain), firstUser));

        grain.DispatchFault = new InvalidOperationException("private-exception-text");
        Assert.Equal((500, ""), await Submit(Dispatcher(grain), firstUser));
        // The observed grain dispatch is never retried on the original RPC after a fault.
        Assert.Equal(1, grain.LegacyCalls);
        Assert.Equal(4, grain.ObservedCalls);

        Assert.Equal(["completed", "session_mismatch", "session_required", "grant_unavailable", "backend_error", "internal_error"],
            signals.Spans.Select(span => span[SpaceMcpTelemetry.ReasonKey]));
        Assert.Equal(firstUser.Owner.Value.ToString("D"), signals.Spans[0]["korat.caller.user.id"]);
        Assert.Equal(secondUser.Owner.Value.ToString("D"), signals.Spans[1]["korat.caller.user.id"]);
        Assert.Equal(firstUser.ConsumerIdentity.Value, signals.Spans[0]["korat.caller.consumer.id"]);
        Assert.Equal(secondUser.ConsumerIdentity.Value, signals.Spans[1]["korat.caller.consumer.id"]);
        Assert.Equal("synthetic-client", signals.Spans[0]["korat.application.id"]);
        Assert.Equal("unknown", signals.Spans[2]["korat.application.id"]);
        Assert.Equal("unknown", signals.Spans[1]["mcp.server.id"]);
        Assert.Equal("unknown", signals.Spans[1]["mcp.tool.id"]);

        foreach (var span in signals.Spans)
        {
            Assert.Equal("unknown", span["korat.upstream.identity"]);
            Assert.Equal(new[]
            {
                "korat.application.id", "korat.caller.consumer.id", "korat.caller.user.id", "korat.outcome",
                "korat.reason", "korat.space.id", "korat.upstream.identity", "mcp.server.id", "mcp.tool.id",
            }, span.Keys.Order(StringComparer.Ordinal));
            Assert.DoesNotContain(span.Values, value => value?.ToString()?.Contains("private-", StringComparison.Ordinal) == true);
        }

        Assert.Equal(signals.Spans.Count * 2, signals.Measurements.Count);
        foreach (var (instrument, value, tags) in signals.Measurements)
        {
            var tag = Assert.Single(tags);
            Assert.Equal(SpaceMcpTelemetry.OutcomeKey, tag.Key);
            Assert.Contains((string)tag.Value!, new[] { "succeeded", "denied", "failed" });
            if (instrument == SpaceMcpTelemetry.CallsName)
                Assert.Equal(1, value);
            else
            {
                Assert.Equal(SpaceMcpTelemetry.DurationName, instrument);
                Assert.True(value >= 0);
            }
        }
    }

    [Theory]
    [InlineData("tools/call")]
    [InlineData("tools/list")]
    [InlineData("initialize")]
    public async Task HubThatIsAskedToStop_EndsTheAnswersThatStillWait(string method)
    {
        var user = Principal("fixture");
        var answer = new TaskCompletionSource<string>();
        var grain = new TestGrain
        {
            Binding = new(user.ConsumerIdentity.Value, user.SpaceId.Value),
            Registration = answer, BeforeDispatch = () => answer.Task,
        };
        using var stopping = new CancellationTokenSource();
        var dispatcher = Dispatcher(grain, hubStopping: stopping.Token);
        var request = RequestJson.Replace("tools/call", method);
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers[SessionHeader] = PrivateSession;
        var waiting = method == "initialize"
            ? dispatcher.HandleInitializeAsync(ctx, user, JsonRpcMessage.Parse(request), request, default)
            : dispatcher.HandleSessionPostAsync(ctx, user, JsonRpcMessage.Parse(request), request, default);
        Assert.False(waiting.IsCompleted);

        await stopping.CancelAsync();

        await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(503, ctx.Response.StatusCode);
    }

    /// <summary>
    /// The hub is asked to stop while a request is at one of the steps before and after the call. The
    /// call does not begin any more, or its result goes nowhere.
    /// </summary>
    [Theory]
    [InlineData("binding", "tools/call", false, 0)]
    [InlineData("binding", "tools/list", false, 0)]
    [InlineData("binding", "GET", false, 0)]
    [InlineData("binding", "tools/call", true, 0)]
    [InlineData("access", "tools/call", true, 0)]
    [InlineData("access", "initialize", true, 0)]
    [InlineData("admission", "tools/call", true, 1)]
    [InlineData("admission", "tools/list", true, 1)]
    [InlineData("admission", "initialize", true, 1)]
    public async Task HubThatIsAskedToStop_GivesNoResultBeforeAnythingIsSent(
        string step, string method, bool isMember, int calls)
    {
        using var stopping = new CancellationTokenSource();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> PassAsync(string at)
        {
            if (at != step || !reached.TrySetResult()) return true;
            await resume.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return true;
        }
        var member = MemberPrincipal(_ => PassAsync("access")) with
        {
            AdmitResponse = async (_, _) => await PassAsync("admission") ? new(_ => Task.FromResult(true)) : null
        };
        var user = isMember ? member : member with { Member = null };
        var grain = MemberGrain(user);
        grain.BeforeBinding = () => PassAsync("binding");
        var initialized = 0;
        grain.BeforeInitialize = () => initialized++;
        var request = RequestJson.Replace("tools/call", method);
        var ctx = SessionContext();
        ctx.Request.Headers.Accept = "text/event-stream";
        var dispatcher = Dispatcher(grain, hubStopping: stopping.Token);
        var pending = method switch
        {
            "initialize" => dispatcher.HandleInitializeAsync(ctx, user, JsonRpcMessage.Parse(request), request, default),
            "GET" => dispatcher.HandleSessionGetAsync(ctx, user, default),
            _ => dispatcher.HandleSessionPostAsync(ctx, user, JsonRpcMessage.Parse(request), request, default),
        };
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await stopping.CancelAsync();
        resume.SetResult();
        await pending;

        Assert.Equal((503, 0L, false),
            (ctx.Response.StatusCode, ctx.Response.Body.Length, ctx.Response.Headers.ContainsKey(SessionHeader)));
        Assert.Equal(calls, initialized + grain.LegacyCalls + grain.ObservedCalls);
        Assert.Equal(initialized, grain.Terminations);
    }

    [Theory]
    [InlineData("tools/call")]
    [InlineData("initialize")]
    public async Task HubThatIsAskedToStop_FinishesAnAnswerThatIsOnItsWay(string method)
    {
        using var stopping = new CancellationTokenSource();
        var member = MemberPrincipal(_ => Task.FromResult(true));
        var grain = MemberGrain(member);
        var request = RequestJson.Replace("tools/call", method);
        var ctx = SessionContext();
        await using var stream = new HeldResponseStream(fail: false);
        ctx.Response.Body = stream;
        var dispatcher = Dispatcher(grain, hubStopping: stopping.Token);
        var writing = method == "initialize"
            ? dispatcher.HandleInitializeAsync(ctx, member, JsonRpcMessage.Parse(request), request, default)
            : dispatcher.HandleSessionPostAsync(ctx, member, JsonRpcMessage.Parse(request), request, default);
        await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await stopping.CancelAsync();
        stream.Release.SetResult();
        await writing;

        Assert.Equal(200, ctx.Response.StatusCode);
        Assert.Equal(method == "initialize", ctx.Response.Headers.ContainsKey(SessionHeader));
        using var sent = JsonDocument.Parse(stream.ToArray());
        Assert.True(sent.RootElement.TryGetProperty("result", out _));
        Assert.Equal(0, grain.Terminations);
    }

    [Fact]
    public async Task ThrowingTelemetryListenerLeavesOneSuccessfulDispatch()
    {
        var user = Principal("synthetic-client");
        var grain = new TestGrain
        {
            Binding = new(user.ConsumerIdentity.Value, user.SpaceId.Value),
            Result = new("""{"jsonrpc":"2.0","id":"private-rpc-id","result":{}}""", SpaceMcpToolCallReason.Completed),
        };
        using var listener = new MeterListener
        {
            InstrumentPublished = (meter, observer) =>
            {
                if (meter.Name == SpaceMcpTelemetry.CallsName)
                    observer.EnableMeasurementEvents(meter);
            },
        };
        var listenerCalls = 0;
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            listenerCalls++;
            throw new InvalidOperationException("synthetic listener fault");
        });
        listener.Start();

        Assert.Equal((200, grain.Result.Response), await Submit(Dispatcher(grain), user));
        Assert.Equal(1, listenerCalls);
        Assert.Equal(1, grain.ObservedCalls);
        Assert.Equal(0, grain.LegacyCalls);
    }

    [Fact]
    public void ToolOutcomeRoundTripsThroughOrleansSerialization()
    {
        var services = new ServiceCollection();
        services.AddSerializer(builder => builder.AddAssembly(typeof(SpaceMcpToolCallResult).Assembly));
        using var provider = services.BuildServiceProvider();
        var serializer = provider.GetRequiredService<Serializer<SpaceMcpToolCallResult>>();
        var result = new SpaceMcpToolCallResult("""{"id":1,"result":{}}""",
            SpaceMcpToolCallReason.Completed, "synthetic-server", "synthetic-tool-id");

        Assert.Equal(result, serializer.Deserialize(serializer.SerializeToArray(result)));
    }

    [Fact]
    public void LegacyRelayHasNoMetricDimensionsOrRawToolAndDirectionFields()
    {
        using var signals = new RecordedSignals(KoratTelemetry.SourceName);

        new OpenTelemetryToolCallSink().Record(new("space", "server", "private-tool", "private-direction"));

        var metric = Assert.Single(signals.Measurements);
        Assert.Equal("korat.mcp.tool_calls", metric.Instrument);
        Assert.Equal(1, metric.Value);
        Assert.Empty(metric.Tags);
        var span = Assert.Single(signals.Spans);
        Assert.Equal(new[] { "korat.relay.direction", "korat.space.id", "mcp.server.id" },
            span.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("unknown", span["korat.relay.direction"]);
    }

    [Fact]
    public async Task StaleResolvedToolWithNoActiveGrantIsDeniedBeforeBackendAdmission()
    {
        var caller = Principal("synthetic-client");
        var server = new McpServer { Id = McpServerId.New(), SpaceId = caller.SpaceId };
        var grantQueries = 0;
        var repository = Stub<IMetadataRepository>((method, args) => method.Name switch
        {
            nameof(IMetadataRepository.GetMcpServerAsync) => Task.FromResult<McpServer?>(server),
            nameof(IMetadataRepository.GetActiveGrantAsync) => MissingGrant(args!),
            _ => throw new NotSupportedException(method.Name),
        });
        var grain = InitializedGrain(caller, repository);
        Catalog(grain).SetGranted(server.Id.Value, "runbooks", "Synthetic",
            [new("runbooks__read", "read", "runbooks", null, null)], new(GrantId.New(), McpServerDefinition.Digest(server)));

        var result = await grain.DispatchToolCallAsync(RequestJson);

        Assert.Equal(1, grantQueries);
        Assert.Equal(SpaceMcpToolCallReason.GrantUnavailable, result.Reason);
        Assert.Equal(server.Id.Value, result.ServerId);
        Assert.Equal("3316348dbadfb7b11c7c2ea235949419e23f9fa898ad2c198f999617912a9925", result.ToolId);
        Assert.Equal(JsonRpcMessage.Error(JsonRpcMessage.Parse(RequestJson).Id, -32000, "Server unavailable."), result.Response);
        Assert.False(Catalog(grain).HasGrantedServer(server.Id.Value));

        Task<Grant?> MissingGrant(object?[] args)
        {
            Assert.Equal(caller.SpaceId, args[0]);
            Assert.Equal(caller.ConsumerIdentity, args[1]);
            Assert.Equal(server.Id, args[2]);
            grantQueries++;
            return Task.FromResult<Grant?>(null);
        }
    }

    [Theory]
    [InlineData(true, KoratErrorCode.AccessDenied, SpaceMcpToolCallReason.GrantUnavailable)]
    [InlineData(false, KoratErrorCode.AccessDenied, SpaceMcpToolCallReason.GrantUnavailable)]
    [InlineData(false, KoratErrorCode.ServerUnavailable, SpaceMcpToolCallReason.BackendUnavailable)]
    public async Task LazyAdmissionKeepsAuthorizationOutcomeAfterInitialGrantCheck(
        bool pending, KoratErrorCode denial, SpaceMcpToolCallReason expected)
    {
        var caller = Principal("synthetic-client");
        var server = new McpServer { Id = McpServerId.New(), SpaceId = caller.SpaceId };
        var grantReads = 0;
        var grant = new Grant
        {
            Id = GrantId.New(), SpaceId = caller.SpaceId, ConsumerId = caller.ConsumerIdentity,
            McpServerId = server.Id, ApprovedDefinitionDigest = McpServerDefinition.Digest(server)
        };
        var repository = Stub<IMetadataRepository>((method, _) => method.Name switch
        {
            nameof(IMetadataRepository.GetMcpServerAsync) => Task.FromResult<McpServer?>(server),
            nameof(IMetadataRepository.GetActiveGrantAsync) => ReadGrant(),
            _ => throw new NotSupportedException(method.Name),
        });
        AdmissionResult admissionResult = pending
            ? new AdmissionResult.Pending(AccessRequestId.New())
            : new AdmissionResult.Denied(KoratError.Message(denial));
        var admissionCalls = 0;
        var admission = Stub<ISessionAdmission>((method, args) =>
        {
            Assert.Equal(nameof(ISessionAdmission.AdmitAsync), method.Name);
            Assert.Equal(server.Id, args![0]);
            var principal = Assert.IsType<ConsumerPrincipal>(args[1]);
            Assert.Equal(caller.ConsumerIdentity, principal.ConsumerId);
            Assert.Equal(grant.Id, principal.ExpectedGrantId);
            Assert.Equal(1, grantReads);
            admissionCalls++;
            return Task.FromResult(admissionResult);
        });
        // Lazy open needs the same active delivery registration as a real owner session.
        await using var routing = MemberCatalogTests.OpeningRoutingTable();
        var grain = MemberCatalogTests.OpeningFixture(null, "telemetry-owner", routing, _ => Task.CompletedTask,
            admission, cluster: MemberCatalogTests.EmptyOwnerCluster(), repository: repository);
        await grain.InitializeAsync(new(caller.ConsumerIdentity, caller.SpaceId, caller.Owner), "{}")
            .WaitAsync(TimeSpan.FromSeconds(10));
        Catalog(grain).SetGranted(server.Id.Value, "runbooks", "Synthetic",
            [new("runbooks__read", "read", "runbooks", null, null)], new(grant.Id, grant.ApprovedDefinitionDigest));

        var result = await grain.DispatchToolCallAsync(RequestJson);

        Assert.Equal(1, admissionCalls);
        Assert.Equal(expected, result.Reason);
        Assert.Equal(JsonRpcMessage.Error(JsonRpcMessage.Parse(RequestJson).Id, -32000, "Server unavailable."), result.Response);

        Task<Grant?> ReadGrant()
        {
            grantReads++;
            return Task.FromResult<Grant?>(grant);
        }
    }

    [Fact]
    public async Task DuplicateToolFieldReturnsTheSameRpcErrorWithTelemetryEnabled()
    {
        const string duplicate = """
            {"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"one","name":"two"}}
            """;
        var caller = Principal("synthetic-client");
        var grain = InitializedGrain(caller);
        using var signals = new RecordedSignals();

        var ordinary = await Submit(Dispatcher(grain, enabled: false), caller, request: duplicate);
        var observed = await Submit(Dispatcher(grain), caller, request: duplicate);

        Assert.Equal((200, JsonRpcMessage.Error(JsonRpcMessage.Parse(duplicate).Id, -32603, "internal error")), ordinary);
        Assert.Equal(ordinary, observed);
        Assert.Equal("failed", Assert.Single(signals.Spans)[SpaceMcpTelemetry.OutcomeKey]);
    }

    [Theory]
    [InlineData("""{"id":"backend","result":{"content":[]}}""", SpaceMcpToolCallReason.Completed)]
    [InlineData("""{"id":"backend","result":{"isError":true,"content":[{"type":"text","text":"private-result"}]}}""", SpaceMcpToolCallReason.BackendError)]
    [InlineData("""{"id":"backend","error":{"code":-32001,"message":"private-error","data":{"message":"private-data"}}}""", SpaceMcpToolCallReason.BackendError)]
    [InlineData("""{"id":"backend","result":[] }""", SpaceMcpToolCallReason.MalformedBackendResponse)]
    [InlineData("""{"id":"backend","result":{}}""", SpaceMcpToolCallReason.MalformedBackendResponse)]
    [InlineData("""{"id":"backend","result":{"content":"invalid"}}""", SpaceMcpToolCallReason.MalformedBackendResponse)]
    [InlineData("""{"id":"backend","result":{"content":[],"isError":"true"}}""", SpaceMcpToolCallReason.MalformedBackendResponse)]
    [InlineData("""{"id":"backend","result":{"content":[],"isError":null}}""", SpaceMcpToolCallReason.MalformedBackendResponse)]
    [InlineData("""{"id":"backend","result":{"content":[null,42]}}""", SpaceMcpToolCallReason.MalformedBackendResponse)]
    [InlineData("""{"id":"backend","result":{"content":[{}],"isError":true}}""", SpaceMcpToolCallReason.MalformedBackendResponse)]
    [InlineData("""{"id":"backend","result":{"content":[],"structuredContent":{"status":"ok"},"isError":false}}""", SpaceMcpToolCallReason.Completed)]
    public void BackendStatusDoesNotAlterTheReframedResult(string json, SpaceMcpToolCallReason expected)
    {
        var msg = JsonRpcMessage.Parse(RequestJson);
        var (response, reason) = SpaceMcpAggregatorGrain.ReframeToolResponse(msg, "server", JsonRpcMessage.Parse(json));

        Assert.Equal(expected, reason);
        var actual = System.Text.Json.Nodes.JsonNode.Parse(response)!;
        Assert.Equal("2.0", actual["jsonrpc"]!.GetValue<string>());
        Assert.Equal("private-rpc-id", actual["id"]!.GetValue<string>());
        var backend = System.Text.Json.Nodes.JsonNode.Parse(json)!;
        if (backend["result"] is System.Text.Json.Nodes.JsonArray)
        {
            Assert.Equal(JsonRpcMessage.Error(msg.Id, -32603, "malformed backend response"), response);
        }
        else
        {
            Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(backend["result"], actual["result"]));
            Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(backend["error"], actual["error"]));
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_initialized")]
    private static extern ref bool Initialized(SpaceMcpAggregatorGrain grain);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_spaceId")]
    private static extern ref SpaceId Space(SpaceMcpAggregatorGrain grain);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_consumerIdentity")]
    private static extern ref ConsumerId Consumer(SpaceMcpAggregatorGrain grain);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_catalog")]
    private static extern ref AggregateCatalog Catalog(SpaceMcpAggregatorGrain grain);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_binding")]
    private static extern ref SpaceMcpBinding? Binding(SpaceMcpAggregatorGrain grain);

    private static SpaceMcpAggregatorGrain InitializedGrain(
        SpaceMcpPrincipal caller, IMetadataRepository? repository = null)
    {
        // Seed only session-local state. No silo, relay session or upstream is started.
        var grain = new SpaceMcpAggregatorGrain(null!, null!, null!, repository!, null!, null!,
            NullLogger<SpaceMcpAggregatorGrain>.Instance);
        Initialized(grain) = true;
        Space(grain) = caller.SpaceId;
        Consumer(grain) = caller.ConsumerIdentity;
        Binding(grain) = new(caller.ConsumerIdentity.Value, caller.SpaceId.Value);
        return grain;
    }

    private static SpaceMcpPrincipal Principal(string? client)
    {
        var space = SpaceId.New();
        var user = new UserId(Guid.NewGuid());
        return new(user, space, SpaceMcpConsumerIdentity.DeriveOAuth(client ?? "fixture", user, space))
        {
            ApplicationId = client,
        };
    }

    private static SpaceMcpDispatcher Dispatcher(
        ISpaceMcpAggregatorGrain grain, bool enabled = true, CancellationToken hubStopping = default) => new(
        null!, null!, null!, Stub<IClusterClient>((method, _) =>
            method.Name == nameof(IClusterClient.GetGrain) ? grain : throw new NotSupportedException(method.Name)),
        new SpaceMcpOptions(), null!, null!, NullLogger<SpaceMcpDispatcher>.Instance, new(enabled),
        Stub<IHostApplicationLifetime>((_, _) => hubStopping));

    private static async Task<(int Status, string Body)> Submit(
        SpaceMcpDispatcher dispatcher, SpaceMcpPrincipal user, string? session = PrivateSession, string request = RequestJson)
    {
        var ctx = new DefaultHttpContext();
        if (session is not null)
            ctx.Request.Headers[SessionHeader] = session;
        using var body = new MemoryStream();
        ctx.Response.Body = body;
        await dispatcher.HandleSessionPostAsync(ctx, user, JsonRpcMessage.Parse(request), request, CancellationToken.None);
        return (ctx.Response.StatusCode, Encoding.UTF8.GetString(body.ToArray()));
    }

    private static T Stub<T>(Func<MethodInfo, object?[]?, object?> invoke) where T : class
    {
        var stub = DispatchProxy.Create<T, InterfaceStub>();
        ((InterfaceStub)(object)stub).Handler = invoke;
        return stub;
    }

    public class InterfaceStub : DispatchProxy
    {
        internal Func<MethodInfo, object?[]?, object?> Handler { get; set; } = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!, args);
    }

    private sealed class TestGrain : ISpaceMcpAggregatorGrain
    {
        public SpaceMcpBinding? Binding { get; set; }
        public SpaceMcpToolCallResult Result { get; set; } = null!;
        public Exception? DispatchFault { get; set; }
        public Func<Task>? BeforeDispatch { get; set; }
        public Action? BeforeInitialize { get; set; }
        public Action? BeforeTerminate { get; set; }
        public int Terminations { get; private set; }
        public int LegacyCalls { get; private set; }
        public int ObservedCalls { get; private set; }

        public Action? OnBinding { get; set; }
        public Task<MemberToolWorkerStamp?> ReadMemberToolWitnessAsync(MemberToolWitnessKey key,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MemberToolWorkerStamp?> ReadMemberActionWorkerAsync(MemberToolWitnessKey key,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Func<Task>? BeforeBinding { get; set; }
        public async Task<SpaceMcpBinding?> GetBindingAsync()
        {
            OnBinding?.Invoke();
            if (BeforeBinding is not null) await BeforeBinding();
            return Binding;
        }

        public async Task<string?> DispatchAsync(string jsonRpc)
        {
            LegacyCalls++;
            if (BeforeDispatch is not null) await BeforeDispatch();
            return Result.Response;
        }

        public async Task<MemberToolDispatch> DispatchMemberToolCallAsync(string jsonRpc, CancellationToken ct) =>
            MemberToolDispatch.FromOrdinary(await DispatchToolCallAsync(jsonRpc));

        public async Task<SpaceMcpToolCallResult> DispatchToolCallAsync(string jsonRpc)
        {
            ObservedCalls++;
            if (BeforeDispatch is not null) await BeforeDispatch();
            if (DispatchFault is { } fault) throw fault;
            return Result;
        }

        public TaskCompletionSource<string>? Registration { get; set; }
        public CancellationToken RegistrationToken { get; private set; }
        public Task<string> InitializeMemberAsync(SpaceMcpSessionContext ctx, MemberServicePin member, string json,
            CancellationToken cancellationToken = default)
        {
            RegistrationToken = cancellationToken;
            BeforeInitialize?.Invoke();
            return Registration?.Task ?? Task.FromResult("{}");
        }
        public Task<string> InitializeAsync(SpaceMcpSessionContext ctx, string json) =>
            Registration?.Task ?? throw new NotSupportedException();
        public Task<long> NextListChangedAsync(long knownCursor) => throw new NotSupportedException();
        public Task<SpaceMcpNotifications> NextNotificationsAsync(long knownCursor, CancellationToken ct) =>
            throw new NotSupportedException();
        public TaskCompletionSource CompletedTermination { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<bool> TerminateMemberAsync(MemberServicePin expected)
        {
            BeforeTerminate?.Invoke();
            if (Binding?.Member != expected) return Task.FromResult(false);
            Terminations++;
            CompletedTermination.TrySetResult();
            return Task.FromResult(true);
        }
        public Task TerminateAsync() { Terminations++; return Task.CompletedTask; }
        public Task OnDeliveryAsync(string sessionId, byte[] payload, uint enc, string? reason) =>
            throw new NotSupportedException();
    }

    private sealed class RecordedSignals : IDisposable
    {
        public List<Dictionary<string, object?>> Spans { get; } = [];
        public List<(string Instrument, double Value, KeyValuePair<string, object?>[] Tags)> Measurements { get; } = [];
        private readonly ActivityListener _activities;
        private readonly MeterListener _meters;

        public RecordedSignals(string sourceName = SpaceMcpTelemetry.SourceName)
        {
            _activities = new ActivityListener
            {
                ShouldListenTo = source => source.Name == sourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = span =>
                {
                    Spans.Add(span.TagObjects.ToDictionary());
                },
            };
            ActivitySource.AddActivityListener(_activities);

            _meters = new MeterListener
            {
                InstrumentPublished = (metric, listener) =>
                {
                    if (metric.Meter.Name == sourceName)
                        listener.EnableMeasurementEvents(metric);
                },
            };
            _meters.SetMeasurementEventCallback<long>((metric, value, tags, _) => Measurements.Add((metric.Name, value, tags.ToArray())));
            _meters.SetMeasurementEventCallback<double>((metric, value, tags, _) => Measurements.Add((metric.Name, value, tags.ToArray())));
            _meters.Start();
        }

        public void Dispose()
        {
            _meters.Dispose();
            _activities.Dispose();
        }
    }
}
