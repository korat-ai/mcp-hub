. "$PSScriptRoot\common.ps1"
Add-Type @'
using System; using System.Text; using System.Collections.Generic; using System.Runtime.InteropServices;
public static class Win {
  delegate bool Each(IntPtr w, IntPtr p);
  [DllImport("user32.dll")] static extern bool EnumWindows(Each e, IntPtr p);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr w);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr w, out uint pid);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr w, StringBuilder s, int n);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr w, StringBuilder s, int n);
  public static List<string> All() { var all = new List<string>(); EnumWindows((w, p) => { uint pid; GetWindowThreadProcessId(w, out pid); var c = new StringBuilder(200); GetClassName(w, c, 200); var t = new StringBuilder(200); GetWindowText(w, t, 200); if (IsWindowVisible(w)) all.Add("visible pid=" + pid + " class=" + c + " title=" + t); return true; }, IntPtr.Zero); return all; }
}
'@
Title 'where this runs'
"session $((Get-Process -Id $PID).SessionId), $(whoami), $([Environment]::OSVersion.Version)"
query session
whoami /groups | Select-String 'Label'
Get-Culture | Format-List Name; Get-UICulture | Format-List Name
Prepare

Title 'install with the present code'
& $korat service install; "exit $LASTEXITCODE"
Wait-Daemon 20; Show
Info KoratNode
schtasks /Query /TN KoratNode /XML
& $korat service status
Title 'windows on the desktop'
[Win]::All()
Get-Content "$HOME\.korat\service.pid"

Title 'end by force'
$first = (Daemon)[0].ProcessId
Stop-Process -Id $first -Force
Wait-Daemon 150 $first; Info KoratNode
& $korat service status

Title 'uninstall'
& $korat service uninstall; "exit $LASTEXITCODE"
Start-Sleep 3; Show; Info KoratNode

$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
function Definition($triggers, $settings) { @"
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <Triggers>$triggers</Triggers>
  <Principals><Principal id="Author"><UserId>$sid</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    $settings
  </Settings>
  <Actions Context="Author"><Exec><Command>$korat</Command><Arguments>service run</Arguments></Exec></Actions>
</Task>
"@ }
$logon = "<LogonTrigger><UserId>$sid</UserId></LogonTrigger>"
$again = "<Repetition><Interval>PT1M</Interval></Repetition>"
$restart = '<RestartOnFailure><Interval>PT1M</Interval><Count>255</Count></RestartOnFailure>'
$variants = [ordered]@{
  'restart on failure' = (Definition $logon $restart)
  'logon trigger that repeats' = (Definition "<LogonTrigger>$again<UserId>$sid</UserId></LogonTrigger>" '')
  'logon trigger, and a time trigger that repeats' = (Definition "$logon<TimeTrigger>$again<StartBoundary>2026-01-01T00:00:00</StartBoundary></TimeTrigger>" '')
}
foreach ($name in $variants.Keys) {
  Title "variant: $name"
  $file = "$env:TEMP\task.xml"
  $variants[$name] | Set-Content $file -Encoding Unicode
  schtasks /Create /TN KoratTry /XML $file /F
  schtasks /Run /TN KoratTry
  Wait-Daemon 20
  $pidNow = (Daemon)[0].ProcessId
  Stop-Process -Id $pidNow -Force
  Wait-Daemon 150 $pidNow; Info KoratTry
  if ($name -eq 'restart on failure') { schtasks /Query /TN KoratTry /XML }
  'end with schtasks:'
  $pidNow = (Daemon | Select-Object -First 1).ProcessId
  schtasks /End /TN KoratTry
  Wait-Daemon 90 $pidNow; Info KoratTry
  'delete while it runs:'
  schtasks /Run /TN KoratTry; Wait-Daemon 10
  schtasks /End /TN KoratTry; schtasks /Delete /TN KoratTry /F
  Start-Sleep 5; Show
  Daemon | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
  Wait-Daemon 75
}

Title 'the same without administrator rights'
$variants['logon trigger, and a time trigger that repeats'] | Set-Content "$HOME\task.xml" -Encoding Unicode
@"
@echo off
whoami /groups | findstr /C:"Mandatory Label" /C:"BUILTIN\Administrators"
echo --- as korat does it now
schtasks /Create /TN KoratPlain /TR "notepad.exe" /SC ONLOGON /RL LIMITED /IT /F
echo exit %errorlevel%
echo --- with XML
schtasks /Create /TN KoratXml /XML "$HOME\task.xml" /F
echo exit %errorlevel%
echo --- korat itself
"$korat" service install
echo exit %errorlevel%
echo finished
"@ | Set-Content "$HOME\plain.cmd" -Encoding ascii
"@call `"$HOME\plain.cmd`" > `"$HOME\plain.txt`" 2>&1" | Set-Content "$HOME\outer.cmd" -Encoding ascii
runas /trustlevel:0x20000 "cmd /c $HOME\outer.cmd"
"runas exit $LASTEXITCODE"
for ($i = 0; $i -lt 60 -and -not (Select-String -Quiet 'finished' "$HOME\plain.txt" -ErrorAction SilentlyContinue); $i++) { Start-Sleep 1 }
Get-Content "$HOME\plain.txt"
Show; Info KoratNode; Info KoratXml; Info KoratPlain
Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' | Out-String
exit 0
