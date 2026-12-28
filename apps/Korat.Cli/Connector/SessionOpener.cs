using Korat.Cli.Util;

namespace Korat.Cli.Connector;

/// <summary>Opens the app's sessions with one server, with what <see cref="ConnectorSetup"/> has stored.</summary>
/// <param name="publisherKey">The key to trust instead of the stored one.</param>
internal sealed class SessionOpener(
    AppProfileStore profiles, AppSignIn signIn, string server, string app, string? publisherKey)
{
    // Kept between attempts: a request that the owner denied must not come back as a new one.
    private string? _waitingFor;

    public async Task<IServerSession> OpenAsync(CancellationToken ct)
    {
        var profile = profiles.Load(app);
        var trustedKey = publisherKey ?? profile?.PublisherKeys.GetValueOrDefault(server)
            ?? throw new ConnectorException($"'{app}' is not set up to use '{server}'. {SetUp}", final: true);
        try
        {
            var hub = await EncryptedSession.ConnectAsync(app, signIn, ct);
            try
            {
                var admission = await EncryptedSession.RequestAsync(hub, server, _waitingFor, ct);
                if (admission.SessionId is { } sessionId)
                    return await EncryptedSession.EncryptAsync(hub, sessionId, server, trustedKey, ct);

                _waitingFor = admission.AccessRequestId!;
                throw new ConnectorException($"The owner of the Space has to allow '{app}' to use '{server}': " +
                    BrowserLauncher.BuildApproveUrl(profile!.HubUrl, _waitingFor));
            }
            catch
            {
                await hub.DisposeAsync();
                throw;
            }
        }
        catch (SignInEndedException ex)
        {
            throw new ConnectorException($"{ex.Message} {SetUp}", final: true);
        }
    }

    private string SetUp
    {
        get
        {
            var name = server.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ? server : $"\"{server}\"";
            return $"Run this in a terminal: korat connect {name} --agent {app} --setup";
        }
    }
}
