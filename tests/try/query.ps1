. "$PSScriptRoot\common.ps1"
$place = 'C:\try'; New-Item -ItemType Directory -Force $place | Out-Null; icacls $place /grant 'Users:(OI)(CI)M' | Out-Null
function Ask($title, $arguments) { $text = (cmd /c "schtasks $arguments 2>&1") -join ' / '; "{0,-46} exit {1} (0x{1:X8}) {2}" -f $title, $LASTEXITCODE, $text.Substring(0, [Math]::Min(130, $text.Length)) }
$password = "Aa1-$([guid]::NewGuid())"
New-LocalUser korat-try -Password (ConvertTo-SecureString $password -AsPlainText -Force) | Out-Null; Add-LocalGroupMember Users korat-try
$who = [pscredential]::new("$env:COMPUTERNAME\korat-try", (ConvertTo-SecureString $password -AsPlainText -Force))
function AskOrdinary($title, $arguments) {
  "@schtasks $arguments > $place\out.txt 2>&1`r`n@echo exit %errorlevel% >> $place\out.txt`r`n" | Set-Content "$place\ask.cmd" -Encoding ascii
  Start-Process "$place\ask.cmd" -Credential $who -WorkingDirectory $place -Wait -WindowStyle Hidden
  "{0,-46} {1}" -f $title, ((Get-Content "$place\out.txt" | Where-Object { $_.Trim() }) -join ' / ')
}
Title 'a missing task'
Ask 'administrator' '/Query /TN KoratNode'
Ask 'administrator, /HRESULT' '/Query /TN KoratNode /HRESULT'
AskOrdinary 'ordinary user' '/Query /TN KoratNode'
AskOrdinary 'ordinary user, /HRESULT' '/Query /TN KoratNode /HRESULT'
Ask 'all tasks, first characters' '/Query /FO CSV /NH'
Ask 'root folder' '/Query /TN \ /FO CSV /NH'

Title 'the task of the administrator'
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
(Get-Content "$PSScriptRoot\elevated.xml" -Raw).Replace('SID', $sid) | Set-Content "$place\task.xml" -Encoding unicode
Ask 'create' "/Create /TN KoratNode /XML $place\task.xml /F"
Ask 'administrator, /HRESULT' '/Query /TN KoratNode /HRESULT'
AskOrdinary 'ordinary user' '/Query /TN KoratNode'
AskOrdinary 'ordinary user, /HRESULT' '/Query /TN KoratNode /HRESULT'
AskOrdinary 'ordinary user creates over it, /HRESULT' "/Create /TN KoratNode /XML $place\task.xml /F /HRESULT"

Title 'the task may not be read by the one who created it'
$scheduler = New-Object -ComObject Schedule.Service; $scheduler.Connect(); $task = $scheduler.GetFolder('\').GetTask('KoratNode')
$rights = $task.GetSecurityDescriptor(4); $rights
$task.SetSecurityDescriptor($rights.Insert($rights.IndexOf('('), "(D;;GRGX;;;$sid)"), 0)
Ask 'administrator, /HRESULT' '/Query /TN KoratNode /HRESULT'

Title 'the Task Scheduler does not run'
$service = Get-CimInstance Win32_Service -Filter "Name='Schedule'"; "$($service.State) $($service.ProcessId) $($service.PathName)"
"others in the process: $((Get-CimInstance Win32_Service -Filter "ProcessId=$($service.ProcessId)").Name -join ',')"
(sc.exe stop Schedule) -join ' '
taskkill /F /PID $service.ProcessId
foreach ($i in 1..12) {
  "state $((Get-Service Schedule).Status)"
  Ask 'missing, /HRESULT' '/Query /TN KoratMissing /HRESULT'
  Ask 'missing' '/Query /TN KoratMissing'
  Ask 'create, /HRESULT' "/Create /TN KoratMissing /XML $place\task.xml /HRESULT"
  if ($i -gt 2 -and (Get-Service Schedule).Status -eq 'Running') { break }
  Start-Sleep 10
}
exit 0
