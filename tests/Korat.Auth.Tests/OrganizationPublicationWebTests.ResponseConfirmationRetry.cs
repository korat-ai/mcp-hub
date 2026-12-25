using System.Data.Common;
using System.Diagnostics;
using System.Text;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Cloud.Web.Mcp.Space;
using Korat.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ResponseConfirmationRetryConfirmsOnlyTheOriginalAttemptAfterOneTransientFailure(bool afterUpdate)
    {
        var fault = new ResponseConfirmationRetryFault(afterUpdate);
        return WithResponseConfirmationFixtureAsync(fault, async (fixture, ct) =>
        {
            var original = await fixture.ReserveAsync(ct);
            var other = await fixture.ReserveAsync(ct);
            await fixture.Withdraw();
            var returnedAt = fixture.AdvanceClock();
            var failure = TransientReceiverFailure();
            fault.Arm(fixture.Handle, original.AttemptId, (attempt, _) =>
            {
                if (attempt != 1) return;
                fixture.AdvanceClock();
                throw failure;
            });

            Assert.Equal(!afterUpdate, await original.Receipt.ConfirmAsync(ct));

            fault.AssertRetriedWithNewContext();
            Assert.Equal(afterUpdate ? new[] { 1, 0 } : new[] { 1 }, fault.UpdatedRows);
            await fixture.AssertAttemptsAsync(ct, (original.AttemptId, returnedAt), (other.AttemptId, null));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ResponseConfirmationRetryAfterWriteDoesNotRepeatTheBody(bool afterUpdate)
    {
        var fault = new ResponseConfirmationRetryFault(afterUpdate);
        return WithResponseConfirmationFixtureAsync(fault, async (fixture, ct) =>
        {
            var original = await fixture.ReserveAsync(ct);
            var returnedAt = fixture.AdvanceClock();
            var failure = TransientReceiverFailure();
            fault.Arm(fixture.Handle, original.AttemptId, (attempt, _) =>
            {
                if (attempt == 1) throw failure;
            });

            const string payload = """{"answer":"one response"}""";
            using var body = new MemoryStream();
            var response = new DefaultHttpContext().Response;
            response.Body = body;
            await SpaceMcpDispatcher.WriteBufferedResponseAsync(response, fixture.Principal, payload,
                original.Receipt, null, Stopwatch.GetTimestamp(), new SpaceMcpTelemetry(enabled: false), ct);

            Assert.Equal(StatusCodes.Status200OK, response.StatusCode);
            Assert.Equal(payload, Encoding.UTF8.GetString(body.ToArray()));
            fault.AssertRetriedWithNewContext();
            Assert.Equal(afterUpdate ? new[] { 1, 0 } : new[] { 1 }, fault.UpdatedRows);
            await fixture.AssertAttemptsAsync(ct, (original.AttemptId, returnedAt));
        });
    }

    [Fact]
    public Task ResponseConfirmationRetryLeavesTheAttemptPendingAfterTwoTransientFailures()
    {
        var fault = new ResponseConfirmationRetryFault();
        return WithResponseConfirmationFixtureAsync(fault, async (fixture, ct) =>
        {
            var original = await fixture.ReserveAsync(ct);
            var first = TransientReceiverFailure();
            var last = TransientReceiverFailure();
            fault.Arm(fixture.Handle, original.AttemptId, (attempt, _) => throw (attempt == 1 ? first : last));

            var observed = await Record.ExceptionAsync(() => original.Receipt.ConfirmAsync(ct));

            Assert.Same(last, UnwrapReceiverProviderFailure(observed));
            fault.AssertRetriedWithNewContext();
            Assert.Empty(fault.UpdatedRows);
            await fixture.AssertAttemptsAsync(ct, (original.AttemptId, null));
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task ResponseConfirmationRetryLeavesTheAttemptPendingOnPermanentFailureOrCancellation(
        bool cancel, bool transient)
    {
        var fault = new ResponseConfirmationRetryFault();
        return WithResponseConfirmationFixtureAsync(fault, async (fixture, ct) =>
        {
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var original = await fixture.ReserveAsync(ct);
            var failure = transient ? TransientReceiverFailure() : new NpgsqlException("Synthetic permanent failure.");
            Assert.Equal(transient, failure.IsTransient);
            fault.Arm(fixture.Handle, original.AttemptId, (_, token) =>
            {
                if (cancel)
                {
                    caller.Cancel();
                    Assert.True(token.IsCancellationRequested);
                    if (!transient) token.ThrowIfCancellationRequested();
                }
                throw failure;
            });

            if (cancel && !transient)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => original.Receipt.ConfirmAsync(caller.Token));
            else
                Assert.Same(failure, UnwrapReceiverProviderFailure(await Record.ExceptionAsync(() =>
                    original.Receipt.ConfirmAsync(caller.Token))));

            Assert.Single(fault.Attempts);
            Assert.Empty(fault.UpdatedRows);
            await fixture.AssertAttemptsAsync(ct, (original.AttemptId, null));
        });
    }

    [Fact]
    public Task ResponseConfirmationRetryDoesNotRepeatACompletedUpdateThatMatchedNoRows()
    {
        var fault = new ResponseConfirmationRetryFault();
        return WithResponseConfirmationFixtureAsync(fault, async (fixture, ct) =>
        {
            var original = await fixture.ReserveAsync(ct);
            var other = await fixture.ReserveAsync(ct);
            var returnedAt = fixture.AdvanceClock();
            Assert.True(await original.Receipt.ConfirmAsync(ct));
            await fixture.AssertAttemptsAsync(ct, (original.AttemptId, returnedAt), (other.AttemptId, null));

            fixture.AdvanceClock();
            fault.Arm(fixture.Handle, original.AttemptId);
            Assert.False(await original.Receipt.ConfirmAsync(ct));

            Assert.Single(fault.Attempts);
            Assert.Equal(0, Assert.Single(fault.UpdatedRows));
            await fixture.AssertAttemptsAsync(ct, (original.AttemptId, returnedAt), (other.AttemptId, null));
        });
    }

    [Fact]
    public Task ResponseConfirmationReturnsFalseWithoutUpdatingWhenClockMovesBack()
    {
        var fault = new ResponseConfirmationRetryFault();
        return WithResponseConfirmationFixtureAsync(fault, async (fixture, ct) =>
        {
            var original = await fixture.ReserveAsync(ct);
            var current = fixture.Clock.Now;
            fixture.Clock.Now = current.AddSeconds(-1);
            fault.Arm(fixture.Handle, original.AttemptId);

            Assert.False(await original.Receipt.ConfirmAsync(ct));

            Assert.Empty(fault.Attempts);
            Assert.Empty(fault.UpdatedRows);
            await fixture.AssertAttemptsAsync(ct, (original.AttemptId, null));

            fixture.Clock.Now = current;
            var returnedAt = fixture.AdvanceClock();
            Assert.True(await original.Receipt.ConfirmAsync(ct));
            Assert.Single(fault.Attempts);
            Assert.Equal(1, Assert.Single(fault.UpdatedRows));
            await fixture.AssertAttemptsAsync(ct, (original.AttemptId, returnedAt));
        });
    }

    [Fact]
    public Task ConcurrentResponseConfirmationsObserveOnlyOneSuccessfulUpdate()
    {
        var fault = new ResponseConfirmationRetryFault();
        return WithResponseConfirmationFixtureAsync(fault, async (fixture, ct) =>
        {
            var original = await fixture.ReserveAsync(ct);
            var returnedAt = fixture.AdvanceClock();

            var results = await Task.WhenAll(original.Receipt.ConfirmAsync(ct), original.Receipt.ConfirmAsync(ct));

            Assert.Single(results, result => result);
            Assert.Single(results, result => !result);
            await fixture.AssertAttemptsAsync(ct, (original.AttemptId, returnedAt));
        });
    }

    private static Task WithResponseConfirmationFixtureAsync(ResponseConfirmationRetryFault fault,
        Func<ResponseConfirmationFixture, CancellationToken, Task> run) =>
        WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var client = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var source = await AddSourceAsync(writer, space.SpaceId, name: AdmissionSourceName);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
            var member = await ApproveRegisteredRunbookAsync(writer, reader, client, owner, employee, publication,
                clock, () => CloseRegisteredAssignmentAsync(owner, assignment));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            var handle = MintIntentHandle();
            var receiver = await ReserveReceiverAsync(member.Opening, handle, ct);
            Assert.True(await receiver.StartAsync(ct));
            Assert.NotNull(member.Principal.AdmitResponse);

            // The writer's context has no interceptor and sees only committed changes.
            await using var witness = Database(writer);
            await run(new(witness, clock, handle, member.Principal, member.Opening.Withdraw), ct);
        }, readerObserver: fault);

    private sealed record ResponseConfirmationFixture(KoratDbContext Witness, ReviewClock Clock, string Handle,
        SpaceMcpPrincipal Principal, Func<Task> Withdraw)
    {
        private IQueryable<MemberResponseWrite> Writes =>
            Witness.Set<MemberResponseWrite>().AsNoTracking().Where(w => w.Handle == Handle);

        internal async Task<(MemberResponseAdmission Receipt, Guid AttemptId)> ReserveAsync(CancellationToken ct)
        {
            var existing = await Writes.Select(w => w.AttemptId).ToArrayAsync(ct);
            var receipt = Assert.IsType<MemberResponseAdmission>(await Principal.AdmitResponse!(Handle, ct));
            var rows = await Writes.ToArrayAsync(ct);
            var reserved = Assert.Single(rows, w => !existing.Contains(w.AttemptId));
            Assert.Null(reserved.ConfirmedAt);
            return (receipt, reserved.AttemptId);
        }

        internal DateTimeOffset AdvanceClock() =>
            Clock.Now = DateTimeOffset.FromUnixTimeSeconds(Clock.Now.ToUnixTimeSeconds() + 1);

        internal async Task AssertAttemptsAsync(CancellationToken ct,
            params (Guid AttemptId, DateTimeOffset? ConfirmedAt)[] expected)
        {
            var rows = await Writes.Select(w => new { w.AttemptId, w.ConfirmedAt }).ToArrayAsync(ct);
            Assert.Equal(expected.OrderBy(w => w.AttemptId),
                rows.Select(w => (w.AttemptId, w.ConfirmedAt)).OrderBy(w => w.AttemptId));
            Assert.Equal((long)expected.Length, await Witness.Set<MemberResponseCoverage>()
                .Where(c => c.Handle == Handle).Select(c => c.AttemptCount).SingleAsync(ct));
        }
    }

    private sealed class ResponseConfirmationRetryFault(bool afterUpdate = false) : DbCommandInterceptor
    {
        private string? handle;
        private Guid attemptId;
        private Action<int, CancellationToken>? fail;

        internal List<KoratDbContext> Attempts { get; } = [];
        internal List<int> UpdatedRows { get; } = [];

        internal void Arm(string originalHandle, Guid originalAttempt, Action<int, CancellationToken>? interrupt = null)
        {
            handle = originalHandle;
            attemptId = originalAttempt;
            fail = interrupt;
        }

        internal void AssertRetriedWithNewContext()
        {
            Assert.Equal(2, Attempts.Count);
            Assert.NotSame(Attempts[0], Attempts[1]);
        }

        private bool IsResponseUpdate(DbCommand command) => handle is not null &&
            command.CommandText.StartsWith("UPDATE \"MemberResponseWrites\"", StringComparison.Ordinal);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (IsResponseUpdate(command))
            {
                var parameters = command.Parameters.Cast<DbParameter>().ToArray();
                Assert.Contains(parameters, p => Equals(p.Value, handle));
                Assert.Contains(parameters, p => Equals(p.Value, attemptId));
                Attempts.Add(Assert.IsType<KoratDbContext>(eventData.Context));
                if (!afterUpdate) fail?.Invoke(Attempts.Count, cancellationToken);
            }
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (IsResponseUpdate(command))
            {
                UpdatedRows.Add(result);
                if (afterUpdate) fail?.Invoke(Attempts.Count, cancellationToken);
            }
            return ValueTask.FromResult(result);
        }
    }
}
