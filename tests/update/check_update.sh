#!/usr/bin/env bash
# Updates korat, as it is released, while it runs, with a release that this machine makes up. The
# steps are in tests/Korat.Cli.Tests/UpdateTests.cs and ConnectorSetupTests.cs.
#
# Every step has a home directory of its own. On Windows install.ps1 also writes that directory to the
# PATH of the user, and the machine trusts the certificate of the release during a step. So run it
# there only on a machine that is thrown away, as an administrator. It needs a .NET SDK.
set -euo pipefail

cd "$(dirname "$0")/../.."
case "$(uname -s)/$(uname -m)" in
  Linux/x86_64) platform=linux-x64 program=Korat.Cli steps=24 ;;
  Linux/aarch64) platform=linux-arm64 program=Korat.Cli steps=24 ;;
  MINGW64*/x86_64) platform=win-x64 program=Korat.Cli.exe steps=43 ;;
  *) echo "Not for this system." >&2; exit 2 ;;
esac
if [ "$platform" = win-x64 ] && [ "${GITHUB_ACTIONS:-}" != true ] && [ "${1:-}" != --throw-away-machine ]; then
  echo "This changes the PATH of the user and the certificates of the machine. On a machine that is thrown away: $0 --throw-away-machine" >&2
  exit 2
fi

build=$(mktemp -d)
trap 'rm -rf "$build"' EXIT
publish() {
  dotnet publish apps/Korat.Cli -c Release -r "$platform" --self-contained -p:PublishSingleFile=true \
    -p:PublishTrimmed=true "-p:Version=$1" "-p:InformationalVersion=$1+0000000" "${@:2}" -o "$build/$1"
}
publish 0.0.1
# The next version is never as long as the one before. Here its symbols make the difference.
publish 0.0.2 -p:DebugType=embedded

if [ "$platform" = win-x64 ]; then build=$(cygpath -m "$build"); fi
export KORAT_TEST_OLD_PROGRAM="$build/0.0.1/$program" KORAT_TEST_NEW_PROGRAM="$build/0.0.2/$program"
dotnet build tests/Korat.Cli.Tests -v q
failed=0
for i in $(seq "$REPEAT"); do
  dotnet test tests/Korat.Cli.Tests --no-build --filter "$FILTER" --logger 'console;verbosity=normal' > "$build/results" || { failed=$((failed+1)); grep -v Passed "$build/results" | head -60; }
  if [ "$i" = 1 ]; then cat "$build/results"; fi
done
echo "failed $failed of $REPEAT"
