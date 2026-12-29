$ErrorActionPreference = 'Stop'
$env:KORAT_TELEMETRY = '0'
[Environment]::SetEnvironmentVariable('KORAT_TELEMETRY', '0', 'Machine')
$place = 'C:\try it'
dotnet publish apps/Korat.Cli -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:PublishTrimmed=true -p:Version=0.0.1 -p:InformationalVersion=0.0.1 -o "$place\korat" | Select-Object -Last 1
Rename-Item "$place\korat\Korat.Cli.exe" korat.exe
dotnet publish tests/try -c Release -o "$place\plain" | Select-Object -Last 1
Remove-Item tests/try/obj, tests/try/bin -Recurse -Force
dotnet publish tests/try -c Release -p:Detached=true -o "$place\detached" | Select-Object -Last 1
$korat = "$place\korat\korat.exe"; $watch = "$place\plain\try.exe"

function Section($text) { Write-Host "`n=== $text" }
function Watching($seconds, [scriptblock] $action) {
  $file = [IO.Path]::GetTempFileName()
  $w = Start-Process $watch -ArgumentList 'watch', $seconds -RedirectStandardOutput $file -NoNewWindow -PassThru
  Start-Sleep -Milliseconds 700
  & $action
  $w.WaitForExit()
  Get-Content $file | Write-Host
}
function Picture($name) {
  Add-Type -AssemblyName System.Windows.Forms, System.Drawing
  $b = [Windows.Forms.Screen]::PrimaryScreen.Bounds
  $i = New-Object Drawing.Bitmap $b.Width, $b.Height
  $g = [Drawing.Graphics]::FromImage($i)
  $g.CopyFromScreen($b.Location, [Drawing.Point]::Empty, $b.Size)
  $m = New-Object IO.MemoryStream; $i.Save($m, [Drawing.Imaging.ImageFormat]::Png)
  Write-Host "PICTURE $name $([Convert]::ToBase64String($m.ToArray()))"
}
function EndAll { Get-Process korat, try -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep 1 }
function Task($command, $arguments) {
  $user = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
  $xml = @"
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <Principals><Principal id="Author"><UserId>$user</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
  <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries></Settings>
  <Actions Context="Author"><Exec><Command>$([Security.SecurityElement]::Escape($command))</Command><Arguments>$([Security.SecurityElement]::Escape($arguments))</Arguments></Exec></Actions>
</Task>
"@
  Register-ScheduledTask -TaskName TryWindow -Xml $xml -Force | Out-Null
  Start-ScheduledTask TryWindow
}

Section 'the machine'
Get-CimInstance Win32_OperatingSystem | ForEach-Object { Write-Host "$($_.Caption) build $($_.BuildNumber)" }
Write-Host "session $((Get-Process -Id $PID).SessionId), explorer: $((Get-Process explorer -ErrorAction SilentlyContinue | Measure-Object).Count)"
Get-ItemProperty 'HKCU:\Console\%%Startup' -ErrorAction SilentlyContinue | Select-Object Delegation* | Out-String | Write-Host
& $watch list
Picture 'before'

Section 'korat of main, started by the Task Scheduler (service install)'
Watching 8 { & $korat service install | Out-Host }
& $watch list
Picture 'task'
Section 'the same, status'
& $korat service status | Out-Host
Section 'its window is closed'
Add-Type 'using System; using System.Runtime.InteropServices; public class Post { [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr w, uint m, IntPtr a, IntPtr b); [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindowW(string c, string t); }'
$runtime = Get-Process korat -ErrorAction SilentlyContinue
Write-Host "runtime $($runtime.Id) main window $($runtime.MainWindowHandle) '$($runtime.MainWindowTitle)'"
if ($runtime.MainWindowHandle -ne 0) {
  [void][Post]::PostMessage($runtime.MainWindowHandle, 0x10, [IntPtr]::Zero, [IntPtr]::Zero)
  Start-Sleep 6
  Write-Host "runtime left: $((Get-Process korat -ErrorAction SilentlyContinue | Measure-Object).Count)"
  Watching 62 { }
  Write-Host "runtimes after a minute: $((Get-Process korat -ErrorAction SilentlyContinue | Measure-Object).Count)"
}
& $korat service uninstall | Out-Host
EndAll

Section 'korat of main, as from the registry at sign-in (the shell starts it)'
Watching 6 { Start-Process $korat -ArgumentList 'service run' }
& $watch list
EndAll
Section 'korat of main, as the installation starts the fallback (hidden)'
Watching 6 { Start-Process $korat -ArgumentList 'service run' -WindowStyle Hidden }
& $watch list
EndAll
Section 'korat of main, by hand in a terminal'
Watching 6 { Start-Process cmd.exe -ArgumentList "/d /k `"`"$korat`" service run`"" }
& $watch list
Picture 'terminal'
EndAll
Get-Process cmd -ErrorAction SilentlyContinue | Where-Object MainWindowTitle | Stop-Process -Force

$log = "$place\self.txt"
foreach ($kind in 'plain', 'detached') {
  foreach ($what in 'keep', 'free') {
    Section "$kind $what, started by the Task Scheduler"
    Watching 6 { Task "$place\$kind\try.exe" "self $what `"$log`"" }
    Get-Content $log | Write-Host; Remove-Item $log; EndAll
    Section "$kind $what, started by the shell"
    Watching 5 { Start-Process "$place\$kind\try.exe" -ArgumentList "self $what `"$log`"" }
    Get-Content $log | Write-Host; Remove-Item $log; EndAll
  }
  Section "$kind keep, in a terminal"
  Watching 5 { Start-Process cmd.exe -ArgumentList "/d /k `"`"$place\$kind\try.exe`" self keep `"$log`"`"" }
  Get-Content $log | Write-Host; Remove-Item $log; EndAll
  Get-Process cmd -ErrorAction SilentlyContinue | Where-Object MainWindowTitle | Stop-Process -Force
  Section "$kind keep, output redirected, without a window"
  $i = New-Object Diagnostics.ProcessStartInfo "$place\$kind\try.exe", "self keep `"$log`""
  $i.RedirectStandardOutput = $true; $i.RedirectStandardError = $true; $i.CreateNoWindow = $true; $i.UseShellExecute = $false
  $p = [Diagnostics.Process]::Start($i); Start-Sleep 3; Write-Host "  read: $($p.StandardOutput.ReadLine())"
  Get-Content $log | Write-Host; Remove-Item $log; EndAll
}
Section 'plain keep behind conhost --headless, started by the Task Scheduler'
Watching 6 { Task "$env:SystemRoot\System32\conhost.exe" "--headless `"$place\plain\try.exe`" self keep `"$log`"" }
if (Test-Path $log) { Get-Content $log | Write-Host }
EndAll
Unregister-ScheduledTask TryWindow -Confirm:$false
