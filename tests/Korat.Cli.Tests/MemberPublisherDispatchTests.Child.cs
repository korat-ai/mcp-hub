using System.Diagnostics;
using System.Globalization;
using System.Text;
using Google.Protobuf;
using Korat.Domain.Persistence;

namespace Korat.Cli.Tests;

public sealed partial class MemberPublisherDispatchTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lease_expiry_stops_the_real_local_child_without_a_bridge_shutdown(bool serviceMode)
    {
        // Drive the command's dispatch method with an in-memory gateway and a
        // single inert byte. The standalone child has no protocol or network.
        await using var fixture = new Fixture("ignore-stdin", useTestChild: true);
        var offer = Offer();
        await fixture.DispatchAsync(serviceMode, new() { MemberDispatchOffer = offer });
        var check = await fixture.NextCheckAsync(offer);
        await fixture.DispatchAsync(serviceMode, new()
        {
            MemberDispatchDecision = Allow(check, ByteString.CopyFrom(1), requestStopReceipt: true)
        });

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var line = new StringBuilder();
        do
        {
            var output = await fixture.NextMemberOutputAsync(deadline.Token);
            Assert.Equal(offer.OfferId, output.LeaseId);
            Assert.Equal(offer.SessionId, output.Frame.SessionId);
            line.Append(output.Frame.Ciphertext.ToStringUtf8());
        }
        while (line[^1] != '\n');

        const string prefix = "READY ";
        Assert.StartsWith(prefix, line.ToString());
        var pid = int.Parse(line.ToString()[prefix.Length..], CultureInfo.InvariantCulture);
        using var child = Process.GetProcessById(pid);
        if (OperatingSystem.IsWindows()) _ = child.SafeHandle;
        Assert.False(child.HasExited);

        var exitedAtReceipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.StopCompletion = () =>
        {
            exitedAtReceipt.TrySetResult(child.HasExited);
            return Task.CompletedTask;
        };
        fixture.Clock.Elapse(MemberDispatchProtocol.Lifetime);
        fixture.Clock.FireDueTimers();
        Assert.Equal(offer.SessionId, await fixture.NextClosedAsync());

        // No global shutdown, explicit close, disconnect or second input can
        // cause this exit. The child's own watchdog only expires after 30s.
        await child.WaitForExitAsync(deadline.Token);
        Assert.True(child.HasExited);
        Assert.True(await exitedAtReceipt.Task.WaitAsync(deadline.Token));
        AssertReceipt(fixture, offer);
        Assert.Equal(0, fixture.Bridge.ActiveSessionCount);
        fixture.AssertNoReplies();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Expiry_and_shutdown_both_account_for_a_launch_in_flight(bool expireFirst, bool launchFails)
    {
        using var release = new ManualResetEventSlim();
        await using var fixture = new Fixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.BeforeLaunch = () =>
        {
            entered.TrySetResult();
            release.Wait();
            if (launchFails) throw new IOException("No child was returned");
        };

        var offer = Offer();
        var pending = fixture.OfferAsync(offer);
        Task shutdown;
        try
        {
            fixture.Decide(Allow(await fixture.NextCheckAsync(offer), FirstRequest));
            await entered.Task.WaitAsync(TestDeadline);
            fixture.Clock.Elapse(MemberDispatchProtocol.Lifetime);
            if (expireFirst) fixture.Clock.FireDueTimers();
            shutdown = fixture.Bridge.ShutdownAllAsync();
            if (!expireFirst) fixture.Clock.FireDueTimers();
            Assert.Equal(offer.SessionId, await fixture.NextClosedAsync());
            Assert.False(shutdown.IsCompleted);
        }
        finally
        {
            release.Set();
        }

        await shutdown.WaitAsync(TestDeadline);
        if (!launchFails) Assert.Equal(1, Assert.Single(fixture.Processes).DisposeCount);
        await pending.WaitAsync(TestDeadline);
        fixture.AssertEffects(launches: launchFails ? 0 : 1, writes: 0);
        fixture.AssertNoReplies();
    }
}
