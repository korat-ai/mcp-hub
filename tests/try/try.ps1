$ErrorActionPreference = 'Stop'
$env:KORAT_TELEMETRY = '0'
[Environment]::SetEnvironmentVariable('KORAT_TELEMETRY', '0', 'Machine')
$place = 'C:\try it'
dotnet publish apps/Korat.Cli -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:PublishTrimmed=true -p:Version=0.0.1 -p:InformationalVersion=0.0.1 -o "$place\korat" | Select-Object -Last 1
Rename-Item "$place\korat\Korat.Cli.exe" korat.exe
dotnet publish tests/try -c Release -o "$place\plain" | Select-Object -Last 1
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
function Say { if (Test-Path $log) { Get-Content $log | Write-Host; Remove-Item $log } else { Write-Host "  IT SAID NOTHING" } }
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

$log = "$env:USERPROFILE\.korat\logs\service.log"
Section 'korat, started by the Task Scheduler (service install)'
Watching 8 { & $korat service install | Out-Host }
& $watch list
& $korat service status | Out-Host
Picture 'task'
Section 'the same after a crash'
Stop-Process -Name korat -Force
Watching 65 { }
Write-Host "runtimes after a minute: $((Get-Process korat -ErrorAction SilentlyContinue | Measure-Object).Count)"
& $watch list
Section 'ended by the Task Scheduler'
Stop-ScheduledTask KoratNode; Start-Sleep 3
Write-Host "runtimes left: $((Get-Process korat -ErrorAction SilentlyContinue | Measure-Object).Count)"
& $korat service uninstall | Out-Host
Say; EndAll

Section 'korat, as from the registry at sign-in (the shell starts it)'
Watching 6 { Start-Process $korat -ArgumentList 'service run --background' }
& $watch list
EndAll; Say
Section 'korat, as the installation starts the fallback (hidden)'
Watching 6 { Start-Process $korat -ArgumentList 'service run --background' -WindowStyle Hidden }
& $watch list
EndAll; Say
Section 'service run without the option, by the shell and by the Task Scheduler: as before'
Watching 6 { Start-Process $korat -ArgumentList 'service run' }
EndAll; Say
Watching 6 { Task $korat 'service run' }
EndAll; Say
Section 'korat is all that a terminal starts'
$terminal = Get-AppxPackage -AllUsers Microsoft.WindowsTerminal* | ForEach-Object { Join-Path $_.InstallLocation 'wt.exe' } | Where-Object { Test-Path $_ } | Select-Object -First 1
Write-Host "  Windows Terminal: $terminal"
if ($terminal) { Watching 9 { Start-Process $terminal -ArgumentList "-w new `"$korat`" service run" }; & $watch list; Picture 'direct-wt'; EndAll; Say }
Watching 6 { Start-Process conhost.exe -ArgumentList "`"$korat`" service run" }
& $watch list
Picture 'direct-conhost'
EndAll; Say
Section 'korat, by hand in a terminal'
Watching 6 { Start-Process cmd.exe -ArgumentList "/d /k `"`"$korat`" service run`"" }
& $watch list
Picture 'terminal'
EndAll; Say
Get-Process cmd -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep 1
Section 'another command, started by the shell without a terminal'
Watching 6 { Start-Process $korat -ArgumentList 'version' }
Section 'another command, in a terminal'
Watching 6 { Start-Process cmd.exe -ArgumentList "/d /k `"`"$korat`" version`"" }
Picture 'version'
Get-Process cmd -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep 1
Section 'another command, its output read'
Write-Host "read: $(& $korat version)"
