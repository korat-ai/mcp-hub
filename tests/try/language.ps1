. "$PSScriptRoot\common.ps1"
Prepare
& $korat service install; Wait-Daemon 20
Install-Language ru-RU -ErrorAction Stop | Out-String
$sys = "$env:SystemRoot\System32"
Title 'the real program with only its Russian texts'
$only = 'C:\only'; New-Item -ItemType Directory -Force "$only\ru-RU" | Out-Null
Copy-Item "$sys\schtasks.exe" $only; Copy-Item "$sys\ru-RU\schtasks.exe.mui" "$only\ru-RU"
foreach ($page in 65001, 866) { chcp $page; cmd /c "$only\schtasks.exe /Query /TN KoratNode /FO LIST /V" | Select-Object -First 8; "exit $LASTEXITCODE" }
Title 'korat next to that program, which Windows then finds first'
Copy-Item $korat $only
chcp 65001; & "$only\korat.exe" service status
chcp 866; & "$only\korat.exe" service status
Title 'a new sign-in with Russian as its language'
$word = "Aa1-$([guid]::NewGuid())"; $secret = ConvertTo-SecureString $word -AsPlainText -Force
New-LocalUser plain -Password $secret | Out-Null; Add-LocalGroupMember Users plain -ErrorAction SilentlyContinue
$who = [pscredential]::new("$env:COMPUTERNAME\plain", $secret)
icacls $only /grant '*S-1-1-0:(OI)(CI)F' /Q
Set-Content "$only\first.cmd" 'reg add "HKCU\Control Panel\Desktop" /v PreferredUILanguages /t REG_MULTI_SZ /d ru-RU /f > C:\only\first.txt 2>&1'
Set-Content "$only\second.cmd" "chcp 65001 > C:\only\second.txt`r`n$sys\schtasks.exe /Query /TN Missing >> C:\only\second.txt 2>&1`r`n$sys\schtasks.exe /? >> C:\only\second.txt 2>&1"
Start-Process cmd -Credential $who -LoadUserProfile -WorkingDirectory $only -ArgumentList "/c $only\first.cmd" -Wait
Start-Process cmd -Credential $who -LoadUserProfile -WorkingDirectory $only -ArgumentList "/c $only\second.cmd" -Wait
Get-Content "$only\first.txt"; Get-Content "$only\second.txt" -Encoding utf8 | Select-Object -First 12
exit 0
