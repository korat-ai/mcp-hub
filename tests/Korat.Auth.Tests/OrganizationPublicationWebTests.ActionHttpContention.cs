using System.Data.Common;
using Korat.Cloud.Web.Spaces;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false, "local")]
    [InlineData(true, "local")]
    [InlineData(false, "http")]
    [InlineData(true, "http")]
    [InlineData(false, "expire")]
    [InlineData(true, "expire")]
    [InlineData(false, "cancel")]
    [InlineData(true, "cancel")]
    [InlineData(false, "remove")]
    [InlineData(true, "remove")]
    public async Task RegisteredActionHttpRechecksOwnerAfterNeighborSettles(bool telemetry, string stage)
    {
        using var cancellation = new CancellationTokenSource();
        var busy = new ActionBusyRead();
        await WithActionHttpEntryAsync(telemetry, async entry =>
        {
            var ct = entry.Token;
            var source = entry.Source;
            await using var scope = source.Card.WriterServices.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var neighbor = QueuedOffer(await QueuedTicketAsync(source), 95001);
            var reservation = Guid.NewGuid();
            if (stage == "local") entry.Queue.BeforeReplyAdmission = _ => HoldNeighborAsync();
            else entry.AfterDispatch = _ => HoldNeighborAsync();

            async Task HoldNeighborAsync()
            {
                // The caller already ran. A different call takes the same grant before
                // the local callback or HTTP writer reserves its response.
                Assert.IsType<MemberStartPermit>(await store.ReserveActionStartAsync(neighbor, reservation, ct));
                busy.Arm();
            }

            var read = entry.SendAsync();
            try
            {
                await Task.WhenAny(busy.OutsideTransaction.Task, read).WaitAsync(ct);
                if (stage == "cancel")
                {
                    cancellation.Cancel();
                    await read.WaitAsync(ct);
                }
                Assert.True(await store.FinishActionStartAsync(neighbor, reservation, "skipped", ct));
                if (stage == "remove") await RemoveOutputActionAsync(source);
                if (stage == "expire") entry.Clock.Now = entry.Clock.Now.AddDays(1);
            }
            finally { busy.Resume.TrySetResult(); }

            var response = await read.WaitAsync(ct);
            if (stage == "expire") await source.ExpectWorkerClosedAsync();
            var result = await AssertOneActionSourceAsync(entry);
            if (stage is "remove" or "expire" or "cancel")
            {
                Assert.Equal((404, 0, 0), response.Summary);
                Assert.Empty(entry.Output.Offered);
                Assert.Single(await entry.WritesAsync());
                Assert.Null(await ReadHttpOutputAsync(entry, result));
            }
            else
            {
                Assert.Equal(200, response.Status);
                Assert.Equal(result.Bytes.ToByteArray(), response.Content);
                Assert.Equal(response.Content, Assert.Single(entry.Output.Returned));
                Assert.Equal("returned", (await ReadHttpOutputAsync(entry, result))?.State);
            }
            Assert.True(busy.OutsideTransaction.Task.IsCompletedSuccessfully);
            if (stage != "expire") await entry.AssertPeerAsync();
        }, datedAccess: stage == "expire", readerObserver: busy, beforeReaderEntry: app => app.Use(async (context, next) =>
        {
            if (stage == "cancel" && context.Request.Headers[ActionHttpOutputProbe.Header] == "true")
                context.RequestAborted = cancellation.Token;
            await next(context);
        }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegisteredActionHttpNextCallWaitsForFirstWriteDecision(bool telemetry)
    {
        var busy = new ActionBusyRead();
        await WithActionHttpEntryAsync(telemetry, async entry =>
        {
            var ct = entry.Token;
            var held = NewStopSignal();
            var resume = NewStopSignal();
            entry.AfterWitness = () =>
            {
                held.TrySetResult();
                return resume.Task.WaitAsync(ct);
            };
            var first = entry.SendAsync(WaiterRequest("first"));
            Task<RegisteredRunbookResponse> second;
            try
            {
                Assert.Same(held.Task, await Task.WhenAny(held.Task, first).WaitAsync(ct));
                busy.Arm();
                second = entry.SendAsync(WaiterRequest("second"));
                var wait = busy.OutsideTransaction.Task;
                Assert.Same(wait, await Task.WhenAny(wait, first, second).WaitAsync(ct));
                Assert.Single(entry.Selected);
                Assert.Empty(entry.Output.Offered);
                resume.TrySetResult();
                Assert.Equal(200, (await first.WaitAsync(ct)).Status);
            }
            finally
            {
                resume.TrySetResult();
                busy.Resume.TrySetResult();
            }

            var replies = await Task.WhenAll(first, second).WaitAsync(ct);
            var ids = new List<int>();
            foreach (var (id, response) in new[] { "first", "second" }.Zip(replies))
            {
                Assert.Equal(200, response.Status);
                var selected = Assert.Single(entry.Selected.Where(x => x.ClientIdJson == System.Text.Json.JsonSerializer.Serialize(id)));
                Assert.Equal(selected.Bytes.ToByteArray(), response.Content);
                var requestId = checked((int)selected.Source.Dispatch.RequestId);
                await entry.Queue.ReadReplyAsync(requestId, refusal: false);
                ids.Add(requestId);
            }
            await AssertSelectedHttpTotalsAsync(entry, ids);
        }, readerObserver: busy);
    }

    // Pause the first unlocked read of the busy pair. The other worker and the
    // owner must be free to finish while this caller is still waiting.
    private sealed class ActionBusyRead : DbCommandInterceptor
    {
        private volatile bool _armed;
        internal void Arm() => _armed = true;
        internal TaskCompletionSource OutsideTransaction { get; } = NewStopSignal();
        internal TaskCompletionSource Resume { get; } = NewStopSignal();

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (_armed && command.Transaction is null &&
                command.CommandText.Contains("\"MemberActionStarts\"", StringComparison.Ordinal) &&
                command.CommandText.Contains("\"FinishedAt\" IS NULL", StringComparison.Ordinal) &&
                OutsideTransaction.TrySetResult())
                await Resume.Task.WaitAsync(cancellationToken);
            return result;
        }
    }
}
