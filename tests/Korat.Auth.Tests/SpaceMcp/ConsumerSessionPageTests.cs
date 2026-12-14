using System.Reflection;
using Korat.Cloud.Mcp.Space;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;
using Orleans.Runtime;

namespace Korat.Auth.Tests.SpaceMcp;

public class ConsumerSessionPageTests
{
    private static readonly NullLogger<SpaceMcpConsumerSessionsGrain> Logger =
        NullLogger<SpaceMcpConsumerSessionsGrain>.Instance;

    [Fact]
    public async Task PageContinuesFromDeletedPositionAndKeepsItsOriginalUpperBound()
    {
        var registry = new SpaceMcpConsumerSessionsGrain(Logger);
        // IDs are deliberately in reverse lexical order. Derive expected positions solely
        // from registration order, independent of the registry's ListAsync and page results.
        var registered = Enumerable.Range(0, 4097)
            .Select(index => new ConsumerSessionEntry(index + 1, $"session-{4096 - index:D4}"))
            .ToArray();
        foreach (var entry in registered)
            await registry.RegisterAsync(entry.SessionId);

        var first = await registry.ReadPageAsync(null, 64);
        Assert.Equal(registered[..64], first.Entries.AsEnumerable());
        Assert.Equal(registered.LongLength, first.Through);
        Assert.True(first.HasMore);

        var removed = new[] { registered[3], registered[63], registered[64], registered[1700], registered[^1] };
        foreach (var entry in removed)
            await registry.UnregisterAsync(entry.SessionId);

        await registry.RegisterAsync(registered[1710].SessionId); // duplicate keeps its position
        await registry.RegisterAsync(registered[64].SessionId); // replacement gets a new position
        await registry.RegisterAsync("late");

        var expectedRemainder = registered.Skip(64).Except(removed).ToArray();
        ConsumerSessionCursor? cursor = new(first.Generation, registered[63].Position, first.Through);
        foreach (var expectedPage in expectedRemainder.Chunk(31))
        {
            var page = await registry.ReadPageAsync(cursor, 31);
            Assert.Equal(first.Generation, page.Generation);
            Assert.Equal(first.Through, page.Through);
            Assert.Equal(expectedPage, page.Entries.AsEnumerable());
            Assert.Equal(expectedPage[^1] != expectedRemainder[^1], page.HasMore);
            cursor = new(page.Generation, expectedPage[^1].Position, page.Through);
        }

        var nextScan = await ReadAll(registry);
        Assert.Equal(registered.Except(removed).Concat(
            [new(4098, registered[64].SessionId), new(4099, "late")]), nextScan);
        Assert.Equal(nextScan.Select(entry => entry.SessionId).Order(),
            (await registry.ListAsync()).Order());
    }

    [Fact]
    public async Task DeletedTailAndNewRegistrationsCanLeaveAnEmptyContinuation()
    {
        var registry = new SpaceMcpConsumerSessionsGrain(Logger);
        var empty = await registry.ReadPageAsync(null, 64);
        Assert.NotEqual(Guid.Empty, empty.Generation);
        Assert.Equal(0, empty.Through);
        Assert.Empty(empty.Entries);
        Assert.False(empty.HasMore);

        await registry.RegisterAsync("first");
        await registry.RegisterAsync("last");
        var first = await registry.ReadPageAsync(null, 1);
        Assert.True(first.HasMore);

        await registry.UnregisterAsync("last");
        await registry.RegisterAsync("later");
        var continuation = await registry.ReadPageAsync(new(first.Generation, 1, first.Through), 1);
        Assert.Equal(2, continuation.Through);
        Assert.False(continuation.HasMore);
        Assert.Empty(continuation.Entries);

        var finished = await registry.ReadPageAsync(new(first.Generation, 2, first.Through), 1);
        Assert.False(finished.HasMore);
        Assert.Empty(finished.Entries);
    }

    [Fact]
    public async Task NewActivationRestartsFromItsFirstPosition()
    {
        var registry = new SpaceMcpConsumerSessionsGrain(Logger);
        await registry.RegisterAsync("old-first");
        await registry.RegisterAsync("old-second");
        await registry.RegisterAsync("old-third");
        var first = await registry.ReadPageAsync(null, 2);

        var reactivated = new SpaceMcpConsumerSessionsGrain(Logger);
        await reactivated.RegisterAsync("new-first");
        var restarted = await reactivated.ReadPageAsync(new(first.Generation, 2, first.Through), 1);
        Assert.NotEqual(first.Generation, restarted.Generation);
        Assert.Equal(1, restarted.Through);
        Assert.Equal(new ConsumerSessionEntry(1, "new-first"), Assert.Single(restarted.Entries));
        Assert.False(restarted.HasMore);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(65)]
    [InlineData(int.MaxValue)]
    public async Task RejectsLimitsOutsideSupportedRange(int limit)
    {
        var registry = new SpaceMcpConsumerSessionsGrain(Logger);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("limit", () => registry.ReadPageAsync(null, limit));
    }

    [Theory]
    [InlineData(-1L, 1L)]
    [InlineData(0L, -1L)]
    [InlineData(1L, 0L)]
    [InlineData(0L, 2L)]
    [InlineData(long.MaxValue, long.MaxValue)]
    public async Task RejectsInvalidPositionsInCurrentGeneration(long after, long through)
    {
        var registry = new SpaceMcpConsumerSessionsGrain(Logger);
        await registry.RegisterAsync("active");
        var page = await registry.ReadPageAsync(null, 1);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("cursor",
            () => registry.ReadPageAsync(new(page.Generation, after, through), 1));
    }

    [Fact]
    public async Task OwnerFanOutDoesNotDeleteAReaddedRegistrationOrRequestDeactivation()
    {
        var finishTeardown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string>();
        var deactivations = 0;
        var factory = Stub<IGrainFactory>((method, args) =>
        {
            Assert.Equal(nameof(IGrainFactory.GetGrain), method.Name);
            calls.Add(Assert.IsType<string>(args![0]));
            return Stub<ISpaceMcpAggregatorGrain>((op, _) =>
            {
                Assert.Equal(nameof(ISpaceMcpAggregatorGrain.TerminateAsync), op.Name);
                return finishTeardown.Task;
            });
        });
        var context = Stub<IGrainContext>((method, _) => throw new NotSupportedException(method.Name));
        var runtime = Stub<IGrainRuntime>((method, _) => method.Name switch
        {
            "get_GrainFactory" => factory,
            nameof(IGrainRuntime.DeactivateOnIdle) => RecordDeactivation(),
            _ => throw new NotSupportedException(method.Name)
        });
        var registry = new SpaceMcpConsumerSessionsGrain(Logger, context, runtime);
        await registry.RegisterAsync("same-key");
        var oldPage = await registry.ReadPageAsync(null, 64);

        var terminating = registry.TerminateAllAsync();
        Assert.Equal("same-key", Assert.Single(calls));
        Assert.False(terminating.IsCompleted);
        try
        {
            await registry.UnregisterAsync("same-key");
            Assert.Equal(0, deactivations);
            await registry.RegisterAsync("same-key");
        }
        finally
        {
            finishTeardown.SetResult();
            await terminating;
        }

        Assert.Equal(0, deactivations);
        Assert.Equal("same-key", Assert.Single(await registry.ListAsync()));
        var replacement = await registry.ReadPageAsync(null, 1);
        Assert.Equal(new ConsumerSessionEntry(2, "same-key"), Assert.Single(replacement.Entries));
        Assert.Empty((await registry.ReadPageAsync(new(oldPage.Generation, 0, oldPage.Through), 64)).Entries);

        await registry.UnregisterAsync("same-key");
        Assert.Equal(1, deactivations);

        object? RecordDeactivation()
        {
            deactivations++;
            return null;
        }
    }

    private static async Task<List<ConsumerSessionEntry>> ReadAll(SpaceMcpConsumerSessionsGrain registry)
    {
        var result = new List<ConsumerSessionEntry>();
        ConsumerSessionCursor? cursor = null;
        while (true)
        {
            var page = await registry.ReadPageAsync(cursor, 64);
            result.AddRange(page.Entries);
            if (!page.HasMore)
                return result;

            Assert.NotEmpty(page.Entries);
            Assert.True(page.Entries[^1].Position > (cursor?.After ?? 0));
            cursor = new(page.Generation, page.Entries[^1].Position, page.Through);
        }
    }

    private static T Stub<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        var proxy = DispatchProxy.Create<T, SpaceMcpTelemetryTests.InterfaceStub>();
        ((SpaceMcpTelemetryTests.InterfaceStub)(object)proxy).Handler = handler;
        return proxy;
    }
}
