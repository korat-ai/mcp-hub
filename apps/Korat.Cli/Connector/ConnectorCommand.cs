using System.CommandLine;
using System.CommandLine.Invocation;
using Korat.Cli.Auth;
using Korat.Cli.Commands;
using Korat.Cli.Util;

namespace Korat.Cli.Connector;

/// <summary>
/// <c>korat connect</c>: an MCP server on stdio for an app on this computer, end-to-end encrypted
/// to the computer that runs the real one. The earlier implementation in
/// <see cref="Commands.ConnectCommand"/> is no longer reachable from the command line.
/// </summary>
public static class ConnectorCommand
{
    private const string DefaultHub = "https://my.korat.ai";
    private const string KeyPrefix = "SHA256:";
    private static readonly TimeSpan SetupTimeout = TimeSpan.FromMinutes(10);

    public static Command Create()
    {
        var command = new Command("connect",
            "Use a published MCP server from an app on this computer with end-to-end encryption: the hub " +
            "relays the messages and cannot read them. Run it once with --setup, then let the app start it.");
        var server = new Argument<string>("server-name", "Name of the MCP server in your Space");
        var agent = new Option<string>("--agent",
            "Name of the app, for example claude. Each app has its own sign-in and its own permissions.") { IsRequired = true };
        var setup = new Option<bool>("--setup",
            "Sign the app in, ask for permission and check the server's key. Needs a browser.");
        var key = new Option<string?>("--publisher-key",
            $"Trust only this key ({KeyPrefix}…). `korat status` shows it on the computer that runs the server.");
        var cloud = new Option<string?>("--cloud",
            $"With --setup: the hub. Defaults to the one in use on this computer, or {DefaultHub}.");
        var grpc = new Option<string?>("--grpc", "With --setup: the hub's relay gateway, when it is not at the usual port.");
        var noBrowser = new Option<bool>("--no-browser", "With --setup: only print the addresses to open.");
        command.AddArgument(server);
        foreach (var option in new Option[] { agent, setup, key, cloud, grpc, noBrowser })
            command.AddOption(option);

        command.SetHandler(async (InvocationContext context) =>
        {
            var arguments = context.ParseResult;
            var name = arguments.GetValueForArgument(server);
            var app = arguments.GetValueForOption(agent)!;
            var publisherKey = arguments.GetValueForOption(key);
            using var stop = new CancellationTokenSource();
            using var signals = new ShutdownSignals(stop);
            ProgramFile.LoadAll();
            try
            {
                if (!AppProfileStore.IsValidName(app))
                    throw new ConnectorException("The name after --agent can have lowercase letters, digits, '-' and '_'.", final: true);
                if (publisherKey is not null && !IsKey(publisherKey))
                    throw new ConnectorException($"A publisher key looks like {KeyPrefix} and 43 more characters.", final: true);

                using var http = AppSignIn.CreateHttpClient();
                var profiles = new AppProfileStore();
                var signIn = new AppSignIn(http, profiles);
                if (arguments.GetValueForOption(setup))
                {
                    context.ExitCode = await SetUpAsync(profiles, signIn, name, app, publisherKey,
                        arguments.GetValueForOption(cloud), arguments.GetValueForOption(grpc),
                        arguments.GetValueForOption(noBrowser), stop);
                    return;
                }

                using var output = ConnectorOutput.Open();
                context.ExitCode = await new Connector(
                    new SessionOpener(profiles, signIn, name, app, publisherKey).OpenAsync,
                    Console.OpenStandardInput(), output, Console.Error).RunAsync(stop.Token);
            }
            catch (ConnectorException ex)
            {
                Console.Error.WriteLine(ex.Message);
                context.ExitCode = 1;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // Ctrl+C, or the app stops its servers.
            }
        });
        return command;
    }

    private static async Task<int> SetUpAsync(
        AppProfileStore profiles, AppSignIn signIn, string server, string app, string? publisherKey,
        string? cloud, string? grpc, bool noBrowser, CancellationTokenSource stop)
    {
        var (hubUrl, gatewayUrl) = Hub(profiles.Load(app), cloud, grpc);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        timeout.CancelAfter(SetupTimeout);
        try
        {
            await new ConnectorSetup(profiles, signIn, Console.Out, noBrowser ? _ => { } : BrowserLauncher.TryOpen)
                .RunAsync(server, app, hubUrl, gatewayUrl, publisherKey, timeout.Token);
            return 0;
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            Console.Error.WriteLine("Nobody answered in the browser. Run the same command again to continue.");
            return 1;
        }
    }

    /// <summary>The hub from the command line, or else the one that this app or this computer uses.</summary>
    private static (string HubUrl, string GatewayUrl) Hub(AppProfile? profile, string? cloud, string? grpc)
    {
        if (cloud is not null && !CloudOrigin.TryParse(cloud, out _))
            throw new ConnectorException($"--cloud is not a web address: {cloud}", final: true);
        var known = new List<(string HubUrl, string GatewayUrl)>();
        if (profile is not null)
            known.Add((profile.HubUrl, profile.GatewayUrl));
        // Without a sign-in, config.json names a development hub that nobody chose.
        if (new CredentialStore().Exists && new LocalIdentityStore().LoadOrCreate() is var identity)
            known.Add((identity.CloudUrl, identity.CloudGrpcUrl));

        var hubUrl = (cloud ?? known.FirstOrDefault().HubUrl ?? DefaultHub).TrimEnd('/');
        var gatewayUrl = grpc is null ? known.FirstOrDefault(k => CloudOrigin.Same(k.HubUrl, hubUrl)).GatewayUrl : null;
        return (hubUrl, string.IsNullOrWhiteSpace(gatewayUrl) ? LoginCommand.ResolveGrpcUrl(hubUrl, grpc) : gatewayUrl);
    }

    private static bool IsKey(string text) =>
        text.StartsWith(KeyPrefix, StringComparison.Ordinal) && text.Length == KeyPrefix.Length + 43;
}
