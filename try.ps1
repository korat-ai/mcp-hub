$ErrorActionPreference = 'Stop'
Add-Type @'
using System; using System.ComponentModel; using System.Diagnostics; using System.IO; using System.Runtime.InteropServices; using System.Text; using System.Threading;
public static class N {
  [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern IntPtr CreateFileW(string n, uint a, uint s, IntPtr p, uint d, uint f, IntPtr t);
  [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
  [DllImport("kernel32.dll", SetLastError=true)] static extern bool SetFileInformationByHandle(IntPtr h, int c, byte[] i, int n);
  [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool CreateHardLinkW(string a, string b, IntPtr c);
  [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool MoveFileExW(string a, string b, uint f);
  [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool MoveFileTransactedW(string a, string b, IntPtr p, IntPtr d, uint f, IntPtr t);
  [DllImport("ktmw32.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern IntPtr CreateTransaction(IntPtr a, IntPtr b, uint o, uint l, uint f, uint t, string d);
  [DllImport("ktmw32.dll", SetLastError=true)] static extern bool CommitTransaction(IntPtr t);
  static void Check(bool ok, string what) { if (!ok) { int e = Marshal.GetLastWin32Error(); throw new Exception(what + ": " + e + " " + new Win32Exception(e).Message); } }
  public static void Link(string link, string file) { Check(CreateHardLinkW(link, file, IntPtr.Zero), "link"); }
  public static void Over(string a, string b) { Check(MoveFileExW(a, b, 1), "move over"); }
  public static void Posix(string a, string b, int flags) {
    var h = CreateFileW(a, 0x10000 | 0x100000, 7, IntPtr.Zero, 3, 0, IntPtr.Zero); Check(h.ToInt64() != -1, "open");
    try { var name = Encoding.Unicode.GetBytes(b); int o = IntPtr.Size == 8 ? 20 : 12; var i = new byte[o + name.Length + 2];
      BitConverter.GetBytes(flags).CopyTo(i, 0); BitConverter.GetBytes(name.Length).CopyTo(i, o - 4); name.CopyTo(i, o);
      Check(SetFileInformationByHandle(h, 22, i, i.Length), "posix rename"); } finally { CloseHandle(h); }
  }
  public static IntPtr Begin() { var t = CreateTransaction(IntPtr.Zero, IntPtr.Zero, 0, 0, 0, 0, null); Check(t.ToInt64() != -1, "transaction"); return t; }
  public static void Move(IntPtr t, string a, string b) { Check(MoveFileTransactedW(a, b, IntPtr.Zero, IntPtr.Zero, 0, t), "move in transaction"); }
  public static void Commit(IntPtr t) { Check(CommitTransaction(t), "commit"); CloseHandle(t); }
  static volatile bool stop; static Thread thread; static double missing, busy; static string other;
  public static void Start(string file) {
    stop = false; missing = busy = 0; other = "";
    thread = new Thread(() => { var w = Stopwatch.StartNew(); double last = 0;
      while (!stop) { var h = CreateFileW(file, 0x20 | 0x100000, 5, IntPtr.Zero, 3, 0, IntPtr.Zero); int e = Marshal.GetLastWin32Error(); double now = w.Elapsed.TotalMilliseconds;
        if (h.ToInt64() != -1) CloseHandle(h); else if (e == 2) missing += now - last; else { busy += now - last; if (!other.Contains(" " + e)) other += " " + e; } last = now; } });
    thread.Start(); Thread.Sleep(20);
  }
  public static string Stop() { Thread.Sleep(20); stop = true; thread.Join(); return string.Format("missing {0:0.0} ms, busy {1:0.0} ms ({2})", missing, busy, other); }
}
'@
$d = Join-Path $env:TEMP "try-$($PSVersionTable.PSVersion.Major)-$PID"; New-Item -ItemType Directory $d | Out-Null
$k = "$d\korat.exe"; $n = "$k.new"; $o = "$k.old"
"PowerShell $($PSVersionTable.PSVersion), Windows $([Environment]::OSVersion.Version), $((Get-Volume -DriveLetter $d[0]).FileSystem)"
function Flush { $s = [IO.File]::Open($n, 'Open', 'ReadWrite'); $s.Flush($true); $s.Close() }
$ways = [ordered]@{
  'move over' = { [N]::Over($n, $k) }
  'posix' = { [N]::Posix($n, $k, 3) }
  'link, posix' = { [N]::Link($o, $k); [N]::Posix($n, $k, 3) }
  'link, posix, readonly' = { [N]::Link($o, $k); [N]::Posix($n, $k, 0x43) }
  'transaction' = { $t = [N]::Begin(); [N]::Move($t, $k, $o); [N]::Move($t, $n, $k); [N]::Commit($t) }
  'wait in transaction' = { $t = [N]::Begin(); [N]::Move($t, $k, $o); [N]::Move($t, $n, $k); Start-Sleep -Milliseconds 300; [N]::Commit($t) }
}
$what = { param($f) switch ((Get-FileHash $f).Hash) { $oldHash { 'old' } $newHash { 'new' } default { 'other' } } }
$oldHash = (Get-FileHash $env:OLD).Hash; $newHash = (Get-FileHash $env:NEW).Hash
$env:USERPROFILE = $env:HOME = $d
foreach ($running in $false, $true) { foreach ($way in $ways.Keys) { foreach ($round in 1..3) {
  Get-ChildItem $d -File | Remove-Item -Force
  Copy-Item $env:OLD $k; Copy-Item $env:NEW $n; Flush
  $p = if ($running) { Start-Process $k 'service', 'run' -PassThru -WindowStyle Hidden; Start-Sleep 1 }
  [N]::Start($k); $t0 = [Diagnostics.Stopwatch]::StartNew(); $r = 'ok'
  try { & $ways[$way] } catch { $r = $_.Exception.InnerException.Message }
  $t0.Stop(); $m = [N]::Stop()
  $v = if (Test-Path $k) { "$(& $what $k) $(& $k version)" } else { 'GONE' }
  "== running {0,-5} {1,-22} {2,6:0.0} ms  {3}  now {4}  alive {5}  files {6}  {7}" -f $running, $way, $t0.Elapsed.TotalMilliseconds, $m, $v.Split('+')[0], ($p -and -not $p[0].HasExited), ((Get-ChildItem $d -File).Name -join ' '), $r
  if ($p) { $p | Stop-Process -Force -ErrorAction SilentlyContinue; Start-Sleep -Milliseconds 300 }
} } }
'-- killed before the commit'
foreach ($round in 1..3) {
  Get-ChildItem $d -File | Remove-Item -Force -ErrorAction SilentlyContinue
  Copy-Item $env:OLD $k; Copy-Item $env:NEW $n; $p = Start-Process $k 'service', 'run' -PassThru -WindowStyle Hidden; Start-Sleep 1
  $src = Get-Content -Raw $PSCommandPath; $cs = $src.Substring($src.IndexOf("Add-Type @'"), $src.IndexOf("`n'@") - $src.IndexOf("Add-Type @'") + 3)
  Set-Content "$d\..\child-$PID.ps1" "$cs`n`$t = [N]::Begin(); [N]::Move(`$t, '$k', '$o'); [N]::Move(`$t, '$n', '$k'); 'MOVED'; Stop-Process -Id `$PID -Force"
  $said = & (Get-Process -Id $PID).Path -NoProfile -ExecutionPolicy Bypass -File "$d\..\child-$PID.ps1" 2>&1
  [N]::Start($k); $m = [N]::Stop()
  "== killed: child said '$said' exit $LASTEXITCODE; $m; now $((& $k version).Split('+')[0]); files $((Get-ChildItem $d -File).Name -join ' ')"
  $r = 'ok'; try { & $ways['transaction'] } catch { $r = $_.Exception.InnerException.Message }
  "== again: $r; now $((& $k version).Split('+')[0]); files $((Get-ChildItem $d -File).Name -join ' ')"
  $p | Stop-Process -Force; Start-Sleep -Milliseconds 300
}
