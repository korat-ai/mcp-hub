using Korat.Cli.Commands;
using Korat.Cli.Service;

namespace Korat.Cli.Tests;

/// <summary>
/// <c>korat up</c> says when it takes the place of the service, and it starts in any case. That the hub
/// gives the place back is in <c>tests/versions/check_service_and_up.py</c>.
/// </summary>
public sealed class UpBesideServiceTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(200);

    [Fact]
    public async Task It_names_the_running_service_and_how_to_remove_it()
    {
        var notice = await UpCommand.ServiceNoticeAsync(new Service(_ => Status(running: true)), TimeSpan.FromSeconds(30));

        Assert.Contains("The korat service is running", notice);
        Assert.Contains("`korat service uninstall`", notice);
    }

    [Fact]
    public async Task It_says_nothing_without_a_running_service()
    {
        Assert.Null(await UpCommand.ServiceNoticeAsync(null, Limit));
        Assert.Null(await UpCommand.ServiceNoticeAsync(new Service(_ => Status(running: false)), Limit));
    }

    [Fact]
    public async Task It_goes_on_when_the_system_does_not_tell()
    {
        Assert.Null(await UpCommand.ServiceNoticeAsync(new Service(_ => throw new InvalidOperationException("no systemctl")), Limit));
        Assert.Null(await UpCommand.ServiceNoticeAsync(new Service(async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return null!;
        }), Limit).WaitAsync(TimeSpan.FromSeconds(30)));
        // Something that does not even listen to the cancellation.
        Assert.Null(await UpCommand.ServiceNoticeAsync(
            new Service(_ => new TaskCompletionSource<ServiceStatus>().Task), Limit).WaitAsync(TimeSpan.FromSeconds(30)));
    }

    private static Task<ServiceStatus> Status(bool running) => Task.FromResult(new ServiceStatus(true, running, null));

    private sealed class Service(Func<CancellationToken, Task<ServiceStatus>> status) : IServiceController
    {
        public Task<ServiceStatus> GetStatusAsync(CancellationToken ct = default) => status(ct);
        public Task InstallAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task UninstallAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }
}
