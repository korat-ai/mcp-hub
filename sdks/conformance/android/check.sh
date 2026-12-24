#!/bin/bash
set -euo pipefail
umask 077

if [[ $# -ne 3 ]]; then
    echo "Usage: $0 VERIFIED_AAR EXPECTED_SHA256 APPROVED_VERSION" >&2
    exit 2
fi
: "${ANDROID_HOME:?Set ANDROID_HOME to the installed SDK}"
: "${GRADLE_USER_HOME:?Set GRADLE_USER_HOME to the prepared Gradle home}"

here="$(cd "$(dirname "$0")" && pwd)"
scratch="$(mktemp -d "${TMPDIR:-/tmp}/android-consumer.XXXXXXXX")"
trap 'rm -rf "$scratch"' EXIT
build_tools="$ANDROID_HOME/build-tools/36.0.0"
apk="app/build/outputs/apk/release/app-release-unsigned.apk"

stage() {
    python3 -IB "$here/stage.py" "$@"
}

build() {
    local app="$1"
    shift
    gradle --offline --no-daemon --no-build-cache --console=plain --max-workers=2 \
        -Pkotlin.compiler.execution.strategy=in-process -p "$app" :app:assembleRelease "$@"
}

verify() {
    python3 -IB "$here/verify-apk.py" "$1" "$build_tools"
}

expect_rejection() {
    local reason="$1"
    shift
    if "$@" >"$scratch/control.log" 2>&1; then
        echo "Unexpected control success, expected: $reason" >&2
        exit 1
    fi
    cat "$scratch/control.log"
    if [[ $(<"$scratch/control.log") != *"$reason"* ]]; then
        echo "Unexpected control failure, expected: $reason" >&2
        exit 1
    fi
}

stage "$1" "$2" "$3" "$scratch/app"

# Each input control must stop at staging, before Gradle can consume any bytes.
first_digit=0
if [[ "$2" == 0* ]]; then
    first_digit=1
fi
expect_rejection "AAR SHA-256 mismatch" stage "$1" "$first_digit${2:1}" "$3" "$scratch/control"
cp "$scratch/app/app/libs/publisher.aar" "$scratch/wrong-name.aar"
expect_rejection "Expected transfer AAR name" stage "$scratch/wrong-name.aar" "$2" "$3" "$scratch/control"
test ! -e "$scratch/control"

cp -R "$scratch/app" "$scratch/control"
cp "$here/ControlActivity.kt" "$scratch/control/app/src/main/java/ai/korat/conformance/android/MainActivity.kt"

build "$scratch/app"
verify "$scratch/app/$apk"

# Both controls retain the same packaging, API levels and launcher identity.
build "$scratch/control"
expect_rejection "APK missing consumer call: rollbackTool ->" verify "$scratch/control/$apk"

build "$scratch/control" -PconformanceWithoutSdk
expect_rejection "APK missing SDK definitions" verify "$scratch/control/$apk"

echo "Android consumer build and negative controls passed."
