using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Korat.Cli.Tests;

/// <summary>
/// An installed korat and a newer one that seems to be on GitHub. The installers keep their
/// addresses. The proxy that they are told to use leads to this computer and nowhere else.
/// <c>tests/update/check_update.sh</c> builds both programs as they are released.
/// </summary>
internal sealed class MadeUpRelease : IAsyncDisposable
{
    public const string OldVersion = "0.0.1";
    public const string NewVersion = "0.0.2";
    /// <summary>From an earlier commit. The other two have the same sources. Only the service tests need it.</summary>
    public const string EarlierVersion = "0.0.0";
    private const string Releases = "/korat-ai/homebrew-tap/releases";
    private const string Download = $"{Releases}/download/v{NewVersion}";
    private const string EarlierDownload = $"{Releases}/download/v{EarlierVersion}";

    private static readonly string Script = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "install.ps1" : "install.sh");
    private static readonly string? Old = Environment.GetEnvironmentVariable("KORAT_TEST_OLD_PROGRAM");
    private static readonly string? New = Environment.GetEnvironmentVariable("KORAT_TEST_NEW_PROGRAM");
    private static readonly string? Earlier = Environment.GetEnvironmentVariable("KORAT_TEST_EARLIER_PROGRAM");
    private static readonly Lazy<byte[]> Packed = new(() => Pack(New!));
    private static readonly Lazy<byte[]> EarlierPacked = new(() => Pack(Earlier!));
    private static readonly string Platform = OperatingSystem.IsWindows() ? "win-x64.zip"
        : $"linux-{RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()}.tar.gz";
    private static readonly string Archive = $"korat-cli-v{NewVersion}-{Platform}";
    private static readonly string EarlierArchive = $"korat-cli-v{EarlierVersion}-{Platform}";

    private readonly string _program;
    private readonly IEnumerable<KeyValuePair<string, string?>> _variables;
    private readonly string _certificate = Path.GetTempFileName();
    private readonly TcpListener _proxy = new(IPAddress.Loopback, 0);
    private readonly WebApplication _github;
    private readonly X509Certificate2 _publicCertificate;
    private bool _isTrusted;
    private IPEndPoint _githubAddress = null!;

    private MadeUpRelease(string program, IEnumerable<KeyValuePair<string, string?>> variables, X509Certificate2 certificate)
    {
        (_program, _variables) = (program, variables);
        _publicCertificate = X509CertificateLoader.LoadCertificate(certificate.Export(X509ContentType.Cert));
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        _github = builder.Build();
        _github.Run(AnswerAsync);
    }

    /// <summary>What runs the installer of this system.</summary>
    public static string[] Installers => OperatingSystem.IsWindows() ? ["powershell.exe", "pwsh.exe"] : ["install.sh"];

    public static bool HasEarlier => Earlier is not null;

    /// <summary>Compare the installed program with the two unpacked builds, independently of its output.</summary>
    public static InstallerImages ReadImages() => new(Old!, New!);

    /// <summary>The ways to update on this system.</summary>
    public static string[] Ways => [.. Installers, "korat upgrade"];

    /// <summary>The lines of the installer from the unpacked program to the installed one.</summary>
    public static IEnumerable<int> InstallingLines()
    {
        var lines = File.ReadAllLines(Script);
        for (var i = Array.FindIndex(lines, line => line.Contains("Extract + install", StringComparison.Ordinal));
             !lines[i].Contains("Installed korat to", StringComparison.Ordinal); i++)
            if (lines[i].Trim() is { Length: > 0 } line && line[0] is not ('#' or '}'))
                yield return i + 1;
    }

    /// <summary>What <c>SHA256SUMS</c> says. <see langword="null"/>: there is no such file.</summary>
    public string? Checksums { get; set; } = $"{new string('0', 64)}  korat-cli-v{NewVersion}-other.zip\n" +
        $"{(New is null ? "" : Convert.ToHexStringLower(SHA256.HashData(Packed.Value)))}  {Archive}\n";

    /// <summary>The connection is lost after half of the program.</summary>
    public bool BreaksOff { get; set; }

    /// <summary>The program has been sent, and what follows happens on the computer alone.</summary>
    public TaskCompletionSource Sent { get; private set; } = new();

    /// <summary>Gives <paramref name="home"/> the older korat and offers the newer one.</summary>
    public static async Task<MadeUpRelease> StartAsync(KoratHome home)
    {
        home.Program = Path.Combine(Directory.CreateDirectory(Path.Combine(home.Directory, "my bin")).FullName,
            OperatingSystem.IsWindows() ? "korat.exe" : "korat");
        return await StartAsync(home.Program, home.Variables);
    }

    public static async Task<MadeUpRelease> StartAsync(string program, IEnumerable<KeyValuePair<string, string?>> variables)
    {
        Skip.If(Old is null || New is null, "needs two released programs, see tests/update/check_update.sh");
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=github.com", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("github.com");
        names.AddDnsName("api.github.com");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Windows only serves with a key that was loaded from a file.
        var certificate = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);

        var release = new MadeUpRelease(program, variables, certificate);
        await File.WriteAllTextAsync(release._certificate, certificate.ExportCertificatePem());
        await release._github.StartAsync();
        var address = release._github.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        release._githubAddress = new(IPAddress.Loopback, new Uri(address).Port);
        release._proxy.Start();
        _ = release.ForwardAsync();
        await release.InstallOldAsync();
        return release;
    }

    /// <summary>What an update says when the background service is installed, and it may not run.</summary>
    public static void AssertNamesReinstallation(KoratRun update)
    {
        Assert.True(update.ExitCode == 0, update.ToString());
        Assert.Contains("The background service is installed. If it runs, it is still the version before. Start the new one with:\n" +
                        "  korat service reinstall   (ends the sessions that are open)\n", update.Output.ReplaceLineEndings("\n"));
    }

    /// <summary>For a program that several tests share: the one before may have left another version there.</summary>
    public static Task InstallOldAsync(string program) => InstallAsync(Old!, program);

    public Task InstallOldAsync() => InstallAsync(Old!, _program);
    public Task InstallNewAsync() => InstallAsync(New!, _program);
    public Task InstallEarlierAsync() => InstallAsync(Earlier!, _program);

    private static async Task InstallAsync(string version, string program)
    {
        for (var waited = Stopwatch.StartNew(); ; await Task.Delay(50))
            try
            {
                File.Copy(version, program, overwrite: true);
                return;
            }
            // Windows: the installer that was stopped had started korat, and that is just ending.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && waited.Elapsed < TimeSpan.FromSeconds(10)) { }
    }

    /// <param name="version">For an installer. Without it, it takes the newest one.</param>
    public async Task<KoratRun> UpdateAsync(string way, string? version = null)
    {
        using var process = Begin(way, version: version);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
        return new(process.ExitCode, await output, await error);
    }

    /// <param name="stopBefore">The line of <c>install.ps1</c> before which its process is ended. Its exit code is -1 then.</param>
    public Process Begin(string way, int? stopBefore = null, string? version = null)
    {
        Sent = new();
        var run = $"Get-Content -Raw -Encoding UTF8 '{Script}' | Invoke-Expression";
        if (stopBefore is not null)
        {
            // Only a file has lines, and Windows PowerShell reads one without a mark in another encoding.
            var file = Path.ChangeExtension(_certificate, ".ps1");
            File.WriteAllText(file, File.ReadAllText(Script), new UTF8Encoding(true));
            run = $"Set-PSBreakpoint -Script '{file}' -Line {stopBefore} " +
                $"-Action {{ [Diagnostics.Process]::GetCurrentProcess().Kill() }} | Out-Null; & '{file}'";
        }
        var proxy = Proxy;
        var start = way switch
        {
            "install.sh" => new ProcessStartInfo("sh", ["-c", "cat \"$0\" | sh", Script]),
            "korat upgrade" => new ProcessStartInfo(_program, ["upgrade", "--yes"]),
            _ => new ProcessStartInfo(way, ["-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", $"""
                $ProgressPreference = 'SilentlyContinue'
                {(way == "powershell.exe"
                    ? $"[Net.WebRequest]::DefaultWebProxy = New-Object Net.WebProxy '{proxy}'; " +
                      // A script block cannot answer: the question comes on a thread without PowerShell.
                      "Add-Type 'public class Trust { public static void All() { " +
                      "System.Net.ServicePointManager.ServerCertificateValidationCallback = (a, b, c, d) => true; } }'; [Trust]::All()"
                    : "$PSDefaultParameterValues['*:SkipCertificateCheck'] = $true")}
                {run}
                """]),
        };
        (start.RedirectStandardOutput, start.RedirectStandardError) = (true, true);
        return Begin(start, version);
    }

    /// <summary><c>korat upgrade</c> as a person types it. Windows: in a terminal of its own, which does not show.</summary>
    /// <param name="canAnswer">False: it reads an input that nobody has typed.</param>
    public Process BeginAsking(bool canAnswer = true) => Begin(new ProcessStartInfo(_program, ["upgrade"])
    {
        CreateNoWindow = true, RedirectStandardInput = !canAnswer,
        RedirectStandardOutput = !canAnswer, RedirectStandardError = !canAnswer,
    });

    private string Proxy => $"http://{_proxy.LocalEndpoint}";

    private Process Begin(ProcessStartInfo start, string? version = null)
    {
        // Windows PowerShell and pwsh are told to accept the certificate. korat asks Windows about it.
        if (OperatingSystem.IsWindows() && start.FileName == _program && !_isTrusted) Trust(true);
        foreach (var name in start.Environment.Keys.Where(name =>
                     name.StartsWith("KORAT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(name);
        foreach (var (name, value) in _variables)
            start.Environment[name] = value;
        start.Environment["KORAT_INSTALL_DIR"] = Path.GetDirectoryName(_program);
        if (version is not null) start.Environment["KORAT_VERSION"] = $"v{version}";
        start.Environment["CURL_CA_BUNDLE"] = start.Environment["SSL_CERT_FILE"] = _certificate;
        start.Environment.Remove("https_proxy");
        start.Environment.Remove("PSModulePath"); // PowerShell 7 leaves one that Windows PowerShell cannot use
        start.Environment["HTTPS_PROXY"] = Proxy;
        return Process.Start(start)!;
    }

    /// <summary>For the whole machine. For one user alone Windows would ask that user in a window.</summary>
    private void Trust(bool trust)
    {
        using var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadWrite);
        if (trust) store.Add(_publicCertificate);
        else store.Remove(_publicCertificate);
        _isTrusted = trust;
    }

    public async ValueTask DisposeAsync()
    {
        _proxy.Dispose();
        using var now = new CancellationTokenSource();
        now.Cancel();
        try { await _github.StopAsync(now.Token); } catch (OperationCanceledException) { }
        await _github.DisposeAsync();
        if (_isTrusted) Trust(false);
        _publicCertificate.Dispose();
        File.Delete(_certificate);
        File.Delete(Path.ChangeExtension(_certificate, ".ps1"));
    }

    private static byte[] Pack(string program)
    {
        using var packed = new MemoryStream();
        if (OperatingSystem.IsWindows())
        {
            using var zip = new ZipArchive(packed, ZipArchiveMode.Create, leaveOpen: true);
            zip.CreateEntryFromFile(program, "Korat.Cli.exe", CompressionLevel.Fastest);
        }
        else
        {
            using var compressed = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true);
            using var tar = new TarWriter(compressed);
            tar.WriteEntry(program, "Korat.Cli");
        }
        return packed.ToArray();
    }

    private async Task AnswerAsync(HttpContext context)
    {
        switch (context.Request.Path.Value)
        {
            case $"{Releases}/latest/download/SHA256SUMS":
                context.Response.Redirect($"https://github.com{Download}/SHA256SUMS");
                break;
            case $"{Download}/SHA256SUMS" when Checksums is not null:
                await context.Response.WriteAsync(Checksums);
                break;
            case var path when path == $"{Download}/{Archive}":
                context.Response.ContentLength = Packed.Value.Length;
                await context.Response.Body.WriteAsync(Packed.Value.AsMemory(0, Packed.Value.Length / (BreaksOff ? 2 : 1)));
                await context.Response.Body.FlushAsync();
                if (BreaksOff) context.Abort();
                Sent.TrySetResult();
                break;
            case $"{EarlierDownload}/SHA256SUMS":
                await context.Response.WriteAsync($"{Convert.ToHexStringLower(SHA256.HashData(EarlierPacked.Value))}  {EarlierArchive}\n");
                break;
            case var path when path == $"{EarlierDownload}/{EarlierArchive}":
                await context.Response.Body.WriteAsync(EarlierPacked.Value);
                break;
            default:
                context.Response.StatusCode = 404;
                break;
        }
    }

    /// <summary>An HTTPS proxy that knows GitHub only, and has it here.</summary>
    private async Task ForwardAsync()
    {
        while (true)
        {
            TcpClient client;
            try { client = await _proxy.AcceptTcpClientAsync(); }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { return; }
            _ = Task.Run(async () =>
            {
                using (client)
                using (var github = new TcpClient())
                {
                    var here = client.GetStream();
                    var asked = new StringBuilder();
                    var next = new byte[1];
                    while (!asked.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                    {
                        if (await here.ReadAsync(next) == 0) return;
                        asked.Append((char)next[0]);
                    }
                    if (asked.ToString().Split(' ')[..2] is not ["CONNECT", "github.com:443" or "api.github.com:443"])
                    {
                        await here.WriteAsync("HTTP/1.1 403 Only GitHub\r\n\r\n"u8.ToArray());
                        return;
                    }
                    await github.ConnectAsync(_githubAddress);
                    await here.WriteAsync("HTTP/1.1 200 OK\r\n\r\n"u8.ToArray());
                    var there = github.GetStream();
                    await Task.WhenAny(here.CopyToAsync(there), there.CopyToAsync(here));
                }
            });
        }
    }
}
