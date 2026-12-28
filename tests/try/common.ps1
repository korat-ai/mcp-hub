$ErrorActionPreference = 'Continue'
$korat = "$HOME\korat check\korat.exe"
function Title($text) { Write-Host "`n===== $text" }
function Daemon { @(Get-CimInstance Win32_Process -Filter "Name='korat.exe'" | Where-Object CommandLine -like '*service run*') }
function Show { Daemon | ForEach-Object { "daemon pid=$($_.ProcessId) parent=$($_.ParentProcessId) session=$($_.SessionId) started=$($_.CreationDate.ToString('HH:mm:ss')) $($_.CommandLine)" }; if (-not (Daemon)) { 'no daemon' } }
function Wait-Daemon($seconds, $not = 0) {
  $clock = [Diagnostics.Stopwatch]::StartNew()
  while ($clock.Elapsed.TotalSeconds -lt $seconds) {
    $found = Daemon | Where-Object ProcessId -ne $not
    if ($found) { "a daemon after $([int]$clock.Elapsed.TotalSeconds) s"; return }
    Start-Sleep 1
  }
  "NO daemon after $seconds s"
}
function Info($name) { $i = Get-ScheduledTaskInfo -TaskName $name -ErrorAction SilentlyContinue; "state=$((Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue).State) last=$($i.LastRunTime) result=$($i.LastTaskResult) next=$($i.NextRunTime) missed=$($i.NumberOfMissedRuns)" }
function Prepare {
  dotnet publish apps/Korat.Cli -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:PublishTrimmed=true -o "$HOME\korat build" -v q
  New-Item -ItemType Directory -Force "$HOME\korat check", "$HOME\.korat", "$env:APPDATA\korat" | Out-Null
  Copy-Item "$HOME\korat build\Korat.Cli.exe" $korat
  '{"AccessToken":"made-up","Scope":"openid","ExpiresAt":"2099-01-01T00:00:00+00:00","CloudUrl":"http://127.0.0.1:9","RefreshToken":null,"Issuer":null}' | Set-Content "$HOME\.korat\credentials"
  '{"SpaceId":"","NodeId":"node-1","CloudUrl":"http://127.0.0.1:9","CloudGrpcUrl":"http://127.0.0.1:9","McpServers":[],"Agents":[],"InferencePoints":[]}' | Set-Content "$env:APPDATA\korat\config.json"
}
