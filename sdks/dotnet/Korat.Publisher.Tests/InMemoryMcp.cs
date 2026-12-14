using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Korat.Publisher.Tests;

internal sealed class InMemoryMcp : IAsyncDisposable
{
    private readonly PublisherMessageTransport _server = new();
    private readonly PublisherMessageTransport _client = new();
    private readonly CancellationTokenSource _lifetime = new(TimeSpan.FromSeconds(10));
    private readonly Task[] _tasks;

    public InMemoryMcp(Func<PublisherMessageTransport, CancellationToken, Task> serve)
    {
        _tasks =
        [
            serve(_server, _lifetime.Token),
            PumpAsync(_client, _server, _lifetime.Token),
            PumpAsync(_server, _client, _lifetime.Token),
        ];
    }

    public InMemoryMcp(PublisherEndpoint endpoint) : this(endpoint.RunAsync)
    {
    }

    public Task<McpClient> ConnectAsync() =>
        McpClient.CreateAsync(new ClientTransport(_client), cancellationToken: _lifetime.Token);

    public ValueTask DisconnectAsync() => _server.DisposeAsync();

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        await _client.DisposeAsync();
        await _lifetime.CancelAsync();
        try
        {
            await Task.WhenAll(_tasks);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            _lifetime.Dispose();
        }
    }

    private static async Task PumpAsync(
        PublisherMessageTransport sender,
        PublisherMessageTransport receiver,
        CancellationToken cancellationToken)
    {
        await foreach (var message in sender.ReadOutgoingAsync(cancellationToken))
        {
            if (!receiver.TryReceive(message.Span))
                break;
        }
    }

    private sealed class ClientTransport(ITransport transport) : IClientTransport
    {
        public string Name => "in-memory";

        public Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(transport);
    }
}
