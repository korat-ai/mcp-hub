using Grpc.Core;
using Korat.Cloud.Gateways;
using Korat.Relay.V1;

namespace Korat.Auth.Tests;

public sealed class PublisherWriterTests
{
    [Fact]
    public async Task PeerThatStopsReading_FailsTheWriteAndEndsItsStream()
    {
        var stalled = 0;
        var writer = new PublisherWriter(new StuckWriter(), () => stalled++, TimeSpan.FromMilliseconds(50));

        var write = writer.WriteAsync(new GatewayToNodeMessage());

        await Assert.ThrowsAsync<TimeoutException>(() => write.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(1, stalled);
    }

    [Fact]
    public async Task FailedWrite_KeepsItsOwnErrorAndDoesNotCountAsStalled()
    {
        var stalled = 0;
        var writer = new PublisherWriter(new StuckWriter(new IOException("reset")), () => stalled++, TimeSpan.FromSeconds(20));

        await Assert.ThrowsAsync<IOException>(() => writer.WriteAsync(new GatewayToNodeMessage()));
        Assert.Equal(0, stalled);
    }

    private sealed class StuckWriter(Exception? failure = null) : IServerStreamWriter<GatewayToNodeMessage>
    {
        public WriteOptions? WriteOptions { get; set; }
        public Task WriteAsync(GatewayToNodeMessage message) => WriteAsync(message, default);
        public Task WriteAsync(GatewayToNodeMessage message, CancellationToken ct) =>
            failure is null ? new TaskCompletionSource().Task : Task.FromException(failure);
    }
}
