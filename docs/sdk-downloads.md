# Publisher SDK downloads from your Hub

Each hosted or self-managed installation can serve approved libraries from
its own HTTPS origin. An operator stages and signs the SDK catalog separately
from the [CLI catalog](verified-downloads.md). Each can remain available if
the other fails validation. Neither changes an installed SDK.

## Choose a package

In node setup (`/app/nodes/how_to_add`), select **Publisher SDK (for developers)**
to load the catalog. Choose the language and exact version approved for your app.
Choose **Download transfer ZIP** to save the package, manifest and detached
signature together. The browser builds `korat-publisher-{sdk}-{version}-transfer.zip`
without repacking the SDK. For Go and Swift the actual package inside is also
a ZIP. Keep the outer archive intact for verification.

The individual files remain available. Save them in a fresh directory if the
transfer button is missing. The button needs the `Korat-SDK-Signature-SHA256`
response header on `manifest.json`. It identifies the signature for that
catalog snapshot. During a rolling update, a mismatched signature, different
package bytes or an expired catalog stops the transfer. Refresh the catalog
and choose the approved version again.
Only staged entries appear. Ask the operator for platform and dependency compatibility.

You can also use these anonymous HTTPS GET routes on the installation's
origin. Require HTTP 200, validate TLS with your trusted CA and reject
redirects. For offline use, transfer the same three files unchanged.

| Path | Save as |
| --- | --- |
| `/downloads/sdk/v1/manifest.json` | `manifest.json` |
| `/downloads/sdk/v1/manifest.sig` | `manifest.sig` (binary) |
| `/downloads/sdk/v1/artifacts/{sdk}/{version}` | Exact filename below |

For example, `/downloads/sdk/v1/artifacts/go/0.1.0` would return
`publisher-go-v0.1.0.zip` if staged. Substitute the unprefixed version for
`X` in each filename. These are supported formats, with prerequisites from
the linked SDK guides. Examples use local builds and imply no published release.

| SDK | Filename | Consumer prerequisite |
| --- | --- | --- |
| [dotnet](../sdks/dotnet/README.md) | `Korat.Publisher.X.nupkg` | .NET 10 |
| [typescript](../sdks/typescript/README.md) | `korat-ai-publisher-X.tgz` | Node.js 22+, ESM |
| [python](../sdks/python/README.md) | `korat_publisher-X-py3-none-any.whl` | Python 3.11+ |
| [go](../sdks/go/README.md) | `publisher-go-vX.zip` | Go 1.25+ |
| [rust](../sdks/rust/README.md) | `korat-publisher-X.crate` | Rust 1.88+ |
| [swift](../sdks/swift/README.md) | `korat-publisher-swift-X.zip` | Swift tools 6.1, iOS 16+ or macOS 13+ |
| [kotlin](../sdks/kotlin/README.md) | `korat-publisher-kotlin-X.aar` | Android API 26+, compile SDK 36 |

## Verify before installing

Obtain the SDK release public key and intended version through a trusted
channel independent of the download origin. The Hub checks the signature.
The browser checks package size and SHA-256 before saving. It relies on the
Hub for authenticity. Use HTTPS and a browser with Web Crypto support.
The signature covers metadata and package digests. It has no origin field.
Use a reliable UTC clock. Expiry limits replay but cannot identify the latest
release or revoke a previously downloaded copy.

### One transfer ZIP

Bring a trusted copy of [verify.py](../sdks/distribution/verify.py) and its
sibling [stage.py](../sdks/distribution/stage.py) to the destination separately.
Use Python 3.11+ and OpenSSL 3 with a public key supplied independently by
the release operator. For example, run this from the trusted source tree
with the approved .NET version and an output directory that does not exist.

```sh
python3 -IB sdks/distribution/verify.py \
  --bundle /media/korat-publisher-dotnet-0.2.0-transfer.zip \
  --sdk dotnet --version 0.2.0 \
  --public-key /trusted/sdk-public.pem --output ./verified-dotnet-0.2.0
```

Require a successful exit and the expected `Verified` filename. The signature
covers the unchanged manifest inside the ZIP. The verifier checks the catalog
expiry and the selected package's exact name, length and digest before saving
the three files. It does not install software. Keep the approved dependency
mirror separate. Run [the .NET maintenance check](../sdks/dotnet/conformance/offline/README.md)
with both verified versions to rehearse the upgrade and rollback.

### Three individual files

From the directory with the three saved files, run this example as a shell
script with the absolute path to the trusted RSA public PEM as its first
argument. It needs [OpenSSL](https://docs.openssl.org/3.5/man1/openssl-dgst/)
and Python 3.11+. Change the SDK, version and filename together for your release.

```sh
python3 -I - "${1:?Supply the trusted SDK public key path}" <<'PY'
import datetime as dt
import hashlib
import json
import subprocess
import sys
from pathlib import Path

sdk, version = "go", "0.1.0"
package = Path("publisher-go-v0.1.0.zip")

def unique(pairs):
    result = dict(pairs)
    if len(result) != len(pairs):
        raise ValueError("Duplicate JSON property")
    return result

raw = Path("manifest.json").read_bytes()
subprocess.run(["openssl", "dgst", "-sha256", "-verify", sys.argv[1],
                "-signature", "manifest.sig"], input=raw, check=True)
data = json.loads(raw.decode("utf-8"), object_pairs_hook=unique)
fmt = "%Y-%m-%dT%H:%M:%SZ"
expiry = dt.datetime.strptime(data["expiresAt"], fmt).replace(tzinfo=dt.UTC)
if expiry.strftime(fmt) != data["expiresAt"] or expiry <= dt.datetime.now(dt.UTC):
    raise SystemExit("Invalid or expired manifest")
if type(data["schemaVersion"]) is not int or data["schemaVersion"] != 1:
    raise SystemExit("Unsupported manifest")
entry, = [a for a in data["artifacts"] if (a["sdk"], a["version"]) == (sdk, version)]
size = entry["size"]
if type(size) is not int or not 0 < size == package.stat().st_size <= 64 * 1024 * 1024:
    raise SystemExit("Unexpected package size")
if hashlib.sha256(package.read_bytes()).hexdigest() != entry["sha256"]:
    raise SystemExit("Package digest mismatch")
print("Verified", package)
PY
```

Require the final `Verified` line with the expected filename. The script checks
the selected entry and rejects missing or duplicate matches. If the release
changed during download, fetch the whole set again.
If verification keeps failing, stop and contact the operator.

## Install, update or roll back

Use the verified local file with the matching language guide. Keep a copy of
the previous package, signed metadata, dependency lock and app revision.
The Hub serves only the SDK. Supply third-party dependencies from approved
sources. For an isolated install, prepare a complete local mirror or cache
and test a clean consumer with external access disabled.

- **.NET** — add the package to a [local NuGet feed](https://learn.microsoft.com/nuget/hosting-packages/local-feeds).
  Map `Korat.Publisher` to that feed, pin the exact version (for example,
  `Version="[0.1.0]"`) and restore with the approved dependency sources.
- **TypeScript** — use [npm](https://docs.npmjs.com/cli/v11/commands/npm-install/)
  in the app, for example `npm install --offline --ignore-scripts ./korat-ai-publisher-0.1.0.tgz`
  with a populated cache. Include the matching MCP SDK for direct imports.
- **Python** — in a fresh virtual environment with a local wheelhouse, use
  [pip](https://pip.pypa.io/en/stable/cli/pip_install/), for example
  `python -m pip install --no-index --find-links=./wheels ./korat_publisher-0.1.0-py3-none-any.whl`.
- **Go** — extract under `./packages`. In the app's `go.mod`,
  [require and replace](https://go.dev/ref/mod#go-mod-file-replace) the exact
  version with the directory containing the extracted `go.mod`.

  ```go.mod
  require github.com/korat-ai/mcp-hub/sdks/go v0.1.0
  replace github.com/korat-ai/mcp-hub/sdks/go v0.1.0 => ./packages/github.com/korat-ai/mcp-hub/sdks/go@v0.1.0
  ```

- **Rust** — unpack the crate and add the directory containing `Cargo.toml`
  as a path dependency, as in the [sample app](../sdks/conformance/native/Cargo.toml.in).
- **Swift** — unpack and add `sdks/swift` (containing `Package.swift`) as
  a local package. Link the `KoratPublisher` product to the app.
- **Kotlin** — place the AAR in the app module's `libs` directory. Add
  `implementation(files("libs/korat-publisher-kotlin-0.1.0.aar"))` and declare
  the matching [library dependencies](../sdks/kotlin/build.gradle.kts).
  A [direct AAR dependency](https://developer.android.com/studio/projects/android-library)
  requires the app to manage transitive dependencies. Run the
  [standalone Android app check](../sdks/conformance/android/README.md) with
  the verified AAR, the recorded SHA-256 and the approved version.

Check the resolved version, rebuild and run the app's tests against the
[Runbooks fixture](../sdks/conformance/runbooks-v1.json) before promotion.
For updates, repeat with an explicitly approved version and review lockfile
changes. For rollback, restore the previous app revision and dependency lock,
verify the earlier approved SDK against a still-valid catalog, rebuild and
retest. If needed, ask the operator to reissue metadata for that version.
Existing apps never switch versions automatically.

## Stage and activate a catalog

1. **Approve the bytes.** Only a release operator should stage packages.
   Record source revision, toolchain, dependency locks, package identity,
   target platforms and test results. Test installation from each finished
   archive. The [local conformance checks](../sdks/README.md#check-the-archives)
   are a starting point. A new build after testing may have different bytes.
   For Swift and Kotlin, confirm the version from the release record.
   The Swift source zip must preserve the test fixture's relative path.
   From the repository root, set `revision` to the approved commit and
   `archive` to the versioned output path, then test the extracted package.

   ```sh
   git archive --format=zip --output="$archive" "$revision" \
     sdks/swift sdks/conformance/runbooks-v1.json LICENSE
   ```

   For Kotlin, copy
   `sdks/kotlin/build/outputs/aar/korat-publisher-kotlin-release.aar` under
   the versioned name before testing. Publish only material suitable for
   everyone who can reach this origin.
2. **Prepare unsigned files.** From the repository root, run
   [stage.py](../sdks/distribution/stage.py) with Python 3.11+. Use a new output
   directory under an existing trusted parent, regular files with the exact
   names above, and a future UTC expiry appropriate to your release policy.
   Repeat `--package` for each approved pair, including rollback versions.

   ```sh
   python3 sdks/distribution/stage.py \
     --output /srv/releases/sdk-next --expires-at 2030-01-01T00:00:00Z \
     --package go 0.1.0 /srv/tested/publisher-go-v0.1.0.zip \
     --package python 0.1.0 /srv/tested/korat_publisher-0.1.0-py3-none-any.whl
   ```

   The tool sorts entries by SDK and version, then writes `manifest.json`
   and unchanged packages as `<sha256>.blob`. The same files and expiry
   produce the same manifest regardless of argument order.
   It does not check archive contents, test results or provenance. Independently
   compare the manifest with the approved release record before signing.
3. **Sign the exact manifest bytes** in the release signing environment
   using the [detached signature procedure](verified-downloads.md#stage-a-release)
   with a dedicated SDK key. Use RSA (2048–4096 bits), PKCS#1 v1.5 and SHA-256.
   Transfer only the manifest, raw binary `manifest.sig` and blobs to the
   staging directory. Keep private keys out of the repository and the Hub.
4. **Configure each replica** with the same SDK files and public key. The
   staging tool creates a private directory on Unix. When transferring the
   files, grant the Hub identity read and directory traversal access. Mount
   the directory read-only outside the static web root. Restrict writes to
   trusted operators. For an isolated Hub, use the approved offline transfer
   procedure. Provision the key independently of the files.

   | Hub setting | Environment variable | Value |
   | --- | --- | --- |
   | `Korat:Downloads:Sdks:Directory` | `Korat__Downloads__Sdks__Directory` | Absolute directory as seen by the Hub |
   | `Korat:Downloads:Sdks:TrustedPublicKey` | `Korat__Downloads__Sdks__TrustedPublicKey` | Base64 of one DER SubjectPublicKeyInfo RSA public key |

5. **Restart and check** the three routes and node setup on that origin.
   Verify the served bytes against the release record. For updates, expiry
   renewal or withdrawal, stage a replacement catalog and restart all replicas.
   To disable SDK downloads, remove both SDK settings and restart. Leave the
   CLI configuration untouched.

## Validation and availability

The UTF-8 JSON object has exactly `schemaVersion` (integer `1`), `expiresAt`
(UTC whole seconds, `YYYY-MM-DDTHH:MM:SSZ`) and `artifacts` (array). Each
entry has exactly `sdk`, `version`, `size` (positive integer bytes) and
`sha256` (64 lowercase hex digits). Use an SDK identifier from the table
and a stable `major.minor.patch` of at most 64 ASCII characters. No leading
zeroes, `v`, prerelease or build suffixes. Each pair occurs once.
Limits per catalog are 64 KiB of JSON, 1–32 entries, 64 MiB per package
and 128 MiB total across entries.

The Hub validates the whole SDK catalog at startup. One bad entry, signature
or blob makes the SDK catalog unavailable. Missing, invalid or expired
catalogs and unknown pairs return 404. The Hub checks expiry on each request.
It retains verified bytes in memory so later disk edits cannot change responses.
Budget for both catalogs on each replica and restart to pick up changes.
This allows local delivery without registry lookups. A signed catalog alone
cannot establish reproducible builds, platform coverage or a successful
offline install. Those require separate release evidence.
