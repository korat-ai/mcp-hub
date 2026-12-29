using Korat.Cli.Connector;
using Sent = Korat.Relay.V1.NodeToGatewayMessage.PayloadOneofCase;

namespace Korat.Cli.Tests;

/// <summary>
/// An app stops <c>korat connect</c> before it has a session. Each case starts the real executable,
/// because what matters is what the app sees: the exit code and stderr.
/// </summary>
public sealed class ConnectorStopTests
{
    [Fact]
    public async Task While_the_hub_is_away()
    {
        await using var home = new KoratHome();
        // Nothing listens there, so the connector pauses between its attempts.
        var korat = Start(home, "http://127.0.0.1:1");
        await korat.SaysAsync("Cannot reach the hub");

        await AssertStopsQuietlyAsync(korat);
    }

    [Theory]
    [InlineData(Sent.Hello)]
    [InlineData(Sent.RequestSession)]
    public async Task While_the_hub_is_silent(Sent unanswered)
    {
        await using var hub = await FakeHub.StartAsync();
        await using var home = new KoratHome();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.Answer = message =>
        {
            if (message.PayloadCase != unanswered) return null;
            reached.TrySetResult();
            return [];
        };
        var korat = Start(home, hub.GrpcUrl);
        await reached.Task.WaitAsync(FakeHub.Deadline);

        await AssertStopsQuietlyAsync(korat);
    }

    private static RunningKorat Start(KoratHome home, string gateway)
    {
        new AppProfileStore(Path.Combine(home.KoratDirectory, "apps")).Save("claude", new AppProfile
        {
            HubUrl = gateway, GatewayUrl = gateway, TokenEndpoint = gateway + "/connect/token",
            ClientId = "client", RedirectUri = "http://127.0.0.1:1/callback",
            AccessToken = "access", RefreshToken = "refresh", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
            PublisherKeys = { ["files"] = "SHA256:" + new string('A', 43) },
        });
        return home.Start("connect", "files", "--agent", "claude");
    }

    private static async Task AssertStopsQuietlyAsync(RunningKorat korat)
    {
        var exitCode = await korat.InterruptAsync();
        korat.Process.WaitForExit(); // drains the redirected output

        Assert.True(exitCode == 0, $"exit {exitCode}\n{korat.Error}");
        Assert.DoesNotContain("Exception", korat.Error);
    }
}
