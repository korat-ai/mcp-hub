using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using Korat.Cli.Config;
using Korat.Cli.Util;

namespace Korat.Cli.Service;

/// <summary>
/// Takes the place of the console when Windows has started the publisher runtime and nobody sees one:
/// what it says goes to <c>~/.korat/logs/service.log</c>. What MCP servers write to stderr does not. They
/// may repeat a request there.
/// </summary>
/// <remarks>
/// The file is only open while a line is written, so it can be read, copied and deleted at any time. A
/// full one replaces the one before, <c>service.log.1</c>.
/// </remarks>
internal sealed class ServiceLog(string file, int maxBytes = ServiceLog.MaxBytes) : TextWriter
{
    internal const int MaxBytes = 1024 * 1024;

    /// <summary>A reason that the hub gives has no limit of its own.</summary>
    internal const int MaxLine = 2000;

    // Stdout and stderr have a writer each, so that no line gets into the middle of another. Both write here.
    private static readonly Lock Turn = new();
    private readonly StringBuilder _line = new();

    internal static string DefaultFile => Path.Combine(KoratConfigPaths.BaseDir, "logs", "service.log");

    /// <summary>What this process writes to the console goes to the file.</summary>
    internal static bool ReplacesConsole { get; private set; }

    public override Encoding Encoding => Encoding.UTF8;

    /// <summary>For <c>korat service run</c>. In a terminal it goes on writing there.</summary>
    [SupportedOSPlatform("windows")]
    internal static void ReplaceConsoleWindow()
    {
        if (!ConsoleWindow.Leave()) return;
        ReplacesConsole = true;
        Console.SetOut(new ServiceLog(DefaultFile));
        Console.SetError(new ServiceLog(DefaultFile));
        // .NET describes it on the console that is gone. Without the message, which may contain anything.
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Console.Error.WriteLine(
            $"[service] Ended by an unexpected {e.ExceptionObject.GetType()}\n{(e.ExceptionObject as Exception)?.StackTrace}");
        Console.WriteLine($"[service] korat {CliVersion.Informational()} started.");
    }

    public override void Write(char value)
    {
        if (value == '\n') EndLine();
        else if (!char.IsControl(value) && _line.Length < MaxLine) _line.Append(value);
    }

    private void EndLine()
    {
        var line = string.Create(CultureInfo.InvariantCulture,
            $"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ} [{Environment.ProcessId}] {_line}{Environment.NewLine}");
        _line.Clear();
        lock (Turn)
        {
            try
            {
                KoratConfigPaths.EnsureDirSecure(Path.GetDirectoryName(file)!);
                if (new FileInfo(file) is { Exists: true } last && last.Length + Encoding.GetByteCount(line) > maxBytes)
                    last.MoveTo(file + ".1", overwrite: true);
                using var stream = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                // Begins a new file with the mark without which Windows PowerShell takes it for another encoding.
                using var writer = new StreamWriter(stream, Encoding);
                writer.Write(line);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The service goes on without this line. The disk may be full, or somebody holds the file.
            }
        }
    }
}
