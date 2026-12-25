using Korat.Cli.Auth;
using Korat.Cli.Commands;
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
        if (OperatingSystem.IsWindows()) return; // no way to send Ctrl+C to another process
        await using var hub = await FakeHub.StartAsync();
        await using var home = new KoratHome();
        await hub.SignInAsync(home);
        var korat = home.Start(command);

        (await hub.NextConnectionAsync()).Drop();
        Assert.True((await hub.NextConnectionAsync()).IsOpen);

        Assert.Equal(0, await korat.InterruptAsync());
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

    private static LocalMcpServer Notes => new() { DisplayName = "notes", LaunchCommand = "cat" };
}
