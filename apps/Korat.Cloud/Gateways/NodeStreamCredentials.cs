using System.Collections.Concurrent;

namespace Korat.Cloud.Gateways;

/// <summary>
/// The open runtime and agent streams of this instance, by the credential that opened them.
///
/// A gRPC stream presents its token once, at Hello, and then lives for days. Without this list a
/// revoked CLI token would keep publishing servers and opening sessions until the process
/// restarted, and so would an app whose access the owner removed. Revocation closes the streams of this instance at once; streams on other instances
/// close when <see cref="NodeGatewayService"/> next rechecks their credential.
/// </summary>
public sealed class NodeStreamCredentials
{
    private readonly ConcurrentDictionary<Guid, Stream> _streams = new();

    private sealed record Stream(Guid? CliUserId, string Credential, CancellationTokenSource Lifetime);

    /// <summary>
    /// Lists a stream opened with a CLI token until the result is disposed. Cancelling
    /// <paramref name="lifetime"/> ends the stream; dispose the registration before it.
    /// </summary>
    public IDisposable Track(Guid userId, Guid cliTokenId, CancellationTokenSource lifetime) =>
        Track(new(userId, CliToken(cliTokenId), lifetime));

    /// <summary>The same for the stream of an app, by the OAuth authorization behind it.</summary>
    public IDisposable TrackApp(string authorizationId, CancellationTokenSource lifetime) =>
        Track(new(null, App(authorizationId), lifetime));

    /// <summary>Ends every stream opened with this CLI token.</summary>
    public void CloseForToken(Guid cliTokenId) => Close(s => s.Credential == CliToken(cliTokenId));

    /// <summary>Ends every stream opened with any CLI token of this user.</summary>
    public void CloseForUser(Guid userId) => Close(s => s.CliUserId == userId);

    /// <summary>Ends every stream of the app that holds this OAuth authorization.</summary>
    public void CloseForApp(string authorizationId) => Close(s => s.Credential == App(authorizationId));

    private static string CliToken(Guid id) => $"cli:{id:N}";
    private static string App(string authorizationId) => $"app:{authorizationId}";

    private Registration Track(Stream stream)
    {
        var id = Guid.NewGuid();
        _streams[id] = stream;
        return new Registration(this, id);
    }

    private void Close(Func<Stream, bool> matches)
    {
        foreach (var stream in _streams.Values.Where(matches))
        {
            try
            {
                // Not Cancel(): that would run the stream's teardown on the caller's thread.
                _ = stream.Lifetime.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
                // The stream ended by itself in the meantime.
            }
        }
    }

    private sealed class Registration(NodeStreamCredentials owner, Guid id) : IDisposable
    {
        public void Dispose() => owner._streams.TryRemove(id, out _);
    }
}
