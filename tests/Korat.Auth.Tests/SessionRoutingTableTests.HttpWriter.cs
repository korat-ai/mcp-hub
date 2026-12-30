using Korat.Cloud.Gateways;
using Korat.Domain;

namespace Korat.Auth.Tests;

public partial class SessionRoutingTableTests
{
    [Theory]
    [InlineData("withdraw")]
    [InlineData("replace")]
    [InlineData("stop")]
    public async Task HttpReplyWaitingForASiblingStaysWithItsOriginalReceiver(string outcome)
    {
        var (table, backplane, _, _) = NewTable();
        await using var routing = table;
        using var lifetime = new CancellationTokenSource();
        var connection = new ConnectionId("shared-receiver");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new FakeStreamWriter
        {
            BeforeWrite = () =>
            {
                entered.TrySetResult();
                return resume.Task;
            }
        };
        var replacement = new FakeStreamWriter();
        await table.RegisterAgentStreamAsync(connection, writer, default);
        var first = table.PushHttpCloudResponseAsync(new SessionId("other"), connection, "first"u8.ToArray(), default);
        var allowed = true;
        var checks = 0;
        Task<bool> queued;
        try
        {
            await entered.Task.WaitAsync(Deadline);
            queued = table.PushHttpCloudResponseAsync(RelaySession, connection, "second"u8.ToArray(), lifetime.Token,
                _ =>
                {
                    checks++;
                    return Task.FromResult(allowed);
                }, localWrite: new SessionRoutingTable.HttpLocalWrite(lifetime.Token, IsReply: true));
            Assert.False(queued.IsCompleted);
            Assert.Equal(0, checks);

            switch (outcome)
            {
                case "withdraw":
                    allowed = false;
                    break;
                case "replace":
                    await table.RegisterAgentStreamAsync(connection, replacement, default).WaitAsync(Deadline);
                    break;
                case "stop":
                    lifetime.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(Deadline));
                    break;
            }
            Assert.False(first.IsCompleted);
        }
        finally { resume.TrySetResult(); }

        Assert.True(await first.WaitAsync(Deadline));
        if (outcome != "stop") Assert.False(await queued.WaitAsync(Deadline));
        Assert.Equal(outcome == "withdraw" ? 1 : 0, checks);
        Assert.Equal("first\n", Assert.Single(writer.Written).Frame.Ciphertext.ToStringUtf8());
        Assert.Empty(replacement.Written);
        Assert.Empty(backplane.PublishedConn);

        // The same registration (or its replacement) still accepts a fresh frame.
        Assert.True(await table.PushHttpCloudResponseAsync(new SessionId("next"), connection, "next"u8.ToArray(),
            default).WaitAsync(Deadline));
        var current = outcome == "replace" ? replacement : writer;
        Assert.Equal("next\n", current.Written.Last().Frame.Ciphertext.ToStringUtf8());
    }
}
