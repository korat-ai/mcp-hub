#!/bin/bash
# Usage: check.sh VERIFIED_ZIP VERIFIED_SHA256 SWIFTPM_REPOSITORY_CACHE
set -euo pipefail
umask 077

if [[ $# -ne 3 ]]; then
    echo "Usage: $0 VERIFIED_ZIP VERIFIED_SHA256 SWIFTPM_REPOSITORY_CACHE" >&2
    exit 2
fi

here="$(cd "$(dirname "$0")" && pwd)"
cache="$(cd "$3" && pwd)"
temp_root="$(cd "${TMPDIR:-/tmp}" && pwd)"
scratch="$(mktemp -d "$temp_root/ios-consumer.XXXXXXXX")"
trap 'rm -rf "$scratch"' EXIT
mkdir -p "$scratch"/{home,tmp,app}

# Work on a private copy. Only extract the bytes that passed the trusted digest.
cp "$1" "$scratch/input.zip"
digest="$(shasum -a 256 "$scratch/input.zip" | awk '{print $1}')"
if [[ "$digest" != "$2" ]]; then
    echo "Swift ZIP SHA-256 mismatch: $digest" >&2
    exit 1
fi
printf 'Swift ZIP SHA-256 %s\n' "$digest"
unzip -q "$scratch/input.zip" -d "$scratch/app/vendor"

offline() {
    env HOME="$scratch/home" CFFIXED_USER_HOME="$scratch/home" TMPDIR="$scratch/tmp" \
        GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null GIT_TERMINAL_PROMPT=0 \
        sandbox-exec -p '(version 1)(allow default)(deny network*)' "$@"
}

cd "$scratch/app"
mkdir -p Sources/Consumer
cp "$here/Package.swift" .
cp "$here/Consumer.swift" Sources/Consumer/
archive_lock="$PWD/vendor/sdks/swift/Package.resolved"
lock="$PWD/Package.resolved"
cp "$archive_lock" "$lock"
offline python3 "$here/pins.py" seed "$archive_lock" "$cache" "$scratch/cache"

build() {
    local sdk="$1" triple="$2"
    shift 2
    local sdk_path swift
    swift="$(offline xcrun --find swift)"
    sdk_path="$(offline xcrun --sdk "$sdk" --show-sdk-path)"
    # Pass the selected Apple SDK to both the Swift compiler and Clang link driver.
    # SwiftPM's sandbox cannot nest within the outer network sandbox.
    offline env -u SDKROOT "$swift" build --build-system native \
        --disable-sandbox --disable-automatic-resolution \
        --cache-path "$scratch/cache" --config-path "$scratch/config" \
        --security-path "$scratch/security" --scratch-path "$scratch/build" \
        --disable-index-store --jobs 2 --triple "$triple" --sdk "$sdk_path" \
        -Xswiftc -gnone -Xswiftc -Xclang-linker -Xswiftc -isysroot \
        -Xswiftc -Xclang-linker -Xswiftc "$sdk_path" -Xlinker -no_adhoc_codesign "$@"
}

bundle_app() {
    local sdk="$1" triple="$2" platform="$3"
    local bundle="$scratch/$sdk/Consumer.app" binary_dir
    build "$sdk" "$triple" --product Consumer
    binary_dir="$(build "$sdk" "$triple" --show-bin-path)"
    mkdir -p "$bundle"
    cp "$binary_dir/Consumer" "$bundle/Consumer"
    cp "$here/Info.plist" "$bundle/Info.plist"
    plutil -insert CFBundleSupportedPlatforms -json "[\"$platform\"]" "$bundle/Info.plist"
}

verify_platform() {
    local executable="$1" platform="$2" sdk_version="$3" metadata
    metadata="$(offline xcrun vtool -show-build "$executable")" || return 1
    printf '%s\n' "$metadata"
    if [[ "$(awk '$1 == "platform" { print $2 }' <<< "$metadata")" != "$platform" ]]; then
        echo "Expected Mach-O platform $platform" >&2
        return 1
    fi
    if ! awk -v version="$sdk_version" '
        function normalize(version) {
            while (version ~ /\.0$/) sub(/\.0$/, "", version)
            return version
        }
        $1 == "minos" && normalize($2) == "16" { minimum = 1 }
        $1 == "sdk" && normalize($2) == normalize(version) { sdk = 1 }
        END { exit !(minimum && sdk) }
    ' <<< "$metadata"; then
        echo "Expected minimum iOS 16.0 and SDK $sdk_version" >&2
        return 1
    fi
}

verify_sdk_linkage() {
    # The SwiftPM product is linked statically. Look for defined SDK symbols.
    offline xcrun nm -jU "$1" | offline xcrun swift-demangle > "$scratch/symbols" || return 1
    if ! rg -m 1 '^KoratPublisher\.PublishedTool\.init.*\(definition: MCP\.Tool, handler:' "$scratch/symbols" ||
       ! rg -m 1 'KoratPublisher\.PublisherSession\.init\(' "$scratch/symbols"; then
        echo "Missing linked publisher SDK symbols" >&2
        return 1
    fi
}

verify_app() {
    local sdk="$1" platform="$2" executable="$scratch/$1/Consumer.app/Consumer"
    test "$(offline xcrun lipo -archs "$executable")" = arm64
    offline xcrun otool -hv "$executable" > "$scratch/headers"
    rg -w 'EXECUTE' "$scratch/headers"
    verify_platform "$executable" "$platform" "$(offline xcrun --sdk "$sdk" --show-sdk-version)"
    offline xcrun otool -l "$executable" > "$scratch/load-commands"
    if rg -q 'cmd LC_CODE_SIGNATURE' "$scratch/load-commands"; then
        echo "App executable has a code signature" >&2
        exit 1
    fi
    echo "No code signature in $sdk executable"
    offline xcrun otool -L "$executable" > "$scratch/libraries"
    rg '/SwiftUI\.framework/SwiftUI' "$scratch/libraries"
    verify_sdk_linkage "$executable"
    offline python3 "$here/pins.py" audit "$archive_lock" "$lock" "$scratch/build"
}

offline xcodebuild -version
bundle_app iphoneos arm64-apple-ios16.0 iPhoneOS
verify_app iphoneos IOS

echo 'int main(void) { return 0; }' > "$scratch/control.c"
device_sdk="$(offline xcrun --sdk iphoneos --show-sdk-version)"
offline xcrun --sdk macosx clang -arch arm64 -Wl,-no_adhoc_codesign \
    "$scratch/control.c" -o "$scratch/mac-control"
if verify_platform "$scratch/mac-control" IOS "$device_sdk" > "$scratch/mac.log" 2>&1; then
    echo "Accepted the macOS negative control as iOS" >&2
    exit 1
fi
rg 'platform MACOS' "$scratch/mac.log"
rg 'Expected Mach-O platform IOS' "$scratch/mac.log"
echo "macOS executable rejected by device platform check"

# The platform and SDK headers alone must not pass the publisher linkage check.
offline xcrun --sdk iphoneos clang -target arm64-apple-ios16.0 \
    -isysroot "$(offline xcrun --sdk iphoneos --show-sdk-path)" -Wl,-no_adhoc_codesign \
    "$scratch/control.c" -o "$scratch/ios-control"
verify_platform "$scratch/ios-control" IOS "$device_sdk"
if verify_sdk_linkage "$scratch/ios-control" > "$scratch/linkage.log" 2>&1; then
    echo "Accepted the iOS negative control without the publisher SDK" >&2
    exit 1
fi
rg 'Missing linked publisher SDK symbols' "$scratch/linkage.log"
echo "iOS executable without the publisher SDK rejected by linkage check"

if offline xcrun --sdk iphonesimulator --show-sdk-path > /dev/null 2>&1; then
    bundle_app iphonesimulator arm64-apple-ios16.0-simulator iPhoneSimulator
    verify_app iphonesimulator IOSSIMULATOR
else
    echo "Simulator build skipped: iphonesimulator SDK unavailable"
fi
