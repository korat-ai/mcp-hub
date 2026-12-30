using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;

if (args is ["connector-output"])
{
    using var output = Korat.Cli.Connector.ConnectorOutput.Open();
    Console.Error.WriteLine("ready");
    if (await Console.In.ReadLineAsync() != "write") return 2;
    try
    {
        await output.WriteAsync("ответ\n"u8.ToArray());
        await output.FlushAsync();
    }
    catch (IOException)
    {
        return 23;
    }

    // Disposing the borrowed stream must leave the process's stdout usable.
    output.Dispose();
    using var next = Console.OpenStandardOutput();
    await next.WriteAsync("next\n"u8.ToArray());
    await next.FlushAsync();
    return 0;
}

if (args is ["connector-output-nonblocking"] && (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
{
    // Process.Start created a private stdout pipe for this child. Only its write end needs the flag.
    if (!Console.IsOutputRedirected || !NonblockingOutput.Enable())
    {
        Console.Error.WriteLine("could not set O_NONBLOCK on redirected stdout");
        return 2;
    }

    using var output = Korat.Cli.Connector.ConnectorOutput.Open();
    if (!NonblockingOutput.Enabled()) return 2;
    Console.Error.WriteLine("ready");
    if (await Console.In.ReadLineAsync() != "write") return 2;

    try
    {
        var line = new byte[1024 * 1024];
        foreach (var character in "abc")
        {
            Array.Fill(line, (byte)character);
            line[^1] = (byte)'\n';
            await output.WriteAsync(line);
            await output.FlushAsync();
        }
    }
    catch (IOException) { return NonblockingOutput.Enabled() ? 23 : 2; }
    return NonblockingOutput.Enabled() ? 0 : 2;
}

if (args is ["press", var key, var target] && OperatingSystem.IsWindows())
    return Keyboard.Press(key == "Ctrl+C" ? 0u : 1u, uint.Parse(target, CultureInfo.InvariantCulture));

if (args is ["read-console", var owner] && OperatingSystem.IsWindows())
    return Terminal.Read(uint.Parse(owner, CultureInfo.InvariantCulture));

if (args is ["type", var answer, var asking] && OperatingSystem.IsWindows())
    return Terminal.Type(answer + "\r", uint.Parse(asking, CultureInfo.InvariantCulture));

if (args is ["hold-exit", var held] && OperatingSystem.IsWindows())
    return Debugger.HoldExit(uint.Parse(held, CultureInfo.InvariantCulture));

if (args is ["launch", var servers] && OperatingSystem.IsWindows())
    return Launcher.Launch(int.Parse(servers, CultureInfo.InvariantCulture));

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

// Until the test stops this process in the middle of it.
if (args is ["write-private-file", var file])
{
    var content = new string('x', 20_000_000);
    for (var running = Stopwatch.StartNew(); running.Elapsed < TimeSpan.FromSeconds(30);)
        Korat.Cli.Util.PrivateFile.Write(file, content);
    return 24;
}

if (args is not (["eof", _] or ["ignore-stdin"] or ["echo"]))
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

if (args[0] == "echo")
{
    var echo = Task.Run(() =>
    {
        while (Console.ReadLine() is { } line) Console.WriteLine($"heard {line}");
    });
    return await Task.WhenAny(echo, watchdog) == echo ? 0 : 24;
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

internal static class NonblockingOutput
{
    public static bool Enable() => FcntlSetIsNonBlocking(1, 1) == 0 && Enabled();
    public static bool Enabled() => FcntlGetIsNonBlocking(1, out var nonblocking) == 0 && nonblocking != 0;

    // The .NET Unix shim handles platform-specific O_NONBLOCK and the variadic fcntl ABI on ARM64.
    [DllImport("System.Native", EntryPoint = "SystemNative_FcntlSetIsNonBlocking")]
    private static extern int FcntlSetIsNonBlocking(nint fd, int isNonBlocking);

    [DllImport("System.Native", EntryPoint = "SystemNative_FcntlGetIsNonBlocking")]
    private static extern int FcntlGetIsNonBlocking(nint fd, out int isNonBlocking);
}

/// <summary>Runs a built .NET program inside this process.</summary>
internal sealed class HostedProgram(string path) : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _dependencies = new(path);

    public int Run(string[] arguments) =>
        LoadFromAssemblyPath(path).EntryPoint!.Invoke(null, [arguments]) as int? ?? Environment.ExitCode;

    protected override Assembly? Load(AssemblyName name) =>
        _dependencies.ResolveAssemblyToPath(name) is { } file ? LoadFromAssemblyPath(file) : null;
}

/// <summary>
/// Starts servers as npx and uvx do: each behind a shell that Windows ends together with this
/// process. Windows does not do that to the server behind the shell.
/// </summary>
internal static class Launcher
{
    private const int ExtendedLimitInformation = 9, Flags = 4;
    private const uint SilentBreakawayOk = 0x1000, KillOnJobClose = 0x2000;

    public static int Launch(int servers)
    {
        var job = CreateJobObjectW(0, 0);
        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION of a 64-bit system: the flags come after two 64-bit numbers.
        var limits = new uint[36];
        limits[Flags] = SilentBreakawayOk | KillOnJobClose;
        if (!SetInformationJobObject(job, ExtendedLimitInformation, limits, limits.Length * sizeof(uint)))
            return Marshal.GetLastPInvokeError();
        for (var i = 0; i < servers; i++)
        {
            using var shell = Process.Start(new ProcessStartInfo("cmd.exe",
                $"/d /s /c \"\"{Environment.ProcessPath}\" ignore-stdin\"") { UseShellExecute = false })!;
            if (!AssignProcessToJobObject(job, shell.Handle)) return Marshal.GetLastPInvokeError();
        }
        Thread.Sleep(TimeSpan.FromSeconds(30));
        return 24;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateJobObjectW(nint attributes, nint name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(nint job, int kind, uint[] limits, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(nint job, nint process);
}

/// <summary>
/// Lets another program run, but not end: Windows asks a debugger first, and this one does not answer
/// until it ends itself.
/// </summary>
internal static class Debugger
{
    private const int ExceptionEvent = 1, ExitProcessEvent = 5, Breakpoint = unchecked((int)0x80000003);
    private const uint Continue = 0x00010002, NotHandled = 0x80010001;

    public static int HoldExit(uint process)
    {
        if (!DebugActiveProcess(process)) return Marshal.GetLastPInvokeError();
        Console.WriteLine("READY");
        Console.Out.Flush();
        // DEBUG_EVENT: the kind, the process, the thread, and from the fifth number on the details.
        for (var details = new int[64]; WaitForDebugEvent(details, uint.MaxValue);)
        {
            if (details[0] == ExitProcessEvent)
                Thread.Sleep(TimeSpan.FromSeconds(60));
            var unknown = details[0] == ExceptionEvent && details[4] != Breakpoint;
            ContinueDebugEvent((uint)details[1], (uint)details[2], unknown ? NotHandled : Continue);
        }
        return Marshal.GetLastPInvokeError();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DebugActiveProcess(uint process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WaitForDebugEvent([Out] int[] details, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ContinueDebugEvent(uint process, uint thread, uint status);
}

/// <summary>The console of another program, as a person in front of it has it.</summary>
internal static class Terminal
{
    private const uint ReadAndWrite = 0xC0000000, Share = 3, Existing = 3;

    public static int Type(string text, uint process)
    {
        FreeConsole();
        if (!AttachConsole(process)) return Marshal.GetLastPInvokeError();
        const int numbers = 10; // INPUT_RECORD
        var keys = new ushort[text.Length * numbers];
        for (var i = 0; i < text.Length; i++)
        {
            var key = keys.AsSpan(i * numbers);
            (key[0], key[2], key[4]) = (1, 1, 1); // a key, pressed, once
            (key[5], key[7]) = (char.ToUpperInvariant(text[i]), text[i]);
        }
        var input = CreateFileW("CONIN$", ReadAndWrite, Share, 0, Existing, 0, 0);
        return WriteConsoleInputW(input, keys, (uint)text.Length, out _) ? 0 : Marshal.GetLastPInvokeError();
    }

    /// <summary>Prints what is in it. Error 6 means that the program has none, and so no window.</summary>
    public static int Read(uint process)
    {
        var output = Console.Out; // a pipe, before the console changes
        FreeConsole();
        if (!AttachConsole(process)) return Marshal.GetLastPInvokeError();
        var screen = CreateFileW("CONOUT$", ReadAndWrite, Share, 0, Existing, 0, 0);
        var info = new short[11]; // CONSOLE_SCREEN_BUFFER_INFO: width and height, then the column and row of the cursor
        if (!GetConsoleScreenBufferInfo(screen, info)) return Marshal.GetLastPInvokeError();
        var text = new char[info[0] * (info[3] + 1)];
        if (!ReadConsoleOutputCharacterW(screen, text, (uint)text.Length, 0, out _)) return Marshal.GetLastPInvokeError();
        output.Write(text);
        output.Flush();
        return 0;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint process);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteConsoleInputW(nint input, ushort[] records, uint count, out uint written);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleScreenBufferInfo(nint screen, [Out] short[] info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ReadConsoleOutputCharacterW(nint screen, [Out] char[] text, uint length, uint from, out uint read);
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
