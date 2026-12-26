using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ConsumerIndexCloseWaitsForAnAdmittedStartAndStopsFurtherWork()
    {
        var pause = new ReceiverStartPause();
        return WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var ct = timeout.Token;
            var handle = MintIntentHandle();
            var registration = await ReserveReceiverAsync(opening, handle, ct);
            await using var observer = await opening.Databases.CreateDbContextAsync(ct);
            var starting = registration.StartAsync(ct);
            Task closing;
            try
            {
                if (await Task.WhenAny(starting, pause.Written.Task).WaitAsync(ct) == starting)
                    await starting;
                Assert.False(starting.IsCompleted);
                closing = registration.CloseIndexAsync(ct);
                await WaitForActivationLockAsync(observer, 1, ct, closing);
                Assert.True(await registration.IsIndexedAsync(ct));
                Assert.False(closing.IsCompleted);
            }
            finally { pause.Release.TrySetResult(); }

            Assert.True(await starting.WaitAsync(ct));
            await closing.WaitAsync(ct);
            Assert.False(await registration.IsIndexedAsync(ct));
            Assert.False(await opening.BackendAsync(handle, SessionId.New(), ct));
            Assert.Empty(await observer.Set<MemberBackendIntent>().ToListAsync(ct));
            var stop = await observer.Set<MemberReceiverStop>().SingleAsync(ct);
            Assert.NotNull(stop.StartedAt);
            Assert.Null(stop.DrainedAt);

            // The same approval still accepts a fresh independent opening.
            var fresh = MintIntentHandle();
            var other = await ReserveReceiverAsync(opening, fresh, ct);
            Assert.True(await other.StartAsync(ct));
            Assert.True(await opening.BackendAsync(fresh, SessionId.New(), ct));
        }, pause);
    }

    [Fact]
    public Task ConsumerIndexClosedWhilePreparingResponseWithholdsOnlyThatRead()
    {
        var routes = new RegisteredRunbookRoutes();
        return WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var client = CreateRenewalClient(reader);
            var (_, _, member, _) = await ApproveRegisteredRunbooksAsync(
                writer, reader, client, owner, reviewer, employee, colleague, clock);

            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = budget.Token;
            var calls = 0;
            async Task<string> OpenAsync(bool closeDuringRead) =>
                await routes.OpenAsync(client, "/mcp", member.Tokens.Access!, member.Principal, async key =>
                {
                    var registration = await StartRunbookReceiverAsync(member.Opening, key, ct);
                    var actual = await OpenRunbookAsync(member.Opening, member.Principal, key, ct, _ =>
                    {
                        Interlocked.Increment(ref calls);
                        return Task.FromResult(RunbookResult);
                    }, registration);
                    if (!closeDuringRead) return actual;

                    // Close after the grain has prepared a successful response.
                    // No stop reaches it. The HTTP boundary must reject the result.
                    async Task<string?> DispatchAsync(string body)
                    {
                        var reply = await actual.DispatchAsync(body);
                        AssertRunbook((200, Assert.IsType<string>(reply)));
                        await registration.CloseIndexAsync(ct);
                        return reply;
                    }

                    async Task<SpaceMcpToolCallResult> DispatchToolCallAsync(string body)
                    {
                        var reply = await actual.DispatchToolCallAsync(body);
                        AssertRunbook((200, Assert.IsType<string>(reply.Response)));
                        await registration.CloseIndexAsync(ct);
                        return reply;
                    }

                    return InvalidationFake<ISpaceMcpAggregatorGrain>((method, args) => method.Name switch
                    {
                        nameof(ISpaceMcpAggregatorGrain.GetBindingAsync) => actual.GetBindingAsync(),
                        nameof(ISpaceMcpAggregatorGrain.DispatchAsync) => DispatchAsync(Assert.IsType<string>(args![0])),
                        nameof(ISpaceMcpAggregatorGrain.DispatchToolCallAsync) => DispatchToolCallAsync(Assert.IsType<string>(args![0])),
                        _ => throw new InvalidOperationException(method.Name)
                    });
                }, ct);

            var first = await OpenAsync(true);
            var sibling = await OpenAsync(false);
            var read = await SendRegisteredRunbookAsync(client, "/mcp", member.Tokens.Access!, ReadRunbook, first, ct);
            Assert.Equal((404, 0, 0), read.Summary);
            Assert.Equal(1, Volatile.Read(ref calls));
            Assert.Null(await member.Principal.AdmitResponse!(first, ct));
            AssertRunbook(await ReadRegisteredRunbookAsync(client, "/mcp", member.Tokens.Access!, sibling, ct));
            Assert.Equal(2, Volatile.Read(ref calls));

            await using var db = Database(reader);
            var writes = db.Set<MemberResponseWrite>().AsNoTracking();
            Assert.Equal(1, await writes.CountAsync(w => w.Handle == first, ct)); // initialize only
            Assert.Equal(2, await writes.CountAsync(w => w.Handle == sibling && w.ConfirmedAt != null, ct));
            Assert.False(await db.Set<MemberInvalidationProgress>().AnyAsync(ct));
        }, readerCluster: routes.Cluster);
    }
}
