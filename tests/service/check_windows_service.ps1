# Takes the released form of korat through the life of its Windows service with the real Task
# Scheduler: installation, answers to an app, a crash, a stop and another start, reinstallation, its log, removal,
# a missing sign-in, a user without administrator rights, the registry fallback, and servers behind npx and uvx.
# The steps are in tests/Korat.Cli.Tests/WindowsServiceTests.cs.
#
#   ./tests/service/check_windows_service.ps1 [-ThrowAwayMachine]
#
# It installs the service for the user who runs it, creates a second user and sets a variable for the
# whole machine. That is only for a machine that is thrown away. It needs administrator rights, a
# desktop session, a .NET SDK, npx, uvx, and in KORAT_TEST_LAUNCHERS the directory with the packages
# from tests/launchers, see docs/dev/cli.md.
param([switch] $ThrowAwayMachine)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

if ($env:GITHUB_ACTIONS -ne 'true' -and -not $ThrowAwayMachine) {
  Write-Error "This installs a service and creates a user. On a machine that is thrown away: $PSCommandPath -ThrowAwayMachine"
}

Set-Location "$PSScriptRoot/../.."
$user = 'korat-check'
$place = Join-Path $env:SystemDrive 'korat check' # every user can read it, unlike the runner's directories
# Every one of them has to pass. A test that was skipped or is gone has checked nothing.
$scenarios = @(
  'It_runs_from_the_installation_to_the_removal'
  'Its_log_has_what_happened_and_nothing_that_was_said'
  'Started_in_a_terminal_it_writes_there(shell: True)'
  'Started_in_a_terminal_it_writes_there(shell: False)'
  'A_server_behind_a_launcher_answers_and_ends_with_it(launcher: "npx.cmd")'
  'A_server_behind_a_launcher_answers_and_ends_with_it(launcher: "uvx.exe")'
  'After_every_start_it_has_its_sign_in_and_servers_and_answers'
  'It_stays_until_somebody_signs_in'
  'One_of_its_MCP_servers_cannot_remove_it(command: "install")'
  'One_of_its_MCP_servers_cannot_remove_it(command: "reinstall")'
  'One_of_its_MCP_servers_cannot_remove_it(command: "uninstall")'
  'Without_the_right_to_create_a_task_it_starts_from_the_registry'
  'Installed_twice_from_the_registry_it_runs_once_until_it_is_removed'
  'Its_removal_also_ends_a_runtime_that_was_started_by_hand'
  'Installed_and_removed_at_the_same_time_nothing_is_left_halfway'
  'An_ordinary_user_can_install_it_and_is_told_when_an_administrator_did'
  'Its_status_does_not_depend_on_the_language_of_Windows'
  'Its_task_is_switched_off_before_its_runtime_is_ended'
  'Its_removal_succeeds_only_when_there_is_no_task(answer: -2147024894, fallback: False)'
  'Its_removal_succeeds_only_when_there_is_no_task(answer: -2147024894, fallback: True)'
  'Its_removal_succeeds_only_when_there_is_no_task(answer: -2147024893, fallback: True)'
  'Its_removal_succeeds_only_when_there_is_no_task(answer: -2147023174, fallback: True)'
  'Its_removal_succeeds_only_when_there_is_no_task(answer: -2147023174, fallback: False)'
)
if ((Get-LocalUser $user -ErrorAction SilentlyContinue) -or (Test-Path $place)) {
  Write-Error "This machine already has $user or $place. Nothing was changed."
}

try {
  dotnet publish apps/Korat.Cli -c Release -r win-x64 --self-contained '-p:PublishSingleFile=true' '-p:PublishTrimmed=true' `
    '-p:Version=0.0.1' '-p:InformationalVersion=0.0.1' -o "$place\build"
  Copy-Item "$place\build\Korat.Cli.exe" "$place\korat.exe"
  dotnet build tests/Korat.Cli.Tests -o "$place\tests"

  # The scheduler and the second user get nothing from the environment of the tests.
  [Environment]::SetEnvironmentVariable('KORAT_TELEMETRY', '0', 'Machine')
  $env:KORAT_TELEMETRY = '0'
  $env:KORAT_TEST_WINDOWS_SERVICE_PROGRAM = "$place\korat.exe"
  $env:KORAT_TEST_ORDINARY_USER = $user
  $env:KORAT_TEST_ORDINARY_PASSWORD = "Aa1-$([guid]::NewGuid())"
  New-LocalUser $user -Password (ConvertTo-SecureString $env:KORAT_TEST_ORDINARY_PASSWORD -AsPlainText -Force) | Out-Null
  Add-LocalGroupMember Users $user

  dotnet test "$place\tests\Korat.Cli.Tests.dll" --filter FullyQualifiedName~WindowsServiceTests `
    --logger 'console;verbosity=normal' | Tee-Object -Variable results
  foreach ($scenario in $scenarios) {
    if (-not ($results -like "* Passed Korat.Cli.Tests.WindowsServiceTests.$scenario ``[*")) { Write-Error "Not checked: $scenario" }
  }
}
finally {
  [Environment]::SetEnvironmentVariable('KORAT_TELEMETRY', $null, 'Machine')
  if (Get-LocalUser $user -ErrorAction SilentlyContinue) {
    $sid = (Get-LocalUser $user).SID.Value
    Remove-LocalUser $user
    Get-CimInstance Win32_UserProfile -Filter "SID='$sid'" | Remove-CimInstance -ErrorAction Continue
  }
  Remove-Item $place -Recurse -Force -ErrorAction Continue
}
