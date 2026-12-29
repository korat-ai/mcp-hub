#!/usr/bin/env bash
# Takes the released form of korat through the life of its Linux service with the real systemd:
# installation, a crash, a new session of the user, reinstallation, an update, removal, and the refusal to be
# removed by one of its own MCP servers. The steps are in tests/Korat.Cli.Tests/LinuxServiceTests.cs.
#
#   tests/service/check_linux_service.sh <checkout of an earlier version> [--throw-away-machine]
#
# The earlier version is updated to this one and comes back. docs/dev/cli.md names the commit.
#
# It creates a user with passwordless sudo for two commands and removes the user again. That is only
# for a machine that is thrown away. It needs systemd as the first process, sudo, and a .NET SDK in a
# directory that every user can read.
set -euo pipefail

if [ ! -d "${1:-}/apps/Korat.Cli" ]; then
  echo "Usage: $0 <checkout of an earlier version> [--throw-away-machine]" >&2
  exit 2
fi
if [ "${GITHUB_ACTIONS:-}" != true ] && [ "${2:-}" != --throw-away-machine ]; then
  echo "This creates a user and changes sudo. On a machine that is thrown away: $0 $1 --throw-away-machine" >&2
  exit 2
fi

earlier=$(realpath "$1")
cd "$(dirname "$0")/../.."
user=korat-check
rights=/etc/sudoers.d/$user
# Every one of them has to pass. A test that was skipped or is gone has checked nothing.
scenarios=(
  'It_runs_from_the_installation_to_the_removal'
  'Its_update_ends_no_session_and_names_the_reinstallation(way: "install.sh")'
  'Its_update_names_the_reinstallation_when_it_does_not_run(way: "install.sh")'
  'Its_update_ends_no_session_and_names_the_reinstallation(way: "korat upgrade")'
  'Its_update_names_the_reinstallation_when_it_does_not_run(way: "korat upgrade")'
  'From_an_earlier_version_it_goes_on_and_starts_again_as_the_current_one(way: "install.sh")'
  'From_an_earlier_version_it_goes_on_and_starts_again_as_the_current_one(way: "korat upgrade")'
  'Back_at_an_earlier_version_it_goes_on_and_starts_again_as_that_one'
  'One_of_its_MCP_servers_cannot_remove_it(command: "reinstall")'
  'One_of_its_MCP_servers_cannot_remove_it(command: "uninstall")'
)

# What exists so far, for the clean-up.
build='' uid=''

clean_up() {
  local status=$? problems=0
  trap - EXIT
  set +e
  if [ -n "$uid" ]; then
    if [ "$status" != 0 ]; then sudo journalctl --no-pager -n 100 "_UID=$uid"; fi
    sudo loginctl disable-linger "$user" || problem "$user would still be started with the machine"
    sudo systemctl stop "user@$uid.service" "user-runtime-dir@$uid.service" || problem "the systemd of $user did not stop"
    # If the tests have crashed, Ubuntu's apport still writes a report with the rights of this user.
    for _ in $(seq 100); do pgrep -x apport > /dev/null || break; sleep 0.2; done
    if pgrep -l -u "$uid"; then
      problem "these processes of $user were still running"
      sudo pkill -KILL -u "$uid"
      sleep 1
    fi
    sudo rm -f "$rights" || problem "$rights is left"
    for directory in /tmp /var/tmp /var/crash; do
      [ ! -d "$directory" ] || sudo find "$directory" -user "$uid" -delete || problem "files of $user are left in $directory"
    done
    sudo userdel --remove "$user" || problem "$user or the home directory is left"
  fi
  if [ -n "$build" ]; then rm -rf "$build" || problem "$build is left"; fi
  # The first failure is the one to report.
  if [ "$status" = 0 ] && [ "$problems" != 0 ]; then status=1; fi
  exit "$status"
}
problem() {
  echo "Clean-up: $1." >&2
  problems=$((problems + 1))
}
trap clean_up EXIT

if getent passwd "$user" || sudo test -e "$rights"; then
  echo "This machine already has $user. Nothing was changed." >&2
  exit 2
fi
dotnet=$(readlink -f "$(command -v dotnet)")
build=$(mktemp -d)
publish() {
  dotnet publish apps/Korat.Cli -c Release -r "linux-$(uname -m | sed 's/x86_64/x64/; s/aarch64/arm64/')" \
    --self-contained -p:PublishSingleFile=true -p:PublishTrimmed=true "$@"
}
publish -p:Version=0.0.1 -p:InformationalVersion=0.0.1 -o "$build/korat"
# The next version, for the update. It is never as long as the one before: here for its symbols.
publish -p:Version=0.0.2 -p:InformationalVersion=0.0.2 -p:DebugType=embedded -o "$build/next"
(cd "$earlier" && publish -p:Version=0.0.0 -p:InformationalVersion=0.0.0 -o "$build/earlier")
dotnet build tests/Korat.Cli.Tests -o "$build/tests"

sudo useradd --create-home --shell /bin/sh "$user"
uid=$(id -u "$user")
home=$(getent passwd "$user" | cut -d: -f6)
sudo cp -r "$build/tests" "$home/tests"
# As after a way back. Every test first installs the version that it begins with.
sudo install -D "$build/earlier/Korat.Cli" "$home/.local/bin/korat"
sudo install -D "$build/korat/Korat.Cli" "$home/versions/old"
sudo install -D "$build/next/Korat.Cli" "$home/versions/new"
sudo install -D "$build/earlier/Korat.Cli" "$home/versions/earlier"
# For the service itself: systemd gives it nothing from the environment of the tests.
printf 'KORAT_TELEMETRY=0\nNO_PROXY=127.0.0.1,localhost\n' |
  sudo install -D /dev/stdin "$home/.config/environment.d/korat-check.conf"
sudo chown -R "$user:" "$home"
# Ends everything of the user and only then starts again, like the computer. A restart of the one
# unit would remove the user's runtime directory while the new systemd already uses it.
end_session="/usr/bin/systemctl stop user@$uid.service user-runtime-dir@$uid.service"
start_session="/usr/bin/systemctl start user@$uid.service"
echo "$user ALL=(root) NOPASSWD: $end_session, $start_session" | sudo install -m 0440 /dev/stdin "$rights"
sudo loginctl enable-linger "$user" # starts the user's own systemd, as a login does
as_user=(sudo -u "$user" env -i HOME="$home" USER="$user" PATH=/usr/bin:/bin XDG_RUNTIME_DIR="/run/user/$uid")
for _ in $(seq 50); do "${as_user[@]}" systemctl --user is-active --quiet default.target 2> /dev/null && break; sleep 0.2; done
variables=$("${as_user[@]}" systemctl --user show-environment)
if ! grep -qx KORAT_TELEMETRY=0 <<< "$variables" || grep -q "^XDG_CONFIG_HOME=" <<< "$variables"; then
  echo "The service would not get the configuration of $user from systemd:" >&2
  echo "$variables" >&2
  exit 1
fi

"${as_user[@]}" \
  DOTNET_ROOT="$(dirname "$dotnet")" DOTNET_CLI_TELEMETRY_OPTOUT=1 KORAT_TELEMETRY=0 NO_PROXY=127.0.0.1,localhost \
  KORAT_TEST_OLD_PROGRAM="$home/versions/old" KORAT_TEST_NEW_PROGRAM="$home/versions/new" \
  KORAT_TEST_EARLIER_PROGRAM="$home/versions/earlier" \
  KORAT_TEST_SERVICE_PROGRAM="$home/.local/bin/korat" KORAT_TEST_NEW_SESSION="sudo -n $end_session && sudo -n $start_session" \
  sh -c 'cd && exec "$0" test tests/Korat.Cli.Tests.dll --filter FullyQualifiedName~LinuxServiceTests \
    --logger "console;verbosity=normal"' "$dotnet" | tee "$build/results"

for scenario in "${scenarios[@]}"; do
  if ! grep -qF " Passed Korat.Cli.Tests.LinuxServiceTests.$scenario [" "$build/results"; then
    echo "Not checked: $scenario" >&2
    exit 1
  fi
done
