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

$open = 'C:\try'
function Xml($sid, $logon) { (Get-Content "$PSScriptRoot\elevated.xml" -Raw).Replace('<LogonTrigger><UserId>SID</UserId></LogonTrigger>', $logon).Replace('SID', $sid) }
Set-Content "$open\inside.cmd" @'
@echo off
echo started
whoami
whoami /groups /fo csv | findstr "S-1-16- S-1-5-32-544"
echo --- as korat does it now
schtasks /Create /TN "Now%1" /TR notepad.exe /SC ONLOGON /RL LIMITED /IT /F
echo exit %errorlevel%
echo --- XML, trigger for any user
schtasks /Create /TN "Any%1" /XML C:\try\%1.any.xml /F
echo exit %errorlevel%
echo --- XML, trigger for this user
schtasks /Create /TN "Xml%1" /XML C:\try\%1.xml /F
echo exit %errorlevel%
schtasks /Query /TN "Xml%1" /FO LIST
schtasks /Run /TN "Xml%1"
echo exit %errorlevel%
echo --- disable, end, delete the own one
schtasks /Change /TN "Xml%1" /DISABLE < nul
echo exit %errorlevel%
schtasks /End /TN "Xml%1"
echo exit %errorlevel%
schtasks /Delete /TN "Xml%1" /F
echo exit %errorlevel%
echo --- a task that an administrator terminal created for this account
schtasks /Query /TN "Elevated%1"
echo exit %errorlevel%
schtasks /Change /TN "Elevated%1" /DISABLE < nul
echo exit %errorlevel%
schtasks /End /TN "Elevated%1"
echo exit %errorlevel%
schtasks /Create /TN "Elevated%1" /XML C:\try\%1.xml /F
echo exit %errorlevel%
schtasks /Delete /TN "Elevated%1" /F
echo exit %errorlevel%
schtasks /Query /TN "Elevated%1"
echo exit %errorlevel%
'@
Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System' | Select-Object EnableLUA, ConsentPromptBehaviorAdmin, FilterAdministratorToken | Format-List
foreach ($name in 'plain', 'boss') {
  Title $name
  $secret = ConvertTo-SecureString "Aa1-$([guid]::NewGuid())" -AsPlainText -Force
  $sid = (New-LocalUser $name -Password $secret).SID.Value
  Add-LocalGroupMember Users $name -ErrorAction SilentlyContinue
  if ($name -eq 'boss') { Add-LocalGroupMember Administrators $name }
  Xml $sid "<LogonTrigger><UserId>$sid</UserId></LogonTrigger>" | Set-Content "$open\$name.xml" -Encoding Unicode
  Xml $sid '<LogonTrigger></LogonTrigger>' | Set-Content "$open\$name.any.xml" -Encoding Unicode
  schtasks /Create /TN "Elevated$name" /XML "$open\$name.xml" /F
  $who = [pscredential]::new("$env:COMPUTERNAME\$name", $secret)
  $p = Start-Process cmd -Credential $who -LoadUserProfile -WorkingDirectory $open -ArgumentList "/c $open\inside.cmd $name" -RedirectStandardOutput "$open\$name.out" -RedirectStandardError "$open\$name.err" -PassThru
  if (-not $p.WaitForExit(90000)) { 'still running'; $p.Kill($true) }
  "ended with $($p.ExitCode)"
  Get-Content "$open\$name.out"; '... errors:'; Get-Content "$open\$name.err"
}
Title 'the race: end the task, wait for the next minute, then delete'
$mine = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
Xml $mine '<LogonTrigger></LogonTrigger>' | Set-Content "$open\race.xml" -Encoding Unicode
foreach ($disable in $false, $true) {
  "disable first: $disable"
  schtasks /Create /TN Race /XML "$open\race.xml" /F; schtasks /Run /TN Race; Wait-Daemon 20
  if ($disable) { cmd /c 'schtasks /Change /TN Race /DISABLE < nul'; "exit $LASTEXITCODE" }
  schtasks /End /TN Race; Start-Sleep 65
  schtasks /Delete /TN Race /F; Start-Sleep 3; Show
  Daemon | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
}
exit 0
