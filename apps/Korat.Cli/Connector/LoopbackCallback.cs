using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Korat.Cli.Connector;

/// <summary>
/// Receives the browser's return from the hub's consent page on a port of this computer (RFC 8252).
/// </summary>
internal sealed class LoopbackCallback : IDisposable
{
    private const string Path = "/callback";
    private const int MaxRequestBytes = 16 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly TcpListener _listener;

    private LoopbackCallback(TcpListener listener) => _listener = listener;

    public string RedirectUri => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}{Path}";

    /// <summary>Listens on the port of an earlier <paramref name="redirectUri"/>, or null when it is taken.</summary>
    public static LoopbackCallback? TryListenAgain(string redirectUri) =>
        Uri.TryCreate(redirectUri, UriKind.Absolute, out var uri) ? TryListen(uri.Port) : null;

    public static LoopbackCallback Listen() =>
        TryListen(0) ?? throw new ConnectorException("This computer allows no local port for the browser to return to.", final: true);

    private static LoopbackCallback? TryListen(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            listener.Start();
            return new LoopbackCallback(listener);
        }
        catch (SocketException)
        {
            listener.Dispose();
            return null;
        }
    }

    /// <summary>
    /// Waits for the authorization code. Requests without <paramref name="state"/> are not from
    /// the page that was opened, and are turned away.
    /// </summary>
    public async Task<string> WaitForCodeAsync(string state, CancellationToken ct)
    {
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var done = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var accepting = AcceptAsync();
        try
        {
            return await answer.Task.WaitAsync(ct);
        }
        finally
        {
            done.Cancel();
            await accepting;
        }

        async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(done.Token);
                    // Not one after another: browsers also open connections that they do not use.
                    _ = ServeAsync(client);
                }
            }
            catch (OperationCanceledException) { }
        }

        async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(RequestTimeout);
                    var stream = client.GetStream();
                    var target = await ReadTargetAsync(stream, timeout.Token);
                    var query = target?.StartsWith(Path + "?", StringComparison.Ordinal) == true
                        ? Parse(target[(Path.Length + 1)..]) : [];
                    if (query.GetValueOrDefault("state") != state)
                    {
                        await RespondAsync(stream, "404 Not Found", "Nothing here.", timeout.Token);
                        return;
                    }

                    var code = query.GetValueOrDefault("code");
                    await RespondAsync(stream, "200 OK", code is null
                        ? "The app was not signed in. You can close this page."
                        : "The app is signed in. You can close this page and return to the terminal.", timeout.Token);
                    if (code is not null)
                        answer.TrySetResult(code);
                    else
                        answer.TrySetException(new ConnectorException(query.GetValueOrDefault("error") == "access_denied"
                            ? "The sign-in was declined in the browser."
                            : $"The hub refused the sign-in: {ConnectorException.Quote(query.GetValueOrDefault("error") ?? "no reason given")}.",
                            final: true));
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
                {
                    // The browser went away.
                }
            }
        }
    }

    private static async Task<string?> ReadTargetAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxRequestBytes];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), ct);
            if (read == 0) return null;
            length += read;
            if (buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8) < 0) continue;

            var line = Encoding.ASCII.GetString(buffer, 0, buffer.AsSpan(0, length).IndexOf("\r\n"u8)).Split(' ');
            return line is ["GET", var target, _] ? target : null;
        }
        return null;
    }

    private static Dictionary<string, string> Parse(string query)
    {
        var values = new Dictionary<string, string>();
        foreach (var pair in query.Split('&'))
        {
            var parts = pair.Split('=', 2);
            values[Decode(parts[0])] = parts.Length == 2 ? Decode(parts[1]) : "";
        }
        return values;

        static string Decode(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));
    }

    private static async Task RespondAsync(NetworkStream stream, string status, string text, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes($"<!doctype html><meta charset=utf-8><title>Korat</title><p>{text}</p>");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\nConnection: close\r\n\r\n"), ct);
        await stream.WriteAsync(body, ct);
    }

    public void Dispose() => _listener.Dispose();
}
