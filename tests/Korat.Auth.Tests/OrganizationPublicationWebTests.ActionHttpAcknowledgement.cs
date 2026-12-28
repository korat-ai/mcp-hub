using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics.Metrics;
using System.Text.Json.Nodes;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using ResponseHistory = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.ResponseHistory;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public Task RegisteredActionHttpLostConfirmationNeverRepeatsSourceOrBody(
        bool telemetry, bool afterUpdate, bool transient)
    {
        var fault = new ActionHttpConfirmationFault();
        var requestFinished = NewStopSignal();
        return WithActionHttpEntryAsync(telemetry, async entry =>
        {
            var baseline = Assert.Single(await entry.WritesAsync());
            Assert.NotNull(baseline.ConfirmedAt);
            fault.Arm(entry);
            var error = transient ? TransientReceiverFailure() : (Exception)new IOException("Synthetic loss of confirmation.");
            fault.Interrupt = (number, _, _) =>
            {
                if (number == 1) throw error;
                return Task.CompletedTask;
            };
            fault.AfterUpdate = afterUpdate;

            var reply = await entry.SendAsync();
            // Reading the body need not synchronize with the server's final
            // confirmation. Keep the fault armed until the handler has left.
            await requestFinished.Task.WaitAsync(entry.Token);
            fault.Disarm();
            var confirmed = afterUpdate || transient;
            var observation = await AssertHttpConfirmationHistoryAsync(entry, baseline, reply,
                confirmed, "returned");

            var attempts = fault.Attempts.ToArray();
            Assert.Equal(transient ? 2 : 1, attempts.Length);
            Assert.All(attempts, item => Assert.Contains(observation.Write.AttemptId, item.Parameters));
            if (transient)
            {
                // Both attempts carry exactly the same identity and observed return.
                Assert.NotSame(attempts[0].Context, attempts[1].Context);
                Assert.Equal(attempts[0].Parameters, attempts[1].Parameters);
            }
            Assert.Equal(afterUpdate ? transient ? new[] { 1, 0 } : new[] { 1 } :
                transient ? new[] { 1 } : Array.Empty<int>(), fault.UpdatedRows.ToArray());
            await AssertRecoveryRetainsHttpConfirmationAsync(entry, observation, confirmed);
        }, readerObserver: fault, beforeReaderEntry: app => app.Use(async (context, next) =>
        {
            var marked = context.Request.Headers[ActionHttpOutputProbe.Header] == "true";
            try { await next(context); }
            finally { if (marked) requestFinished.TrySetResult(); }
        }));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task RegisteredActionHttpDelayedReturnConfirmationKeepsExactOutstandingWrite(bool telemetry, bool timeOut)
    {
        var fault = new ActionHttpConfirmationFault();
        var entered = NewStopSignal();
        var release = NewStopSignal();
        var expired = NewStopSignal();
        var requestFinished = NewStopSignal();
        var capture = new AsyncLocal<bool>();
        return WithActionHttpEntryAsync(telemetry, async entry =>
        {
            var baseline = Assert.Single(await entry.WritesAsync());
            var measurements = new ConcurrentQueue<(string Instrument, double Value, KeyValuePair<string, object?>[] Tags)>();
            var beforeConfirmation = measurements.ToArray();
            using var listener = new MeterListener
            {
                InstrumentPublished = (instrument, observer) =>
                {
                    if (instrument.Meter.Name == SpaceMcpTelemetry.SourceName)
                        observer.EnableMeasurementEvents(instrument);
                },
            };
            listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                if (capture.Value) measurements.Enqueue((instrument.Name, value, tags.ToArray()));
            });
            listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            {
                if (capture.Value) measurements.Enqueue((instrument.Name, value, tags.ToArray()));
            });
            listener.Start();
            fault.Arm(entry);
            fault.Interrupt = async (_, _, token) =>
            {
                beforeConfirmation = measurements.ToArray();
                entered.TrySetResult();
                try { await release.Task.WaitAsync(token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    expired.TrySetResult();
                    throw;
                }
            };
            var pending = entry.SendAsync();
            MemberResponseWrite? held = null;
            try
            {
                await entered.Task.WaitAsync(entry.Token);
                Assert.Equal(telemetry ? new[] { SpaceMcpTelemetry.CallsName, SpaceMcpTelemetry.DurationName } : [],
                    beforeConfirmation.Select(item => item.Instrument));
                // A writer return precedes this interceptor. Its acknowledgement
                // is independently unresolved while another provider reads the row.
                var selected = Assert.Single(entry.Selected);
                Assert.Equal(selected.Bytes.ToByteArray(), Assert.Single(entry.Output.Offered));
                Assert.Equal(selected.Bytes.ToByteArray(), Assert.Single(entry.Output.Returned));
                var writes = await entry.WritesAsync();
                Assert.Equal(2, writes.Length);
                held = Assert.Single(writes.Where(w => w.AttemptId != baseline.AttemptId));
                Assert.Null(held.ConfirmedAt);
                await using var db = Database(entry.Writer);
                var output = await db.Set<MemberActionOutput>().AsNoTracking()
                    .SingleAsync(o => o.AttemptId == selected.Source.Dispatch.AttemptId && o.Stage == "http", entry.Token);
                Assert.Equal(held.AttemptId, output.ReservationId);
                Assert.Equal(selected.Digest, output.Digest);
                Assert.Equal("returned", output.State);
                var attempt = Assert.Single(fault.Attempts);
                Assert.Contains(held.AttemptId, attempt.Parameters);
                Assert.Empty(fault.UpdatedRows);
                if (timeOut) await expired.Task.WaitAsync(entry.Token);
                else
                {
                    // Independent account, same service. The held confirmation
                    // must neither retry the source nor hold her own request open.
                    await entry.AssertPeerAsync();
                    Assert.False(expired.Task.IsCompleted);
                }
            }
            finally { release.TrySetResult(); }

            var reply = await pending.WaitAsync(entry.Token);
            await requestFinished.Task.WaitAsync(entry.Token);
            fault.Disarm();
            var recorded = measurements.ToArray();
            Assert.Equal(telemetry
                ? new[] { SpaceMcpTelemetry.CallsName, SpaceMcpTelemetry.DurationName, SpaceMcpTelemetry.MemberResponsesName }
                : [], recorded.Select(item => item.Instrument));
            if (telemetry)
            {
                Assert.Equal(1, recorded[0].Value);
                Assert.True(recorded[1].Value >= 0);
                Assert.Equal(new KeyValuePair<string, object?>(SpaceMcpTelemetry.OutcomeKey, "succeeded"),
                    Assert.Single(recorded[0].Tags));
                Assert.Equal(recorded[0].Tags, recorded[1].Tags);
                Assert.Equal(1, recorded[2].Value);
                Assert.Equal(new KeyValuePair<string, object?>[]
                {
                    new(SpaceMcpTelemetry.DispatchReasonKey, "completed"),
                    new(SpaceMcpTelemetry.ResponseKey, timeOut ? "write_returned_confirmation_unknown" : "write_returned_confirmed"),
                }, recorded[2].Tags.OrderBy(tag => tag.Key, StringComparer.Ordinal));
            }
            var observation = await AssertHttpConfirmationHistoryAsync(entry, baseline, reply, !timeOut, "returned");
            Assert.Equal(Assert.IsType<MemberResponseWrite>(held).AttemptId, observation.Write.AttemptId);
            Assert.Single(fault.Attempts);
            Assert.Equal(timeOut ? Array.Empty<int>() : new[] { 1 }, fault.UpdatedRows.ToArray());
            Assert.Equal(timeOut, expired.Task.IsCompleted);
            await AssertRecoveryRetainsHttpConfirmationAsync(entry, observation, !timeOut);
        }, readerObserver: fault, beforeReaderEntry: app => app.Use(async (context, next) =>
        {
            // Metrics have no request identity tags. Capture only the marked HTTP
            // request's execution context, excluding the peer and concurrent tests.
            if (context.Request.Headers[ActionHttpOutputProbe.Header] != "true")
            {
                await next(context);
                return;
            }
            capture.Value = true;
            try { await next(context); }
            finally
            {
                capture.Value = false;
                requestFinished.TrySetResult();
            }
        }));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task RegisteredActionHttpLosesBothReturnProgressAcknowledgementsWithoutInventingConfirmation(
        bool telemetry, bool afterUpdate)
    {
        var fault = new ActionHttpConfirmationFault { ProgressState = "returned" };
        return WithActionHttpEntryAsync(telemetry, async entry =>
        {
            var baseline = Assert.Single(await entry.WritesAsync());
            fault.Arm(entry);
            // Progress has its own bounded retry rule. Lose both replies,
            // including the zero-row retry after an already committed update.
            fault.AfterUpdate = afterUpdate;
            fault.Interrupt = (_, _, _) => throw new IOException("Synthetic loss of HTTP return progress.");
            var reply = await entry.SendAsync();
            fault.Disarm();
            var observation = await AssertHttpConfirmationHistoryAsync(entry, baseline, reply,
                confirmed: false, outputState: afterUpdate ? "returned" : "invoked");
            Assert.Equal(2, fault.Attempts.Count);
            Assert.NotSame(fault.Attempts.First().Context, fault.Attempts.Last().Context);
            Assert.All(fault.Attempts, attempt =>
            {
                Assert.Contains(observation.Write.AttemptId, attempt.Parameters);
                Assert.Contains(observation.Attempt, attempt.Parameters);
                Assert.Contains(observation.Digest, attempt.Parameters);
            });
            Assert.Equal(afterUpdate ? new[] { 1, 0 } : Array.Empty<int>(), fault.UpdatedRows.ToArray());
            await AssertRecoveryRetainsHttpConfirmationAsync(entry, observation, confirmed: false);
        }, readerObserver: fault);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task RegisteredActionHttpLosesBothInvocationAcknowledgements(bool telemetry, bool afterUpdate)
    {
        var fault = new ActionHttpConfirmationFault { ProgressState = "invoked" };
        return WithActionHttpEntryAsync(telemetry, async entry =>
        {
            var ct = entry.Token;
            var card = entry.Source.Card;
            var review = await ReviewActionPolicyAsync(card, card.WriterServices, ct: ct);
            var edit = new MemberActionChange(review.Basis, Guid.NewGuid(), MemberActionMode.Restricted, []);
            var baseline = Assert.Single(await entry.WritesAsync());
            fault.Arm(entry);
            fault.AfterUpdate = afterUpdate;
            fault.Interrupt = (_, _, _) => throw new IOException("Synthetic loss of HTTP invocation progress.");

            var reply = await entry.SendAsync();
            fault.Disarm();
            var observation = await AssertHttpConfirmationHistoryAsync(entry, baseline, reply,
                confirmed: false, outputState: afterUpdate ? "invoked" : "pending");
            Assert.Equal(2, fault.Attempts.Count);
            Assert.NotSame(fault.Attempts.First().Context, fault.Attempts.Last().Context);
            Assert.All(fault.Attempts, attempt =>
            {
                Assert.Contains(observation.Write.AttemptId, attempt.Parameters);
                Assert.Contains(observation.Attempt, attempt.Parameters);
                Assert.Contains(observation.Digest, attempt.Parameters);
            });
            Assert.Equal(afterUpdate ? new[] { 1, 0 } : Array.Empty<int>(), fault.UpdatedRows.ToArray());
            Assert.Equal(new[] { "invoked", "invoked" }, fault.ProgressAttempts.ToArray());
            Assert.Empty(fault.ConfirmationAttempts);

            // Even after the body has returned, missing invocation evidence
            // cannot release a pending edit barrier or erase the output debt.
            var id = observation.Write.ActivationId;
            var grant = observation.Write.GrantId;
            await using (var db = Database(entry.Writer))
            {
                Assert.Equal(!afterUpdate, await MemberActionStart.HasPendingForChangeAsync(db, id, grant, ct));
                Assert.True(await MemberActionStart.HasOutstandingForRemovalAsync(db, id, grant, ct));
            }
            if (afterUpdate)
            {
                // The committed invocation clears the edit barrier even though
                // the HTTP caller never received its acknowledgement.
                var changed = await SaveActionPolicyAsync(card, card.WriterServices, edit, ct: ct);
                Assert.False(changed.Replayed);
            }
            else
            {
                await AssertActionPolicyRejectionAsync(SharingFailure.Busy,
                    () => SaveActionPolicyAsync(card, card.WriterServices, edit, ct: ct));
            }
            await AssertRecoveryRetainsHttpConfirmationAsync(entry, observation, confirmed: false);
            await using var witness = Database(entry.Writer);
            Assert.True(await MemberActionStart.HasOutstandingForRemovalAsync(witness, id, grant, ct));
            var queue = new MemberInvalidationQueue(entry.Writer.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            var claim = Assert.IsType<MemberInvalidationProgress>(await queue.ClaimAsync(TimeSpan.FromMinutes(2), ct));
            Assert.Equal((observation.Organization, id), (claim.OrganizationId, claim.ActivationId));
            await using var scope = entry.Writer.Services.CreateAsyncScope();
            var publications = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            Assert.True(await publications.PrepareMemberInvalidationAsync(claim, ct));
            Assert.Equal(MemberInvalidationDecision.Confirmation,
                await publications.CheckMemberInvalidationAsync(claim, ct));
            Assert.Null(await witness.Set<MemberActivation>().AsNoTracking().Where(a => a.Id == id)
                .Select(a => a.InvalidationCompletedAt).SingleAsync(ct));
            var final = await entry.WritesAsync();
            Assert.Equal(2, final.Length);
            Assert.Null(Assert.Single(final.Where(w => w.AttemptId == observation.Write.AttemptId)).ConfirmedAt);
            await entry.AssertPeerAsync();
        }, readerObserver: fault);
    }

    private sealed record HttpConfirmationHistory(MemberResponseWrite Write, Guid Attempt, string Digest, Guid Organization);

    private static async Task<HttpConfirmationHistory> AssertHttpConfirmationHistoryAsync(ActionHttpEntry entry,
        MemberResponseWrite baseline, RegisteredRunbookResponse reply, bool confirmed, string outputState)
    {
        var selected = Assert.Single(entry.Selected);
        var dispatch = selected.Source.Dispatch;
        AssertRunbook((reply.Status, reply.Body));
        Assert.Empty(reply.SessionHandles);
        Assert.Equal(selected.Bytes.ToByteArray(), reply.Content);
        Assert.Equal(reply.Content, Assert.Single(entry.Output.Offered));
        Assert.Equal(reply.Content, Assert.Single(entry.Output.Returned));
        Assert.Equal(nameof(ISpaceMcpAggregatorGrain.DispatchMemberToolCallAsync), Assert.Single(entry.Dispatches));
        var original = await entry.Queue.ReadReplyAsync((int)dispatch.RequestId, false);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(selected.Source.Bytes.Span), original));
        Assert.Single(entry.Queue.OfferedReplies);
        Assert.Single(entry.Queue.ReturnedReplies);
        entry.Queue.AssertReceived(entry.Source, (int)dispatch.RequestId);
        await AssertStartedAsync(entry.Source, dispatch);
        var writes = await entry.WritesAsync();
        Assert.Equal(2, writes.Length);
        Assert.Equal(baseline.ConfirmedAt, Assert.Single(writes.Where(w => w.AttemptId == baseline.AttemptId)).ConfirmedAt);
        var write = Assert.Single(writes.Where(w => w.AttemptId != baseline.AttemptId));
        Assert.Equal(confirmed, write.ConfirmedAt.HasValue);
        Assert.NotEqual(dispatch.AttemptId, write.AttemptId);
        Assert.Equal(dispatch.Evidence.ActivationId, write.ActivationId);
        Assert.Equal(dispatch.Evidence.GrantId, write.GrantId);
        await using var db = Database(entry.Writer);
        Assert.Equal(2L, await db.Set<MemberResponseCoverage>().Where(c => c.Handle == entry.Handle)
            .Select(c => c.AttemptCount).SingleAsync(entry.Token));
        var start = await db.Set<MemberActionStart>().AsNoTracking()
            .SingleAsync(a => a.ActivationId == write.ActivationId, entry.Token);
        Assert.Equal(dispatch.AttemptId, start.AttemptId);
        Assert.NotNull(start.FinishedAt);
        var output = await db.Set<MemberActionOutput>().AsNoTracking()
            .SingleAsync(o => o.AttemptId == dispatch.AttemptId && o.Stage == "http", entry.Token);
        Assert.Equal(write.AttemptId, output.ReservationId);
        Assert.Equal(selected.Digest, output.Digest);
        Assert.Equal(outputState, output.State);
        Assert.Equal(outputState != "pending", output.InvokedAt.HasValue);
        Assert.Equal(outputState == "returned", output.FinishedAt.HasValue);
        return new(write, dispatch.AttemptId, output.Digest, start.OrganizationId);
    }

    private static async Task AssertRecoveryRetainsHttpConfirmationAsync(ActionHttpEntry entry,
        HttpConfirmationHistory history, bool confirmed)
    {
        // Withdrawal and a fresh provider cannot turn a writer return with
        // missing confirmation into a confirmed delivery or another body.
        await entry.Member.Opening.Withdraw().WaitAsync(entry.Token);
        // The notification lease observes the withdrawal independently of the POST.
        // Require its one matching close before checking for stray ordinary replies.
        await entry.Source.ExpectWorkerClosedAsync();
        var pin = entry.Member.Opening.Pin;
        var page = Assert.IsType<MemberOpeningRecovery.Page>(await new MemberOpeningRecovery(
            entry.Writer.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>())
            .ReadAsync(history.Organization, pin.ActivationId, pin.GrantId, ct: entry.Token));
        var opened = Assert.Single(page.Items.Where(item => item.Handle == entry.Handle));
        Assert.Equal(confirmed ? ResponseHistory.AllReturned : ResponseHistory.Pending, opened.ResponseWrites);
        var writes = await entry.WritesAsync();
        Assert.Equal(2, writes.Length);
        Assert.Equal(history.Write.ConfirmedAt, Assert.Single(writes.Where(w => w.AttemptId == history.Write.AttemptId)).ConfirmedAt);
        var denied = await entry.SendAsync();
        Assert.Equal((404, 0, 0), denied.Summary);
        Assert.Equal(1, entry.Output.Offered.Count);
        Assert.Equal(1, entry.Output.Returned.Count);
        Assert.Single(entry.Dispatches);
        await entry.AssertPeerAsync();
    }

    private sealed class ActionHttpConfirmationFault : DbCommandInterceptor
    {
        private ActionHttpEntry? target;
        internal string? ProgressState { get; init; }
        internal bool AfterUpdate { get; set; }
        internal Func<int, DbCommand, CancellationToken, Task>? Interrupt { get; set; }
        internal sealed record Attempt(KoratDbContext Context, object?[] Parameters);
        internal ConcurrentQueue<Attempt> Attempts { get; } = new();
        internal ConcurrentQueue<int> UpdatedRows { get; } = new();
        internal ConcurrentQueue<string> ProgressAttempts { get; } = new();
        internal ConcurrentQueue<KoratDbContext> ConfirmationAttempts { get; } = new();

        internal void Arm(ActionHttpEntry entry) => target = entry;
        internal void Disarm() => target = null;

        private string? HttpProgress(DbCommand command)
        {
            // The source and transformed HTTP receipts bind different
            // digests. The first parameter selects the requested transition.
            if (target is not { } entry ||
                !command.CommandText.StartsWith("UPDATE \"MemberActionOutputs\"", StringComparison.Ordinal) ||
                !entry.Selected.TryPeek(out var mapped)) return null;
            var parameters = command.Parameters.Cast<DbParameter>().ToArray();
            return parameters.Any(p => Equals(p.Value, mapped.Digest))
                ? parameters.FirstOrDefault()?.Value as string : null;
        }

        private bool IsConfirmation(DbCommand command) =>
            target is { } entry &&
            command.CommandText.StartsWith("UPDATE \"MemberResponseWrites\"", StringComparison.Ordinal) &&
            command.Parameters.Cast<DbParameter>().Any(p => Equals(p.Value, entry.Handle));

        private bool Matches(DbCommand command) =>
            ProgressState is { } state ? HttpProgress(command) == state : IsConfirmation(command);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (HttpProgress(command) is { } progress) ProgressAttempts.Enqueue(progress);
            if (IsConfirmation(command)) ConfirmationAttempts.Enqueue(Assert.IsType<KoratDbContext>(eventData.Context));
            if (Matches(command))
            {
                Attempts.Enqueue(new(Assert.IsType<KoratDbContext>(eventData.Context),
                    command.Parameters.Cast<DbParameter>().Select(p => p.Value).ToArray()));
                if (!AfterUpdate && Interrupt is { } before) await before(Attempts.Count, command, cancellationToken);
            }
            return result;
        }

        public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (Matches(command))
            {
                UpdatedRows.Enqueue(result);
                if (AfterUpdate && Interrupt is { } after) await after(Attempts.Count, command, cancellationToken);
            }
            return result;
        }
    }
}
