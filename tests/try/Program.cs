using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

// watch <seconds>          every visible console window: when it appears and goes
// list                     every console window now
// self <keep|free> <file>  what a program finds at its start, then it stays for 25 seconds
switch (args)
{
    case ["watch", var seconds]:
    {
        var clock = Stopwatch.StartNew();
        var known = new Dictionary<nint, double>();
        foreach (var w in Native.Consoles().Where(w => w.Visible)) known[w.Handle] = -1;
        Console.WriteLine($"  watch begins with {known.Count} visible");
        while (clock.Elapsed.TotalSeconds < double.Parse(seconds))
        {
            var now = Native.Consoles().Where(w => w.Visible).ToList();
            foreach (var w in now.Where(w => !known.ContainsKey(w.Handle)))
            {
                known[w.Handle] = clock.Elapsed.TotalMilliseconds;
                Console.WriteLine($"  VISIBLE at {clock.ElapsedMilliseconds} ms: {w}");
            }
            foreach (var gone in known.Keys.Except(now.Select(w => w.Handle)).ToList())
            {
                Console.WriteLine($"  gone at {clock.ElapsedMilliseconds} ms after {clock.Elapsed.TotalMilliseconds - known[gone]:F0} ms: {gone:X}");
                known.Remove(gone);
            }
            Thread.Sleep(2);
        }
        Console.WriteLine($"  watch ends with {known.Count} visible");
        return 0;
    }
    case ["close", var title]:
        foreach (var w in Native.Consoles().Where(w => w.Title.EndsWith(title) && w.Visible))
        {
            Console.WriteLine($"  closing {w}");
            Native.PostMessageW(w.Handle, 0x10, 0, 0);
        }
        return 0;
    case ["start", var flags, .. var command]:
        Console.WriteLine($"  created: {Native.Create(string.Join(' ', command.Select(c => $"\"{c}\"")), uint.Parse(flags))}");
        return 0;
    case ["list"]:
        foreach (var w in Native.Consoles()) Console.WriteLine($"  {w}");
        return 0;
    case ["self", var what, var file]:
    {
        var text = $"{Path.GetFileName(Environment.ProcessPath)} {what}: {Native.Describe()}";
        if (what == "free") text += $"; FreeConsole {Native.FreeConsole()} after {(DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds:F0} ms, then {Native.Describe()}";
        if (what == "ask") { Korat.Cli.Util.ConsoleWindow.OpenAsUsual(); text += $"; OpenAsUsual, then {Native.Describe()}"; }
        if (what == "leave") text += $"; Leave {Korat.Cli.Util.ConsoleWindow.Leave()} after {(DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds:F0} ms, then {Native.Describe()}";
        File.AppendAllText(file, text + Environment.NewLine);
        try { Console.WriteLine("this line goes to the console"); Console.Error.WriteLine("and this one"); Console.Out.Flush(); }
        catch (Exception ex) { File.AppendAllText(file, $"  WRITING FAILED {ex.GetType().Name}" + Environment.NewLine); }
        using (var child = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c echo from a child") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!)
            File.AppendAllText(file, $"  child says: {child.StandardOutput.ReadToEnd().Trim()}" + Environment.NewLine);
        Thread.Sleep(25000);
        return 0;
    }
}
return 2;

internal sealed record Window(nint Handle, string Class, string Title, bool Visible, uint Process, string Size)
{
    public override string ToString()
    {
        string name;
        try { name = System.Diagnostics.Process.GetProcessById((int)Process).ProcessName; } catch { name = "?"; }
        return $"{(Visible ? "visible" : "hidden ")} {Class} of {name} ({Process}) {Size} \"{Title}\"";
    }
}

internal static class Native
{
    public static List<Window> Consoles()
    {
        var found = new List<Window>();
        EnumWindows((w, _) =>
        {
            var name = new StringBuilder(200);
            GetClassNameW(w, name, name.Capacity);
            if (name.ToString() is "ConsoleWindowClass" or "PseudoConsoleWindow" or "CASCADIA_HOSTING_WINDOW_CLASS")
            {
                var title = new StringBuilder(200);
                GetWindowTextW(w, title, title.Capacity);
                GetWindowThreadProcessId(w, out var process);
                GetWindowRect(w, out var r);
                found.Add(new(w, name.ToString(), title.ToString(), IsWindowVisible(w), process, $"{r.Right - r.Left}x{r.Bottom - r.Top}"));
            }
            return true;
        }, 0);
        return found;
    }

    public static string Describe()
    {
        var window = GetConsoleWindow();
        var count = GetConsoleProcessList(new uint[16], 16);
        return $"processes in its console {count}, window {(window == 0 ? "none" : IsWindowVisible(window) ? "VISIBLE" : "hidden")}, " +
            $"out {GetFileType(GetStdHandle(-11))} err {GetFileType(GetStdHandle(-12))}";
    }

    [DllImport("user32.dll")] public static extern bool PostMessageW(nint w, uint m, nint a, nint b);
    /// <summary>With these flags, and without handles.</summary>
    public static bool Create(string command, uint flags)
    {
        var start = new long[13]; // STARTUPINFOW, 104 bytes
        start[0] = 104;
        return CreateProcessW(null, new StringBuilder(command), 0, 0, false, flags, 0, null, start, new long[3]);
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string? program, StringBuilder command, nint a, nint b, bool inherit, uint flags, nint environment, string? directory, long[] start, long[] process);
    private delegate bool Each(nint window, nint more);
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool EnumWindows(Each each, nint more);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint w, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(nint w, StringBuilder s, int n);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint w, out uint p);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint w, out Rect r);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint w);
    [DllImport("kernel32.dll")] private static extern nint GetConsoleWindow();
    [DllImport("kernel32.dll")] private static extern uint GetConsoleProcessList(uint[] list, uint count);
    [DllImport("kernel32.dll")] public static extern bool FreeConsole();
    [DllImport("kernel32.dll")] private static extern nint GetStdHandle(int which);
    [DllImport("kernel32.dll")] private static extern uint GetFileType(nint handle);
}
