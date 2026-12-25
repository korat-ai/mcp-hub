using System.Data.Common;
using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using ResponseHistory = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.ResponseHistory;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData("admission committed")]
    [InlineData("before confirmation")]
    [InlineData("confirmation committed")]
    public Task RegisteredResponseAcknowledgementLossNeverResendsTheResponse(string failure)
    {
        var routes = new RegisteredRunbookRoutes();
        var fault = new ResponseFault();
        var admission = failure == "admission committed";
        IInterceptor observer = admission
            ? new LostResponseCommit(fault)
            : new LostResponseConfirmation(fault, failure == "before confirmation");
        return WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var client = CreateRenewalClient(reader);
            var (org, _, member, _) = await ApproveRegisteredRunbooksAsync(
                writer, reader, client, owner, reviewer, employee, colleague, clock);
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = budget.Token;
            var reads = 0;
            var handle = await routes.OpenAsync(client, "/mcp", member.Tokens.Access!, member.Principal, async key =>
            {
                Assert.True(await member.Opening.HandleAsync(key, ct));
                return await MemberCatalogTests.RunbookFixtureAsync(member.Principal, member.Opening.Policy, _ =>
                {
                    Interlocked.Increment(ref reads);
                    return Task.FromResult(RunbookResult);
                });
            }, ct);
            fault.Armed = true;
            var reply = await SendRegisteredRunbookAsync(client, "/mcp", member.Tokens.Access!, ReadRunbook, handle, ct);
            Assert.Equal(1, fault.Observed);
            Assert.Equal(1, Volatile.Read(ref reads));
            if (admission) Assert.Equal((404, 0, 0), reply.Summary);
            else AssertRunbook((reply.Status, reply.Body));

            // Examine committed state on a separate host with no interceptor.
            await member.Opening.Withdraw().WaitAsync(ct);
            var confirmed = failure == "confirmation committed";
            await using var witness = Database(writer);
            Assert.Equal(2L, await witness.Set<MemberResponseCoverage>().Where(c => c.Handle == handle)
                .Select(c => c.AttemptCount).SingleAsync(ct));
            var writes = witness.Set<MemberResponseWrite>().Where(w => w.Handle == handle);
            Assert.Equal(2, await writes.CountAsync(ct));
            Assert.Equal(confirmed ? 0 : 1, await writes.CountAsync(w => w.ConfirmedAt == null, ct));
            var pin = member.Opening.Pin;
            var page = await new MemberOpeningRecovery(member.Opening.Databases)
                .ReadAsync(org, pin.ActivationId, pin.GrantId, ct: ct);
            Assert.NotNull(page);
            Assert.Equal(confirmed ? ResponseHistory.AllReturned : ResponseHistory.Pending,
                Assert.Single(page.Items).ResponseWrites);
        }, readerCluster: routes.Cluster, readerObserver: observer);
    }

    private sealed class ResponseFault
    {
        internal bool Armed { get; set; }
        internal int Observed { get; private set; }

        internal void Interrupt()
        {
            if (!Armed) return;
            Observed++;
            throw new IOException("Synthetic interrupted database reply.");
        }
    }

    private sealed class LostResponseCommit(ResponseFault fault) : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<MemberResponseWrite>().Any())
                fault.Interrupt();
            return Task.CompletedTask;
        }
    }

    private sealed class LostResponseConfirmation(ResponseFault fault, bool before) : DbCommandInterceptor
    {
        private static bool IsConfirmation(DbCommand command) =>
            command.CommandText.StartsWith("UPDATE \"MemberResponseWrites\"", StringComparison.Ordinal);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (before && IsConfirmation(command)) fault.Interrupt();
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (!before && IsConfirmation(command) && result == 1) fault.Interrupt();
            return ValueTask.FromResult(result);
        }
    }
}
