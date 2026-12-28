. "$PSScriptRoot\common.ps1"
Prepare
& $korat service install
Wait-Daemon 20
& $korat service status
Title 'install Russian'
$clock = [Diagnostics.Stopwatch]::StartNew()
try { Install-Language ru-RU -ErrorAction Stop | Out-String } catch { "failed: $_" }
"took $([int]$clock.Elapsed.TotalSeconds) s"
Get-InstalledLanguage | Out-String
Get-ChildItem C:\Windows\System32 -Directory | Where-Object Name -match '^[a-z]{2}-[A-Z]{2}$' | ForEach-Object { "$($_.Name) schtasks=$(Test-Path "$($_.FullName)\schtasks.exe.mui")" }
Title 'switch this user'
Set-ItemProperty 'HKCU:\Control Panel\Desktop' PreferredUILanguages ([string[]]'ru-RU') -Type MultiString
chcp 65001
cmd /c "schtasks /Query /TN KoratNode /FO LIST /V"
& $korat service status
chcp 866
cmd /c "schtasks /Query /TN KoratNode /FO LIST /V" | Select-Object -First 8
& $korat service status
exit 0
