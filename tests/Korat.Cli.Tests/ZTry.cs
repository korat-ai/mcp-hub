using Korat.Cli.Commands;
using Korat.Cli.Service;
namespace Korat.Cli.Tests;
public sealed class ZTry
{
    [Theory]
    [InlineData(false, "Ctrl+C")] [InlineData(true, "Ctrl+C")] [InlineData(false, "Ctrl+Break")] [InlineData(true, "Ctrl+Break")]
    public async Task Go(bool update, string key)
    {
        await using var home = new KoratHome();
        await using var release = await MadeUpRelease.StartAsync(home);
        await using var hub = await FakeHub.StartAsync();
        await hub.SignInAsync(home, new LocalMcpServer { DisplayName = "practice", LaunchArguments = "ignore-stdin", LaunchCommand = Path.Combine(AppContext.BaseDirectory, "PublisherTestChild.exe") });
        var publisher = home.Start("service", "run");
        var connection = await hub.NextConnectionAsync();
        if (update) Assert.Equal(0, (await release.UpdateAsync("pwsh.exe")).ExitCode);
        await connection.SendFrameAsync("a", "practice", "hello\n");
        await connection.ReadUntilAsync("a", "READY");
        try { Assert.Equal(0, await publisher.PressAsync(key)); }
        catch (Exception e) { Assert.Fail(e.Message + "\n" + publisher.Output + "\n" + publisher.Error); }
    }
}
