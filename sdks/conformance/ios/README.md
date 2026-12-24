# iPhone consumer conformance

This standalone SwiftUI fixture links the transferred Swift publisher ZIP into
an arm64 iPhone app with a minimum OS of iOS 16. It registers a typed
`get_runbook` operation with a `readOnlyHint`. The handler accepts only
`release-rollback` and returns the synthetic title
`Synthetic release rollback runbook`. The fixture has no transport,
credentials, enrollment, or dependency on a running service.

## Run locally

Use a Mac with Xcode and its iPhoneOS SDK, Python 3, Git, and ripgrep. The Xcode
toolchain must support the Swift tools version in the archive (6.1 for 0.1.0).
An installed iOS Simulator SDK enables the second compile/link check. A
simulator runtime is unnecessary.

Supply the ZIP from your verified transfer and the SHA-256 recorded during
that verification. For the 0.1.0 transfer rehearsal, run this from the
repository root with the path to the ZIP and the local SwiftPM cache:

```sh
sdks/conformance/ios/check.sh \
  /path/to/korat-publisher-swift-0.1.0.zip \
  b0cebd94ff0bfbf4f8f704b6d4e6b777195622888934509bf4f64eb72a8fe7c6 \
  "$HOME/Library/Caches/org.swift.swiftpm/repositories"
```

The cache must already contain a bare SwiftPM repository holding the pinned
revision for each dependency in the ZIP's `sdks/swift/Package.resolved`. The
script copies only those entries to a new temporary directory, passes the ZIP's
lock file to the app and prohibits network access throughout resolution and
compilation. A missing cache entry stops the check. The build uses the
extracted ZIP as a local package. The check compares the app's full pin set and
each Git checkout's HEAD to the ZIP's lock file.

The script uses SwiftPM’s native build backend with the Xcode toolchain and
passes the selected iOS SDK to both the compiler and the linker. Xcode 27.3
still provides this backend and emits a deprecation warning.

The script links an unsigned executable, places it in
a temporary `Consumer.app`, and checks the Mach-O architecture, executable
type, device/simulator platform, minimum OS, SDK version, SwiftUI linkage, and
defined publisher SDK symbols. The negative controls reject an arm64 macOS
executable and reject an iPhoneOS executable with the expected platform and
SDK headers but without publisher SDK linkage. The script removes the working
directory on exit. Redirect its output to retain the run evidence.

## Observed result

With Xcode 27.3 (27C47) and Swift 6.4.4, the verified 0.1.0 ZIP linked in both
arm64 app builds. The device Mach-O reported `IOS` and the simulator Mach-O
reported `IOSSIMULATOR`, each with minimum OS 16.0 and SDK 27.3. Both
executables contained the typed publisher initializer and the session
initializer, linked SwiftUI, and had no `LC_CODE_SIGNATURE`. All seven
dependency pins matched in both builds. Both executable negative controls
were rejected as expected.

## Scope

This is a compile and link check. Runtime execution on a simulator or a
physical iPhone, a live tool call, enrollment, signing and distribution, and
service interoperability are outside its scope.
