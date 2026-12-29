using Korat.Cli.Commands;

namespace Korat.Cli.Tests;

/// <summary>
/// Р24: `korat connect` no longer acts as an MCP consumer.
///
/// <para>Every consumer mode authenticated with <c>~/.korat/credentials</c> — one token per
/// machine — so the cloud saw one consumer identity regardless of which agent was calling.
/// Permissions issued "to an agent" were permissions to the machine. Р25 closed the matching
/// entrance on the server; leaving this side working would only move the failure later and make
/// it less legible.</para>
///
/// <para>The pair of tests matters more than either alone. A gate that refuses everything would
/// satisfy the first test and silently break the publisher path, which is the CLI's actual job.
/// </para>
/// </summary>
public sealed class ConnectConsumerModeDisabledTests
{
    [Fact]
    public void ConnectCommand_DoesNotRegisterTheBridgeFlag()
    {
        Assert.DoesNotContain(ConnectCommand.Create().Options, option => option.HasAlias("--bridge"));
    }

    [Theory]
    // --bridge: long-lived stdio transport for an MCP client.
    [InlineData(true, false, null, false)]
    // --space: the local aggregator.
    [InlineData(false, true, null, false)]
    // --send: one-shot tool call.
    [InlineData(false, false, "hello", false)]
    // --wait-response on its own.
    [InlineData(false, false, null, true)]
    public void ConsumerFlags_AreRecognisedAsConsumerMode(bool bridge, bool space, string? send, bool waitResponse)
    {
        Assert.True(ConnectCommand.IsConsumerMode(bridge, space, send, waitResponse));
    }

    [Fact]
    public void PublisherInvocation_IsNotCaughtByTheGate()
    {
        // No consumer flag at all — this is the shape the publisher/one-shot-session path uses,
        // and it must keep working.
        Assert.False(ConnectCommand.IsConsumerMode(bridge: false, space: false, send: null, waitResponse: false));
    }

    // The next two start the real executable. `korat connect` is the encrypted connector now, and
    // it has none of the retired options: an old configuration must stop, not run in another way.
    [Theory]
    [InlineData("--bridge")]
    [InlineData("--space")]
    [InlineData("--send", "hello")]
    [InlineData("--e2e=off")]
    [InlineData("--e2e=require")]
    public async Task ARetiredOption_StopsTheCommand(params string[] retired)
    {
        await using var home = new KoratHome();

        var run = await home.RunAsync(["connect", "files", "--agent", "claude", .. retired]);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains(retired[0].Split('=')[0], run.Error);
    }

    [Fact]
    public async Task Help_DescribesTheEncryptedConnector()
    {
        await using var home = new KoratHome();

        var help = string.Join(' ', (await home.RunAsync("connect", "--help")).Output
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        Assert.Contains("end-to-end encryption", help);
        Assert.Contains("--setup", help);
        Assert.DoesNotContain("--e2e", help);
        Assert.DoesNotContain("--bridge", help);
    }
}
