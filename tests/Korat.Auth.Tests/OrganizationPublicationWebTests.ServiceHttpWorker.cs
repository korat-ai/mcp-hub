using System.Data.Common;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using HttpStop = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.HttpStop;
using OpeningAdmission = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.Admission;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServiceHttpWorkerUncommittedRegistrationSuppressesRequestAndEarlyError(bool malformed)
    {
        using var cancellation = new CancellationTokenSource();
        var fault = new HttpReceiptCommitFault(false, "fail before commit", cancellation);
        await WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenCoveredHttpSessionAsync(opening);
            var disposed = NewStopSignal();
            using var transport = new NotificationsHttpTransport(clientDisposed: _ => disposed.TrySetResult());
            await WithNotificationProxyAsync(opening, opening.Authority, transport, TimeProvider.System, async probe =>
            {
                fault.Armed = true;
                if (malformed)
                    probe.Proxy.EnqueueFrame("{"u8.ToArray(), session.AgentConnectionId, session.Id);
                else
                    probe.ReadRunbook(session, 10);
                await disposed.Task.WaitAsync(probe.Token);
                Assert.Equal(1, fault.CommitAttempts);
                Assert.Empty(transport.Sent);
                probe.AssertEmpty();
                await using var db = await opening.Databases.CreateDbContextAsync();
                Assert.Empty(await db.Set<MemberHttpExecution>().ToArrayAsync());
                Assert.Equal(0, (await db.Set<MemberSessionReceipt>().SingleAsync()).HttpExecutionCount);

                // Only a new frame can start the replacement worker.
                await ReadHttpStopRunbookAsync(probe, session, 11);
                Assert.Equal(["initialize:1", "notifications/initialized", "tools/call"], transport.Sent.ToArray());
                var execution = probe.Proxy.ObserveExecution(session.Id, session.AgentConnectionId);
                Assert.NotNull(execution);
                await probe.Proxy.OnDeactivateAsync(default, probe.Token);
                await execution.Stopped.WaitAsync(probe.Token);
                var only = await db.Set<MemberHttpExecution>().SingleAsync();
                Assert.Equal(execution.ExecutionId, only.ExecutionId);
                Assert.NotNull(only.ConfirmedAt);
                probe.AssertEmpty();
            });
        }, fault);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ServiceHttpWorkerRetriesOnlyConfirmationAndKeepsUncertainStopPending(int failCount)
    {
        var fault = new FailHttpConfirmation(failCount);
        await WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenCoveredHttpSessionAsync(opening);
            using var transport = new NotificationsHttpTransport();
            await WithNotificationProxyAsync(opening, opening.Authority, transport, TimeProvider.System, async probe =>
            {
                await ReadHttpStopRunbookAsync(probe, session, 11);
                var execution = probe.Proxy.ObserveExecution(session.Id, session.AgentConnectionId);
                Assert.NotNull(execution);
                await opening.Withdraw();
                await Receiver(opening, session.Id).CloseAsync(SessionCloseReason.Revoked);
                await probe.Proxy.OnDeactivateAsync(default, probe.Token);
                await execution.Stopped.WaitAsync(probe.Token);
                Assert.Equal(2, fault.Attempts);
                Assert.Equal(["initialize:1", "notifications/initialized", "tools/call"], transport.Sent.ToArray());
                probe.AssertEmpty();
                await using var db = await opening.Databases.CreateDbContextAsync();
                var row = await db.Set<MemberHttpExecution>().SingleAsync();
                Assert.Equal(execution.ExecutionId, row.ExecutionId);
                Assert.Equal(failCount == 1, row.ConfirmedAt.HasValue);
                await AssertHttpReplayEvidenceAsync(opening, session.Id, OpeningAdmission.RequiresTransport,
                    failCount == 1 ? HttpStop.Confirmed : HttpStop.Pending);
                await AssertRestartStillPendingAsync(opening);
            });
        }, fault);
    }

    private sealed class FailHttpConfirmation(int failCount) : DbCommandInterceptor
    {
        public int Attempts { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("UPDATE \"MemberHttpExecutions\"", StringComparison.Ordinal)
                && ++Attempts <= failCount)
                throw new IOException("Synthetic HTTP stop confirmation failure.");
            return ValueTask.FromResult(result);
        }
    }
}
