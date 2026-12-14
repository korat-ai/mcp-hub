using System.Text.Json;
using System.Threading.Channels;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Korat.Publisher;

/// <summary>One admitted session carrying complete UTF-8 MCP messages.</summary>
public sealed class PublisherMessageTransport : ITransport
{
    public const int MaxMessageBytes = 256 * 1024;
    public const int QueueCapacity = 16;

    private readonly Channel<JsonRpcMessage> _incoming = Channel.CreateBounded<JsonRpcMessage>(QueueCapacity);
    private readonly Channel<ReadOnlyMemory<byte>> _outgoing =
        Channel.CreateBounded<ReadOnlyMemory<byte>>(QueueCapacity);

    private readonly CancellationTokenSource _closed = new();
    private int _attached;
    private int _closing;

    public string? SessionId => null;
    ChannelReader<JsonRpcMessage> ITransport.MessageReader => _incoming.Reader;

    /// <summary>Enqueues one host-framed message. A malformed frame or a full queue closes the session.</summary>
    public bool TryReceive(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length > MaxMessageBytes || Volatile.Read(ref _closing) != 0)
            return Reject();

        try
        {
            var message = JsonSerializer.Deserialize<JsonRpcMessage>(utf8, McpJsonUtilities.DefaultOptions);
            if (message is not null && _incoming.Writer.TryWrite(message))
                return true;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            // Parsing failure ends this host-framed session.
        }

        return Reject();
    }

    /// <summary>Read the outgoing messages in send order with a single host-side reader.</summary>
    public IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutgoingAsync(CancellationToken cancellationToken = default) =>
        _outgoing.Reader.ReadAllAsync(cancellationToken);

    Task ITransport.SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var utf8 = JsonSerializer.SerializeToUtf8Bytes(message, McpJsonUtilities.DefaultOptions);
        if (Volatile.Read(ref _closing) != 0 || utf8.Length > MaxMessageBytes || !_outgoing.Writer.TryWrite(utf8))
        {
            Reject();
            throw new InvalidOperationException("Publisher message transport is closed or at capacity.");
        }

        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Reject();
        return ValueTask.CompletedTask;
    }

    internal CancellationToken Attach()
    {
        if (Interlocked.Exchange(ref _attached, 1) != 0)
            throw new InvalidOperationException("A publisher message transport serves one session only.");

        return _closed.Token;
    }

    private bool Reject()
    {
        if (Interlocked.Exchange(ref _closing, 1) != 0)
            return false;

        _incoming.Writer.TryComplete();
        _outgoing.Writer.TryComplete();
        while (_incoming.Reader.TryRead(out _))
        {
        }
        while (_outgoing.Reader.TryRead(out _))
        {
        }

        _closed.Cancel();
        return false;
    }
}
