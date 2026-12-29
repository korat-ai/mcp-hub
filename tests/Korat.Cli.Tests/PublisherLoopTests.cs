using Grpc.Core;
using Korat.Cli.Auth;
using Korat.Cli.Commands;
using Korat.Relay.V1;
using Microsoft.AspNetCore.Http;
using Kind = Korat.Relay.V1.NodeToGatewayMessage.PayloadOneofCase;

namespace Korat.Cli.Tests;

/// <summary>
/// The reconnect loops of <c>korat service run</c> and <c>korat up</c>. Each case starts the real
/// executable against a hub on loopback, because what matters is whether the process survives and
/// how it exits.
/// </summary>
public sealed class PublisherLoopTests
{
    [Theory]
    [InlineData("service", "run")]
    [InlineData("up")]
    public async Task A_lost_connection_does_not_turn_a_clean_stop_into_a_failure(params string[] command)
    {
        await using var hub = await FakeHub.StartAsync();
        await using var home = new KoratHome();
        await hub.SignInAsync(home);
        var korat = home.Start(command);

        (await hub.NextConnectionAsync()).Drop();
        Assert.True((await hub.NextConnectionAsync()).IsOpen);

        Assert.Equal(0, await korat.InterruptAsync());
    }

    [SkippableTheory]
    [InlineData("service", "run")]
    [InlineData("up")]
    public async Task A_service_manager_stops_it_together_with_its_MCP_servers(params string[] command)
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows has no SIGTERM, see WindowsStopTests");
        await using var hub = await FakeHub.StartAsync();
        await using var home = new KoratHome();
        // Tells its process id, then ignores that its stdin was closed.
        var script = Path.Combine(home.Directory, "stubborn-mcp");
        await File.WriteAllTextAsync(script, "#!/bin/sh\necho $$\nexec sleep 300\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await hub.SignInAsync(home, new LocalMcpServer { DisplayName = "stubborn", LaunchCommand = script });
        var korat = home.Start(command);
        var connection = await hub.NextConnectionAsync();
        await korat.SaysAsync("'stubborn'");
        await connection.SendFrameAsync("a", "stubborn", "hello\n");
        var server = int.Parse(await connection.ReadUntilAsync("a", "\n"));
        Assert.True(IsRunning(server));

        Assert.Equal(0, await korat.TerminateAsync());

        Assert.False(IsRunning(server));

        static bool IsRunning(int processId)
        {
            try { using var process = System.Diagnostics.Process.GetProcessById(processId); return !process.HasExited; }
            catch (ArgumentException) { return false; }
        }
    }

    [Theory]
    [InlineData("service", "run")]
    [InlineData("up")]
    public async Task A_config_that_breaks_while_connecting_does_not_end_the_process(params string[] command)
    {
        await using var hub = await FakeHub.StartAsync();
        await using var home = new KoratHome();
        await hub.SignInAsync(home);
        var broken = false;
        hub.Answer = message =>
        {
            if (message.PayloadCase == Kind.Hello && !broken)
            {
                broken = true;
                File.WriteAllText(home.ConfigPath, "{ broken");
            }
            return null;
        };
        var korat = home.Start(command);

        var connection = await hub.NextConnectionAsync();
        await korat.SaysAsync("Could not save the Space id");

        // The stream is still served, and the next one is opened as usual.
        connection.Drop();
        Assert.True((await hub.NextConnectionAsync()).IsOpen);
        Assert.False(korat.Process.HasExited);
    }

    [Theory]
    [InlineData("service", "run")]
    [InlineData("up")]
    public async Task A_sign_in_provider_that_hangs_does_not_end_the_process(params string[] command)
    {
        await using var hub = await FakeHub.StartAsync();
        hub.Rest = context => context.Request.Path.StartsWithSegments("/.well-known")
            ? context.Response.WriteAsJsonAsync(new { token_endpoint = $"{hub.CloudUrl}/token" })
            : Task.Delay(Timeout.Infinite, context.RequestAborted);
        await using var home = new KoratHome();
        await hub.SignInAsync(home);
        var korat = home.Start(command);
        var connection = await hub.NextConnectionAsync();

        await new CredentialStore(home.KoratDirectory).SaveAsync(
            new CliCredentials("expired", "openid", DateTimeOffset.UtcNow.AddMinutes(-5), hub.CloudUrl, "refresh", hub.CloudUrl));
        connection.Drop();

        // The refresh gives up after 15 seconds. The hub decides about the old token.
        Assert.Equal("Bearer expired", (await hub.NextConnectionAsync()).Authorization);
        Assert.False(korat.Process.HasExited);
    }

    [Fact]
    public async Task A_server_added_during_the_first_sync_is_published()
    {
        await using var hub = await FakeHub.StartAsync();
        await using var home = new KoratHome();
        await hub.SignInAsync(home);
        hub.Answer = message =>
        {
            if (message.PayloadCase == Kind.SyncMcpServers)
                home.Config.Save(hub.Identity(Notes));
            return null;
        };
        home.Start("service", "run");

        var connection = await hub.NextConnectionAsync();

        Assert.Equal("notes", (await connection.NextAsync(Kind.PublishMcpServer)).PublishMcpServer.DisplayName);
    }

    [Fact]
    public async Task The_daemon_moves_to_the_hub_that_korat_login_switched_to()
    {
        await using var first = await FakeHub.StartAsync();
        await using var second = await FakeHub.StartAsync();
        await using var home = new KoratHome();
        await first.SignInAsync(home, Notes);
        home.Start("service", "run");
        var before = await first.NextConnectionAsync();
        await before.NextAsync(Kind.SyncMcpServers);

        await second.SignInAsync(home, Notes);

        var after = await second.NextConnectionAsync();
        Assert.Equal("Bearer " + second.Token, after.Authorization);
        Assert.Equal(before.Hello.NodeId, after.Hello.NodeId);
        Assert.Equal("notes", Assert.Single((await after.NextAsync(Kind.SyncMcpServers)).SyncMcpServers.Servers).DisplayName);
        await before.Ended;
    }

    [Theory]
    [InlineData("service", "run")]
    [InlineData("up")]
    public async Task A_reconnect_never_shows_one_hub_the_token_of_another(params string[] command)
    {
        await using var first = await FakeHub.StartAsync();
        await using var second = await FakeHub.StartAsync();
        await using var home = new KoratHome();
        await first.SignInAsync(home, Notes);
        var korat = home.Start(command);
        var connection = await first.NextConnectionAsync();

        // Half of a sign-in: the credentials are for the second hub, config.json is not.
        await new CredentialStore(home.KoratDirectory).SaveAsync(second.Credentials());
        connection.Drop();
        await korat.SaysAsync("signed in to " + second.CloudUrl);
        home.Config.Save(second.Identity(Notes));

        Assert.Equal("Bearer " + second.Token, (await second.NextConnectionAsync()).Authorization);
        Assert.Equal(["Bearer " + first.Token], first.Authorizations);
    }

    [Fact]
    public async Task Editing_config_json_alone_does_not_move_the_daemon()
    {
        await using var first = await FakeHub.StartAsync();
        await using var second = await FakeHub.StartAsync();
        await using var home = new KoratHome();
        await first.SignInAsync(home);
        home.Start("service", "run");
        var connection = await first.NextConnectionAsync();
        await connection.NextAsync(Kind.SyncMcpServers);

        // The new server still reaches the connected hub, so the daemon has read the change.
        home.Config.Save(second.Identity(Notes));
        Assert.Equal("notes", (await connection.NextAsync(Kind.PublishMcpServer)).PublishMcpServer.DisplayName);
        connection.Drop();

        Assert.Equal("Bearer " + first.Token, (await first.NextConnectionAsync()).Authorization);
        Assert.Empty(second.Authorizations);
    }

    [Theory]
    [InlineData("service", "run")]
    [InlineData("up")]
    public async Task A_revoked_sign_in_stops_the_publisher_and_asks_to_sign_in_again(params string[] command)
    {
        await using var hub = await FakeHub.StartAsync();
        await using var home = new KoratHome();
        await hub.SignInAsync(home);
        var korat = home.Start(command);
        var connection = await hub.NextConnectionAsync();

        hub.Answer = Refuse;
        connection.Drop(StatusCode.Unauthenticated);

        await korat.SaysAsync("Run `korat login` to sign in again.");
        if (command is ["service", ..] && OperatingSystem.IsWindows())
        {
            Assert.Equal("Bearer " + hub.Token, (await hub.NextConnectionAsync()).Authorization); // the refused one
            hub.Answer = _ => null;
            await WaitsForASignInAsync(korat, hub, home);
        }
        else
        {
            await korat.Process.WaitForExitAsync().WaitAsync(FakeHub.Deadline);
            Assert.Equal(1, korat.Process.ExitCode);
            Assert.Equal(2, hub.Authorizations.Count);
        }
    }

    [Fact]
    public async Task A_service_without_a_sign_in_asks_for_one()
    {
        await using var hub = await FakeHub.StartAsync();
        await using var home = new KoratHome();
        var korat = home.Start("service", "run");

        await korat.SaysAsync("Not authenticated. Run `korat login` first.");
        if (OperatingSystem.IsWindows())
        {
            await WaitsForASignInAsync(korat, hub, home);
        }
        else
        {
            await korat.Process.WaitForExitAsync().WaitAsync(FakeHub.Deadline);
            Assert.Equal(1, korat.Process.ExitCode);
        }
    }

    /// <summary>Windows opens a window for every start of the service, so there it does not end and start again.</summary>
    private static async Task WaitsForASignInAsync(RunningKorat korat, FakeHub hub, KoratHome home)
    {
        var asked = hub.Authorizations.Count;
        await Task.Delay(TimeSpan.FromSeconds(6)); // it has looked for a new sign-in by then
        Assert.False(korat.Process.HasExited);
        Assert.Equal(asked, hub.Authorizations.Count);

        home.Config.Save(hub.Identity());
        await new CredentialStore(home.KoratDirectory).SaveAsync(hub.Credentials() with { AccessToken = "new" });
        var connection = await hub.NextConnectionAsync();
        Assert.Equal("Bearer new", connection.Authorization);
        await connection.NextAsync(Kind.SyncMcpServers);
        Assert.Equal(asked + 1, hub.Authorizations.Count);
    }

    [SkippableFact]
    public async Task A_service_that_starts_replaces_the_one_that_runs()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "a service manager keeps it single elsewhere");
        await using var hub = await FakeHub.StartAsync();
        await using var home = new KoratHome();
        await hub.SignInAsync(home);
        var first = home.Start("service", "run");
        await (await hub.NextConnectionAsync()).NextAsync(Kind.SyncMcpServers);

        var second = home.Start("service", "run");

        await (await hub.NextConnectionAsync()).NextAsync(Kind.SyncMcpServers);
        Assert.True(first.Process.HasExited);
        Assert.False(second.Process.HasExited);
    }

    [Fact]
    public async Task A_new_sign_in_outlives_the_revoked_one()
    {
        await using var hub = await FakeHub.StartAsync();
        await using var home = new KoratHome();
        await hub.SignInAsync(home);
        var korat = home.Start("service", "run");
        var connection = await hub.NextConnectionAsync();

        await new CredentialStore(home.KoratDirectory).SaveAsync(hub.Credentials() with { AccessToken = "new" });
        connection.Drop(StatusCode.Unauthenticated);

        Assert.Equal("Bearer new", (await hub.NextConnectionAsync()).Authorization);
        Assert.False(korat.Process.HasExited);
    }

    [Fact]
    public async Task A_refused_hello_alone_is_retried()
    {
        // The hub also refuses while it cannot reach the sign-in provider to check the token.
        await using var hub = await FakeHub.StartAsync();
        await using var home = new KoratHome();
        await hub.SignInAsync(home);
        hub.Answer = Refuse;
        var korat = home.Start("service", "run");

        await korat.SaysAsync("The gateway refused this runtime: Invalid node auth token. Run `korat login`");
        hub.Answer = _ => null;

        // The refused streams are listed too, so wait for the one that got its hello.
        await korat.SaysAsync("online ->");
    }

    [SkippableFact]
    public async Task A_command_outside_the_daemons_own_PATH_is_found()
    {
        Skip.If(OperatingSystem.IsWindows(), "the MCP server is a shell script");
        await using var hub = await FakeHub.StartAsync();
        await using var home = new KoratHome();
        var command = Path.Combine(home.Directory, ".local", "bin", "notes-mcp");
        Directory.CreateDirectory(Path.GetDirectoryName(command)!);
        await File.WriteAllTextAsync(command, "#!/bin/sh\nexec cat\n");
        File.SetUnixFileMode(command, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        home.Environment["PATH"] = "/usr/bin:/bin"; // what a service manager hands over
        await hub.SignInAsync(home, new LocalMcpServer { DisplayName = "notes", LaunchCommand = "notes-mcp" });
        var korat = home.Start("service", "run");
        var connection = await hub.NextConnectionAsync();
        await korat.SaysAsync("sync ack: 'notes'");

        await connection.SendFrameAsync("a", "notes", "hello\n");

        Assert.Equal("hello\n", await connection.ReadUntilAsync("a", "\n"));
    }

    private static IEnumerable<GatewayToNodeMessage>? Refuse(NodeToGatewayMessage message) =>
        message.PayloadCase == Kind.Hello ? [FakeHub.Deny("Invalid node auth token")] : null;

    private static LocalMcpServer Notes => new() { DisplayName = "notes", LaunchCommand = "cat" };
}
