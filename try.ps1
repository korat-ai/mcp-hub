$ErrorActionPreference = 'Continue'
$d = Join-Path $env:RUNNER_TEMP 'my bin'; New-Item -ItemType Directory $d | Out-Null
$env:USERPROFILE = Join-Path $env:RUNNER_TEMP 'home'; New-Item -ItemType Directory $env:USERPROFILE | Out-Null
$env:KORAT_TELEMETRY = '0'
$old = "$env:OLD"; $new = "$env:NEW"
$n = 0
function Attempt([string] $what, [scriptblock] $how) {
  $script:n++; $k = Join-Path $d "k$n.exe"; Copy-Item $old $k; Copy-Item $new "$k.new"
  $p = Start-Process $k 'service','run' -PassThru -WindowStyle Hidden; Start-Sleep 3
  $result = try { & $how $k; 'ok' } catch { $_.Exception.GetBaseException().Message }
  $version = if (Test-Path $k) { (& $k version | Select-Object -First 1) } else { 'no program' }
  "== $what`: $result | runs on: $(-not $p.HasExited) | now: $version | $((Get-ChildItem $d -Filter "k$n.*").Name -join ', ')"
  if (-not $p.HasExited) { $p.Kill(); $p.WaitForExit() }
}
Attempt 'delete' { param($k) [IO.File]::Delete($k) }
Attempt 'Move-Item -Force' { param($k) Move-Item "$k.new" $k -Force -ErrorAction Stop }
Attempt 'File.Replace with a backup' { param($k) [IO.File]::Replace("$k.new", $k, "$k.old") }
Attempt 'File.Replace without a backup' { param($k) [IO.File]::Replace("$k.new", $k, [NullString]::Value) }
Attempt 'rename and rename' { param($k) [IO.File]::Move($k, "$k.old"); [IO.File]::Move("$k.new", $k) }
if ($PSVersionTable.PSVersion.Major -ge 7) {
  Attempt 'File.Move with overwrite' { param($k) [IO.File]::Move("$k.new", $k, $true) }
  Attempt 'hard link, then File.Move with overwrite' { param($k) New-Item -ItemType HardLink "$k.old" -Target $k -ErrorAction Stop | Out-Null; [IO.File]::Move("$k.new", $k, $true) }
}
Attempt 'hard link, then File.Replace without a backup' { param($k) New-Item -ItemType HardLink "$k.old" -Target $k -ErrorAction Stop | Out-Null; [IO.File]::Replace("$k.new", $k, [NullString]::Value) }
