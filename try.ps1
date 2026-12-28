$ErrorActionPreference = 'Stop'
Add-Type @'
using System; using System.Diagnostics; using System.IO; using System.Runtime.InteropServices; using System.Threading;
public static class Probe {
  [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern IntPtr CreateFileW(string n, uint a, uint s, IntPtr p, uint d, uint f, IntPtr t);
  [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
  static volatile bool stop; static Thread thread; static double missing, busy; static int first;
  public static void Start(string file) {
    stop = false; missing = busy = 0;
    thread = new Thread(() => { var w = Stopwatch.StartNew(); double last = 0;
      while (!stop) { var h = CreateFileW(file, 0x20 | 0x100000, 5, IntPtr.Zero, 3, 0, IntPtr.Zero); int e = Marshal.GetLastWin32Error(); double now = w.Elapsed.TotalMilliseconds;
        if (h.ToInt64() != -1) CloseHandle(h); else if (e == 2) missing += now - last; else busy += now - last; last = now; } });
    thread.Start(); Thread.Sleep(20);
  }
  public static string Stop() { Thread.Sleep(20); stop = true; thread.Join(); return string.Format("missing {0,7:0.0} ms  busy {1,7:0.0} ms", missing, busy); }
}
'@
$d = Join-Path $env:TEMP "try-$($PSVersionTable.PSVersion.Major)"; New-Item -ItemType Directory $d | Out-Null
$k = "$d\korat.exe"; $n = "$k.new"
function Flush { $s = [IO.File]::Open($n, 'Open', 'ReadWrite'); $s.Flush($true); $s.Close() }
$ways = [ordered]@{
  'replace' = { [IO.File]::Replace($n, $k, "$k.old") }
  'flush, replace' = { Flush; [IO.File]::Replace($n, $k, "$k.old") }
  'two moves' = { [IO.File]::Move($k, "$k.old"); [IO.File]::Move($n, $k) }
  'flush, two moves' = { Flush; [IO.File]::Move($k, "$k.old"); [IO.File]::Move($n, $k) }
}
foreach ($round in 1..6) { foreach ($way in $ways.Keys) {
  Remove-Item "$d\*" -Force
  Copy-Item $env:OLD $k; $f = [IO.File]::Open($k, 'Open', 'ReadWrite'); $f.Flush($true); $f.Close()
  Expand-Archive $env:ZIP "$d\x"; Move-Item "$d\x\Korat.Cli.exe" $n; Remove-Item "$d\x" -Recurse
  [Probe]::Start($k); $t = [Diagnostics.Stopwatch]::StartNew(); & $ways[$way]; $t.Stop()
  "== {0,-18} {1,7:0.0} ms  {2}" -f $way, $t.Elapsed.TotalMilliseconds, [Probe]::Stop()
} }
