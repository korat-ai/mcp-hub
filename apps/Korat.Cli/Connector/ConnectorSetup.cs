using System.Text;
using System.Text.Json;
using Korat.Cli.Auth;
using Korat.Cli.Gateway;
using Korat.Cli.Util;

namespace Korat.Cli.Connector;

/// <summary>
/// What a person does once for an app and a server: sign the app in, let the owner of the Space
/// allow it, and trust the key of the computer that runs the server. An MCP app that starts the
/// connector shows no questions, so none of this can happen later.
/// </summary>
internal sealed class ConnectorSetup(AppProfileStore profiles, AppSignIn signIn, TextWriter output, Action<string> browse)
{
    internal TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(3);

    /// <param name="publisherKey">The fingerprint that the person was given for the server's computer, if any.</param>
    public async Task RunAsync(
        string server, string app, string hubUrl, string gatewayUrl, string? publisherKey, CancellationToken ct)
    {
        await using var hub = await ConnectAsync(app, hubUrl, gatewayUrl, ct);
        var sessionId = await GetPermissionAsync(hub, server, app, hubUrl, ct);

        var remembered = profiles.Load(app)!.PublisherKeys.GetValueOrDefault(server);
        await using var session = await EncryptedSession.EncryptAsync(hub, sessionId, server, publisherKey ?? remembered, ct);
        using (await profiles.LockAsync(app, ct))
        {
            var profile = profiles.Load(app)!;
            profile.PublisherKeys[server] = session.PublisherKey;
            profiles.Save(app, profile);
        }

        output.WriteLine();
        output.WriteLine($"'{app}' can now use '{server}' with end-to-end encryption.");
        output.WriteLine();
        output.WriteLine($"  Publisher key: {session.PublisherKey}");
        if (publisherKey is null && remembered is null)
        {
            output.WriteLine("  This key was accepted because it is the first one. To be sure that nobody is in between,");
            output.WriteLine($"  run `korat status` on the computer that runs '{server}' and compare the keys.");
        }
        output.WriteLine();
        output.WriteLine("Add this to the MCP settings of the app:");
        output.WriteLine();
        output.WriteLine(Settings(server, app));
    }

    private async Task<NodeGatewayConnection> ConnectAsync(string app, string hubUrl, string gatewayUrl, CancellationToken ct)
    {
        using (await profiles.LockAsync(app, ct))
        {
            if (profiles.Load(app) is { } profile && CloudOrigin.Same(profile.HubUrl, hubUrl) && profile.GatewayUrl != gatewayUrl)
                profiles.Save(app, profile with { GatewayUrl = gatewayUrl });
        }

        if (profiles.Load(app) is { } known && CloudOrigin.Same(known.HubUrl, hubUrl))
        {
            try
            {
                return await EncryptedSession.ConnectAsync(app, signIn, ct);
            }
            catch (SignInEndedException ex)
            {
                output.WriteLine(ex.Message);
            }
        }

        output.WriteLine($"Sign '{app}' in at {hubUrl}. Your browser opens this address:");
        await signIn.SignInAsync(app, hubUrl, gatewayUrl, address =>
        {
            output.WriteLine($"  {address}");
            browse(address);
        }, ct);
        output.WriteLine("Signed in.");
        return await EncryptedSession.ConnectAsync(app, signIn, ct);
    }

    private async Task<string> GetPermissionAsync(
        NodeGatewayConnection hub, string server, string app, string hubUrl, CancellationToken ct)
    {
        string? waitingFor = null;
        while (true)
        {
            var admission = await EncryptedSession.RequestAsync(hub, server, waitingFor, ct);
            if (admission.SessionId is { } sessionId) return sessionId;
            if (admission.AccessRequestId != waitingFor)
            {
                waitingFor = admission.AccessRequestId!;
                var address = BrowserLauncher.BuildApproveUrl(hubUrl, waitingFor);
                output.WriteLine($"Allow '{app}' to use '{server}' here:");
                output.WriteLine($"  {address}");
                browse(address);
            }
            await Task.Delay(PollInterval, ct);
            // The hub closes a stream that is silent for too long.
            await hub.SendHeartbeatAsync(ct);
        }
    }

    /// <summary>In the form that most MCP apps read.</summary>
    private static string Settings(string server, string app)
    {
        // An app that was not started from a terminal rarely knows where korat is.
        var program = Environment.ProcessPath is { } path && Path.GetFileNameWithoutExtension(path) != "dotnet" ? path : "korat";
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new() { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartObject();
            json.WriteStartObject("mcpServers");
            json.WriteStartObject(server);
            json.WriteString("command", program);
            json.WriteStartArray("args");
            foreach (var argument in new[] { "connect", server, "--agent", app })
                json.WriteStringValue(argument);
            json.WriteEndArray();
            json.WriteEndObject();
            json.WriteEndObject();
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
