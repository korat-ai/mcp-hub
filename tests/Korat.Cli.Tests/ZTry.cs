using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
namespace Korat.Cli.Tests;
public sealed class ZTry
{
    [StructLayout(LayoutKind.Sequential)] struct Unique { public int Id; public long Time; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct Info { public Unique P; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string App; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Service; public int Type; public uint Status; public uint Session; [MarshalAs(UnmanagedType.Bool)] public bool Restartable; }
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] static extern int RmStartSession(out uint h, int f, string key);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] static extern int RmRegisterResources(uint h, uint n, string[] files, uint a, IntPtr b, uint c, string[]? d);
    [DllImport("rstrtmgr.dll")] static extern int RmGetList(uint h, out uint needed, ref uint n, [In, Out] Info[] infos, ref uint reasons);
    [DllImport("rstrtmgr.dll")] static extern int RmEndSession(uint h);
    static string Users(string file)
    {
        RmStartSession(out var h, 0, Guid.NewGuid().ToString("N"));
        try { RmRegisterResources(h, 1, [file], 0, IntPtr.Zero, 0, null); var infos = new Info[10]; uint n = 10, r = 0; var e = RmGetList(h, out _, ref n, infos, ref r); return $"rm {e}: " + string.Join(", ", infos.Take((int)n).Select(i => $"{i.App} {i.P.Id}")); }
        finally { RmEndSession(h); }
    }

    [Theory] [InlineData("powershell.exe")] [InlineData("pwsh.exe")]
    public async Task Go(string way)
    {
        await using var home = new KoratHome();
        await using var release = await MadeUpRelease.StartAsync(home);
        var log = new List<string>();
        var hashes = new Dictionary<string, string>();
        foreach (var v in new[] { "OLD", "NEW" }) hashes[Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Environment.GetEnvironmentVariable($"KORAT_TEST_{v}_PROGRAM")!)))] = v;
        for (var round = 0; round < 60; round++)
        {
            var wait = round * 40 % 1400;
            for (var i = 0; ; i++) { try { File.Copy(Environment.GetEnvironmentVariable("KORAT_TEST_OLD_PROGRAM")!, home.Program, true); break; } catch (Exception e) when (i < 100) { if (i == 0) log.Add($"{round} copy: {e.Message}"); await Task.Delay(20); } }
            using (var process = release.Begin(way))
            {
                await release.Sent.Task.WaitAsync(FakeHub.Deadline);
                await Task.Delay(wait);
                process.Kill(true);
                await process.WaitForExitAsync().WaitAsync(FakeHub.Deadline);
            }
            var since = Stopwatch.StartNew(); string? first = null;
            while (true)
                try
                {
                    var run = await home.RunAsync("version");
                    var names = string.Join(" ", Directory.GetFiles(Path.GetDirectoryName(home.Program)!).Select(f => Path.GetFileName(f)[..Math.Min(20, Path.GetFileName(f).Length)]));
                    log.Add($"{round} after {wait}: {run.ExitCode} {run.Output.Split('+')[0]} {names} {(first is null ? "" : $"FAILED for {since.ElapsedMilliseconds} ms: {first}")}");
                    break;
                }
                catch (Win32Exception e) when (since.Elapsed < TimeSpan.FromSeconds(10))
                {
                    if (first is null) { string state; try { state = hashes.GetValueOrDefault(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(home.Program))), "partial"); } catch (Exception x) { state = x.Message; } first = $"{e.NativeErrorCode} {e.Message.Split(". ").Last()} | {state} | {Users(home.Program)} | korats {string.Join(",", Process.GetProcessesByName("korat").Select(p => p.Id))}"; }
                    await Task.Delay(5);
                }
        }
        Assert.Fail("\nLOG " + string.Join("\nLOG ", log));
    }
}
