# Verified CLI downloads from your Hub

For release operators staging CLI archives and readers verifying a specific version on a connected or isolated network. [#18](https://github.com/korat-ai/mcp-hub/issues/18)

For libraries to embed in an application, see [Publisher SDK downloads](sdk-downloads.md).
Each catalog has its own staging directory, trust key, signed manifest and routes.
They can be enabled, updated or withdrawn independently. CLI selection uses a
version tag and platform. SDK selection uses a language and exact stable version.

## Stage a release

1. Take only CLI archives which passed release testing for that version and platform. Verify the native publisher signature and applicable notarization policy before staging Windows or macOS builds. The existing release process documents ad-hoc macOS signatures and unsigned Windows builds. [CLI release pipeline](dev/cli.md#8-distribution-pipeline)
2. Record the exact byte length and lowercase hex SHA-256 of each finished archive. Put each archive in the staging directory as `<sha256>.blob`, with its bytes unchanged. Keep a previous known-good version in the catalog if operators need to roll back.
3. Write `manifest.json` as UTF-8 JSON with the fields below. Sign those exact bytes with the release team's RSA private key. Retain the private key in the release signing environment and transfer only the public key, manifest, detached signature, and blobs.
4. In Hub configuration, set `Korat__Downloads__Directory` to the absolute staging directory outside the static web root. Make it writable only to trusted release operators and mount it read-only in the Hub. Set `Korat__Downloads__TrustedPublicKey` to the base64 encoding of the public key in DER SubjectPublicKeyInfo format. Provision the key through a trusted configuration channel separate from the staged files and download origin.
5. Start or restart the Hub. The catalog activates only after every entry passes validation. Apply the same catalog and trust key to every Hub replica that serves this origin. For an isolated Hub, transfer the staging files and provision the trust key using your existing offline transfer procedure. Catalog loading and HTTP responses use the local staging files and require no fetch from a vendor or another origin.

The release signing environment can create the detached signature with OpenSSL. `manifest.sig` is raw binary RSA-PKCS#1 v1.5 with SHA-256. Supported public key sizes range from 2048 to 4096 bits.

```sh
openssl dgst -sha256 -sign "$RELEASE_PRIVATE_KEY" -out manifest.sig manifest.json
openssl pkey -pubin -in release-public.pem -outform DER | openssl base64 -A
```

Example manifest shape with placeholder metadata. Supply the actual size, hash, and release expiry for the staged archives.

```json
{
  "schemaVersion": 1,
  "expiresAt": "2030-02-01T12:00:00Z",
  "artifacts": [
    {
      "version": "v1.2.3",
      "platform": "linux-x64",
      "size": 12345678,
      "sha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
    }
  ]
}
```

- `expiresAt` is UTC to whole seconds with a literal `Z`. Keep clocks accurate and stage a fresh signed manifest before this time. An expired catalog becomes unavailable even if the Hub stays up.
- `version` uses `vMAJOR.MINOR.PATCH` with no leading zeroes. An optional lowercase alphanumeric prerelease suffix can have dot- or hyphen-separated parts. Tags are at most 64 characters and selected by exact match.
- `platform` must be `darwin-arm64`, `darwin-x64`, `linux-arm64`, `linux-x64`, or `win-x64`. A `(version, platform)` pair may appear once. Unix archives download as `korat-cli-<version>-<platform>.tar.gz`, and Windows archives as `korat-cli-<version>-win-x64.zip`.
- Each `size` is a positive integer in bytes. Limits are 64 KiB for the manifest, 32 entries, 64 MiB per file, and 128 MiB across entries. The Hub keeps the verified bytes in memory until restart so later disk edits cannot change the payload served. A new catalog requires a restart.

The optional endpoints are anonymous so a new client can retrieve the release before signing in. If the catalog is absent, invalid, or expired, the download endpoints return 404. Unknown version and platform combinations also return 404. Distribute only archives permitted for anyone who can reach the serving origin.

## Retrieve and verify

Get the Hub HTTPS URL and release public key through your operator. Choose the exact version and platform before downloading. Use HTTPS with a CA you trust, including your organization's CA for an internal origin. Fetch these fixed routes from that origin without following redirects.

| Route | Contents |
| --- | --- |
| `/downloads/v1/manifest.json` | Original signed JSON bytes |
| `/downloads/v1/manifest.sig` | Detached binary signature |
| `/downloads/v1/artifacts/{version}/{platform}` | Verified archive attachment |

For example, save the following commands as a shell script and supply your Hub's HTTPS origin as the first argument and the absolute path to the independently provisioned public PEM as the second. The example requires `curl`, `jq`, and OpenSSL. It downloads and checks a Linux x64 archive without executing it.

```sh
set -eu
hub_origin=${1%/}
release_public_pem=$2
version=v1.2.3
platform=linux-x64
cd "$(mktemp -d)"

fetch200() {
    status=$(curl --silent --show-error --proto '=https' --output "$2" \
        --write-out '%{http_code}' "$hub_origin$1") || return
    test "$status" = 200
}

fetch200 /downloads/v1/manifest.json manifest.json
fetch200 /downloads/v1/manifest.sig manifest.sig
openssl dgst -sha256 -verify "$release_public_pem" -signature manifest.sig manifest.json

now=$(date -u +'%Y-%m-%dT%H:%M:%SZ')
entry=$(jq -ce --arg version "$version" --arg platform "$platform" --arg now "$now" '
    select(.schemaVersion == 1 and .expiresAt > $now)
    | [.artifacts[] | select(.version == $version and .platform == $platform)]
    | select(length == 1) | .[0]
' manifest.json)
digest=$(printf '%s' "$entry" | jq -er '.sha256 | select(test("^[0-9a-f]{64}$"))')
size=$(printf '%s' "$entry" | jq -er '.size | select(type == "number" and . > 0)')

archive="korat-cli-$version-$platform.tar.gz"
fetch200 "/downloads/v1/artifacts/$version/$platform" "$archive"
test "$(wc -c < "$archive" | awk '{print $1}')" = "$size"
test "$(openssl dgst -sha256 -r "$archive" | awk '{print $1}')" = "$digest"
printf 'Verified archive at %s/%s\n' "$PWD" "$archive"
```

If a staged release changes while you retrieve the manifest, signature, or archive, fetch the whole set again and require every check to succeed. For an offline client with no connection to the internal Hub, transfer those same files and the independently provisioned public key, then perform the signature, freshness, exact version and platform, size, and digest checks locally. Select an earlier version explicitly when rolling back to a known-good archive.

TLS authenticates the Hub and protects transport. The manifest signature authenticates the metadata, and SHA-256 binds its selected entry to the exact archive bytes. The expiry limits how long a previously signed catalog can be accepted. Pin the intended release version independently of the catalog. OS publisher checks protect the installer or executable under the platform's trust policy. Follow that policy before executing anything from the archive.

This increment provides artifact delivery and verification. Release automation, reproducible-build evidence, publisher signing, real package installation and rollback, and an end-to-end install on an isolated machine remain release acceptance work. Existing installer and updater entry points continue using their current release mechanism.
