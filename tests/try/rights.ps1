. "$PSScriptRoot\common.ps1"
Prepare
$open = 'C:\try'; New-Item -ItemType Directory -Force $open | Out-Null; icacls $open /grant '*S-1-1-0:(OI)(CI)F' /Q
Copy-Item $korat "$open\korat.exe"
Set-Content "$open\inside.ps1" @'
param($out)
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$tag = Split-Path $out -LeafBase
& {
  whoami
  whoami /groups /fo csv | Select-String 'S-1-16-|S-1-5-32-544' | Out-String
  '--- as korat does it now'
  schtasks /Create /TN "Now$tag" /TR 'notepad.exe' /SC ONLOGON /RL LIMITED /IT /F; "exit $LASTEXITCODE"
  $body = { param($user) @"
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
<Triggers><LogonTrigger>$user</LogonTrigger><TimeTrigger><Repetition><Interval>PT1M</Interval></Repetition><StartBoundary>2026-01-01T00:00:00</StartBoundary></TimeTrigger></Triggers>
<Principals><Principal id="Author"><UserId>$sid</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
<Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><ExecutionTimeLimit>PT0S</ExecutionTimeLimit></Settings>
<Actions Context="Author"><Exec><Command>C:\try\korat.exe</Command><Arguments>service run</Arguments></Exec></Actions>
</Task>
"@ }
  '--- XML, trigger for this user'
  & $body "<UserId>$sid</UserId>" | Set-Content "C:\try\$tag.xml" -Encoding Unicode
  schtasks /Create /TN "Xml$tag" /XML "C:\try\$tag.xml" /F; "exit $LASTEXITCODE"
  '--- XML, trigger for any user'
  & $body '' | Set-Content "C:\try\$tag.any.xml" -Encoding Unicode
  schtasks /Create /TN "Any$tag" /XML "C:\try\$tag.any.xml" /F; "exit $LASTEXITCODE"
  '--- run, disable, end, delete the own one'
  schtasks /Run /TN "Xml$tag"; "exit $LASTEXITCODE"; Start-Sleep 5
  Get-Process korat -ErrorAction SilentlyContinue | Format-Table Id, SessionId, StartTime | Out-String
  '' | schtasks /Change /TN "Xml$tag" /DISABLE; "exit $LASTEXITCODE"
  schtasks /End /TN "Xml$tag"; "exit $LASTEXITCODE"
  schtasks /Delete /TN "Xml$tag" /F; "exit $LASTEXITCODE"
  '--- a task that an administrator terminal created for the runner account'
  schtasks /Query /TN Elevated; "exit $LASTEXITCODE"
  '' | schtasks /Change /TN Elevated /DISABLE; "exit $LASTEXITCODE"
  schtasks /End /TN Elevated; "exit $LASTEXITCODE"
  schtasks /Delete /TN Elevated /F; "exit $LASTEXITCODE"
  schtasks /Query /TN Elevated; "exit $LASTEXITCODE"
  'finished'
} *>&1 | Out-File $out -Encoding utf8
'@
$pwsh = (Get-Command pwsh).Source
function Elevated-Task {
  $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
  (Get-Content "$PSScriptRoot\elevated.xml" -Raw).Replace('SID', $sid) | Set-Content "$open\elevated.xml" -Encoding Unicode
  schtasks /Create /TN Elevated /XML "$open\elevated.xml" /F
}
function Result($name) {
  for ($i = 0; $i -lt 60 -and -not (Select-String -Quiet '^finished' "$open\$name.txt" -ErrorAction SilentlyContinue); $i++) { Start-Sleep 1 }
  if (Test-Path "$open\$name.txt") { Get-Content "$open\$name.txt" } else { 'no result' }
}
Elevated-Task
Title 'the same account without administrator rights'
runas /machine:amd64 /trustlevel:0x20000 "`"$pwsh`" -NoProfile -File $open\inside.ps1 $open\basic.txt"; "exit $LASTEXITCODE"
Result basic
Elevated-Task
Title 'an ordinary account'
$word = "Aa1-$([guid]::NewGuid())"
New-LocalUser plain -Password (ConvertTo-SecureString $word -AsPlainText -Force) | Out-Null
Add-LocalGroupMember Users plain -ErrorAction SilentlyContinue
$who = [pscredential]::new("$env:COMPUTERNAME\plain", (ConvertTo-SecureString $word -AsPlainText -Force))
Start-Process $pwsh -Credential $who -LoadUserProfile -WorkingDirectory $open -ArgumentList "-NoProfile -File $open\inside.ps1 $open\plain.txt"
Result plain
schtasks /Delete /TN Elevated /F | Out-Null

Title 'a runtime that ends at once because nobody is signed in: how often does a window appear?'
Remove-Item "$HOME\.korat\credentials"
Elevated-Task
Add-Type @'
using System; using System.Text; using System.Runtime.InteropServices;
public static class Win {
  delegate bool Each(IntPtr w, IntPtr p);
  [DllImport("user32.dll")] static extern bool EnumWindows(Each e, IntPtr p);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr w);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr w, StringBuilder s, int n);
  public static bool Korat() { bool any = false; EnumWindows((w, p) => { var t = new StringBuilder(300); GetWindowText(w, t, 300); if (IsWindowVisible(w) && t.ToString().ToLower().Contains("korat.exe")) any = true; return true; }, IntPtr.Zero); return any; }
}
'@
$clock = [Diagnostics.Stopwatch]::StartNew(); $was = $false
while ($clock.Elapsed.TotalSeconds -lt 200) { $is = [Win]::Korat(); if ($is -ne $was) { "{0,6:N1} s window {1}" -f $clock.Elapsed.TotalSeconds, $(if ($is) { 'appears' } else { 'gone' }); $was = $is }; Start-Sleep -Milliseconds 20 }
Info Elevated
schtasks /Delete /TN Elevated /F
exit 0
