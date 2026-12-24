# Android consumer conformance

The standalone Android app imports the verified publisher AAR as a file
dependency. Its activity constructs a typed, read-only `get_runbook` tool
with Kotlin serialization. The handler accepts `release-rollback` and returns
`Synthetic release rollback runbook`. The sample also compiles a session
attachment method for a caller-supplied `AdmittedMcpChannel`.

## Prerequisites

- JDK 21, Gradle 9.5.1 and Python 3.11 or later on macOS or Linux.
- Android SDK platform 36 and build tools 36.0.0, including `aapt` and
  `dexdump`. Accept the SDK licenses during setup and set `ANDROID_HOME`.
- A dedicated, writable `GRADLE_USER_HOME` with a complete cache for the app's
  Gradle plugins and dependencies. Use a cache prepared for the build OS and
  toolchain.
- An AAR from an [independently verified transfer](../../../docs/sdk-downloads.md#one-transfer-zip),
  its approved version, and the SHA-256 recorded during that verification.

For an empty cache, stage a separate copy of the app in a directory that does
not exist, outside this checkout. Populate the cache once using approved
dependency sources or your organization's mirror. These commands assume
`JAVA_HOME`, `ANDROID_HOME` and `GRADLE_USER_HOME` are set and that
`aar`, `expected_sha256` and `version` hold the three verified inputs.

```sh
warm_dir="$(mktemp -d)"
python3 -IB sdks/conformance/android/stage.py \
  "$aar" "$expected_sha256" "$version" "$warm_dir/app"
gradle --no-daemon --no-build-cache -Pkotlin.compiler.execution.strategy=in-process \
  -p "$warm_dir/app" :app:assembleRelease
```

## Run the offline check

From the repository root, run the check with the prepared cache.

```sh
sdks/conformance/android/check.sh "$aar" "$expected_sha256" "$version"
```

The check matches the AAR filename to the approved version, compares the
separately supplied SHA-256 to the exact bytes it stages, and checks the AAR
layout and publisher classes. It creates a clean Gradle project outside the
checkout and uses the AAR as its only publisher dependency. Gradle uses
`--offline` for every build and fails if a required cache entry is missing.
Run the command with your environment's network isolation if you need
process-level evidence. Gradle needs local loopback for build IPC.

The verifier checks the unsigned release APK's manifest for API 26 minimum,
API 36 target and the sample launcher. It disassembles the DEX files to check
the publisher and activity definitions, typed tool creation from the
activity, and the session attachment call. Input controls change the hash
and the filename separately. The APK controls keep the same manifest and
replace the typed consumer with a simple activity. One includes the publisher
AAR and the other omits it. Both must fail inspection for their expected
reason, even though they contain strings naming the SDK.

The check cleans up its temporary builds on exit. Redirect its output to
retain the run evidence.

## Continuous integration

The [SDK workflow](../../../.github/workflows/test-publisher-sdks.yml) tests
the Android library and packages a local AAR with a fixture version. It
populates a fresh Gradle home with a separate application build. The same
offline check then builds a new consumer using the local AAR and its recorded
digest. Authenticating a customer's transfer is a separate step.

## Observed result

The verified 0.1.0 transfer AAR built on macOS with JDK 21, Gradle 9.5.1 and
Android build tools 36.0.0 using a prepared cache and a loopback-only network
sandbox. The release APK had minimum API 26 and target API 36, no embedded
signature, and the expected activity and publisher class definitions. DEX
inspection found the calls to the typed tool and session APIs. The wrong
hash, wrong filename, missing publisher SDK and missing typed consumer call
were each rejected.

## Scope

The check covers artifact identity, compilation and APK packaging. Runtime
tool behavior, activity lifecycle, device enrollment, session admission, live
MCP, signed APK distribution and APK byte reproducibility require separate
verification.
