$ErrorActionPreference = 'Stop'
$env:KORAT_TELEMETRY = '0'
[Environment]::SetEnvironmentVariable('KORAT_TELEMETRY', '0', 'Machine')
$place = 'C:\try it'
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

$log = "$env:USERPROFILE\self.txt"
foreach ($kind in 'plain', 'detached') {
  foreach ($what in 'ask', 'leave') {
    Section "$kind $what, started by the Task Scheduler"
    Watching 5 { Task "$place\$kind\try.exe" "self $what `"$log`"" }
    Say; EndAll
    Section "$kind $what, started by the shell"
    Watching 5 { Start-Process "$place\$kind\try.exe" -ArgumentList "self $what `"$log`"" }
    Say; EndAll
    Section "$kind $what, started by the shell, hidden"
    Watching 5 { Start-Process "$place\$kind\try.exe" -ArgumentList "self $what `"$log`"" -WindowStyle Hidden }
    Say; EndAll
    foreach ($flags in @(0x8, 'DETACHED_PROCESS'), @(0x08000000, 'CREATE_NO_WINDOW'), @(0x10, 'CREATE_NEW_CONSOLE')) {
      Section "$kind $what, created with $($flags[1])"
      Watching 5 { & $watch start $flags[0] "$place\$kind\try.exe" self $what $log }
      Say; EndAll
    }
    Section "$kind $what, in a terminal"
    Watching 5 { Start-Process cmd.exe -ArgumentList "/d /k `"`"$place\$kind\try.exe`" self $what `"$log`"`"" }
    Say; EndAll
    Get-Process cmd -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep 1
    Section "$kind $what, output redirected, without a window"
    $i = New-Object Diagnostics.ProcessStartInfo "$place\$kind\try.exe", "self $what `"$log`""
    $i.RedirectStandardOutput = $true; $i.RedirectStandardError = $true; $i.CreateNoWindow = $true; $i.UseShellExecute = $false
    $p = [Diagnostics.Process]::Start($i); Start-Sleep 2; Write-Host "  read: $($p.StandardOutput.ReadLine())"
    Say; EndAll
  }
}
Unregister-ScheduledTask TryWindow -Confirm:$false
