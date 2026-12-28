using System.Diagnostics;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Korat.Cloud.IntegrationTests;

/// <summary>
/// A Core NATS server for one test: on 127.0.0.1, with a random port and without stored data. It is
/// the program from KORAT_TEST_NATS_SERVER if that is set, and otherwise a container. If it does not
/// start, the test fails.
/// </summary>
internal sealed class TestNats : IAsyncDisposable
{
    private const string Program = "KORAT_TEST_NATS_SERVER";

    // NATS 2.10.29, the series of NatsAuthzTests. The digest fixes what is downloaded.
    private const string Image = "nats:2.10.29@sha256:5498ba57b9471840be3d15b033a4eec554d1c02fa6c2cc0ca2d888637f6c6e2f";

    private readonly Func<Task> _stop;

    private TestNats(string port, Func<Task> stop) => (Url, _stop) = ($"nats://127.0.0.1:{port}", stop);

    public string Url { get; }

    public static Task<TestNats> StartAsync() =>
        Environment.GetEnvironmentVariable(Program) is { } program ? StartProgramAsync(program) : StartContainerAsync();

    public async ValueTask DisposeAsync() => await _stop();

    private static async Task<TestNats> StartProgramAsync(string program)
    {
        if (!Path.IsPathFullyQualified(program) || !File.Exists(program))
            throw new InvalidOperationException($"{Program} must be the full path of a NATS server.");
        var process = Process.Start(new ProcessStartInfo(program, ["-a", "127.0.0.1", "-p", "-1"]) { RedirectStandardError = true })!;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var port = string.Empty;
            while (await process.StandardError.ReadLineAsync(timeout.Token) is { } line)
            {
                if (line.Split("Listening for client connections on 127.0.0.1:") is [_, var number]) port = number;
                if (port.Length == 0 || !line.EndsWith("Server is ready", StringComparison.Ordinal)) continue;
                _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null); // it must not wait for a reader
                return new TestNats(port, StopAsync);
            }
            throw new InvalidOperationException("The NATS server ended before it was ready.");
        }
        catch
        {
            await StopAsync();
            throw;
        }

        async Task StopAsync()
        {
            process.Kill();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            process.Dispose();
        }
    }

    private static async Task<TestNats> StartContainerAsync()
    {
        var container = new ContainerBuilder(Image)
            .WithPortBinding(4222, assignRandomHostPort: true)
            .WithCreateParameterModifier(create =>
            {
                foreach (var binding in create.HostConfig!.PortBindings.Values.SelectMany(bindings => bindings))
                    binding.HostIP = "127.0.0.1";
            })
            // Without the helper image that removes containers later. This one removes itself.
            .WithCleanUp(false).WithAutoRemove(true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Server is ready"))
            .Build();
        try
        {
            await container.StartAsync();
            return new TestNats($"{container.GetMappedPublicPort(4222)}", () => container.DisposeAsync().AsTask());
        }
        catch
        {
            await container.DisposeAsync();
            throw;
        }
    }
}
