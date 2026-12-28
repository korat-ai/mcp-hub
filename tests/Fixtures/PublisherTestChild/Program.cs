using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;

if (args is ["press", var key, var target] && OperatingSystem.IsWindows())
    return Keyboard.Press(key == "Ctrl+C" ? 0u : 1u, uint.Parse(target, CultureInfo.InvariantCulture));

// The task scheduler passes no environment on. This process sets it and then is that program itself.
if (args is ["run", var lines])
{
    var (program, rest) = (string.Empty, new List<string>());
    foreach (var line in File.ReadAllLines(lines))
        if (program.Length > 0) rest.Add(line);
        else if (line.Split('=', 2) is [var name, var value]) Environment.SetEnvironmentVariable(name, value);
        else program = line;
    return new HostedProgram(program).Run([.. rest]);
}

if (args is ["print-arguments", .. var arguments])
{
    Console.WriteLine(JsonSerializer.Serialize(arguments)); // ASCII only
    return 0;
}

if (args is not (["eof", _] or ["ignore-stdin"]))
    return 2;

// A watchdog bounds the lifetime even if the test runner dies before closing stdin.
var watchdog = Task.Delay(TimeSpan.FromSeconds(30));
Console.WriteLine($"READY {Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}");
Console.Out.Flush();

if (args[0] == "ignore-stdin")
{
    await watchdog;
    return 24;
}

var drain = Task.Run(() =>
{
    using var input = Console.OpenStandardInput();
    input.CopyTo(Stream.Null);
});
if (await Task.WhenAny(drain, watchdog) != drain)
    return 24;

await drain;
var markerDirectory = args[1];
if (!markerDirectory.StartsWith("publisher-child-", StringComparison.Ordinal) ||
    Path.GetFileName(markerDirectory) != markerDirectory)
    return 2;

// The test owns this temporary directory. CreateNew never overwrites an existing file.
using var marker = File.Open(Path.Combine(Path.GetTempPath(), markerDirectory, "eof"), FileMode.CreateNew);
return 23;

/// <summary>Runs a built .NET program inside this process.</summary>
internal sealed class HostedProgram(string path) : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _dependencies = new(path);

    public int Run(string[] arguments) =>
        LoadFromAssemblyPath(path).EntryPoint!.Invoke(null, [arguments]) as int? ?? Environment.ExitCode;

    protected override Assembly? Load(AssemblyName name) =>
        _dependencies.ResolveAssemblyToPath(name) is { } file ? LoadFromAssemblyPath(file) : null;
}

/// <summary>Presses a key in the console of another program, as a person in front of it would.</summary>
internal static class Keyboard
{
    public static int Press(uint key, uint process)
    {
        FreeConsole();
        // The key also reaches this process, which now shares that console.
        return AttachConsole(process) && SetConsoleCtrlHandler(Ignore, true) && GenerateConsoleCtrlEvent(key, 0)
            ? 0
            : Marshal.GetLastPInvokeError();
    }

    private delegate bool Handler(uint key);
    private static readonly Handler Ignore = _ => true;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCtrlHandler(Handler handler, bool add);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GenerateConsoleCtrlEvent(uint key, uint processGroup);
}
