"""Prepare an unsigned publisher SDK catalog from tested release packages."""

import argparse
from datetime import UTC, datetime
import hashlib
import json
from pathlib import Path
import re
import stat
import sys

FILENAMES = {
    "dotnet": "Korat.Publisher.{}.nupkg",
    "typescript": "korat-ai-publisher-{}.tgz",
    "python": "korat_publisher-{}-py3-none-any.whl",
    "go": "publisher-go-v{}.zip",
    "rust": "korat-publisher-{}.crate",
    "swift": "korat-publisher-swift-{}.zip",
    "kotlin": "korat-publisher-kotlin-{}.aar",
}
VERSION = re.compile(r"(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2}")
MAX_PACKAGE = 64 * 1024 * 1024
MAX_TOTAL = 128 * 1024 * 1024


def prepare(packages, expires_at, now):
    try:
        expires = datetime.strptime(expires_at, "%Y-%m-%dT%H:%M:%SZ").replace(tzinfo=UTC)
    except ValueError:
        raise ValueError("Expected a UTC expiry in YYYY-MM-DDTHH:MM:SSZ format.") from None
    if expires.isoformat().replace("+00:00", "Z") != expires_at or expires <= now:
        raise ValueError("Use a future UTC expiry in YYYY-MM-DDTHH:MM:SSZ format.")
    if not 1 <= len(packages) <= 32:
        raise ValueError("Choose between 1 and 32 packages.")

    # Retain the same bounded bytes we hash, regardless of later changes to the inputs.
    entries = {}
    blobs = {}
    total = 0
    for sdk, version, source in packages:
        if sdk not in FILENAMES:
            raise ValueError(f"Supported SDKs: {', '.join(FILENAMES)}.")
        if len(version) > 64 or not VERSION.fullmatch(version):
            raise ValueError("Use a stable major.minor.patch version without a prefix.")
        if (sdk, version) in entries:
            raise ValueError(f"Duplicate package for {sdk} {version}.")
        path = Path(source)
        expected = FILENAMES[sdk].format(version)
        if path.name != expected:
            raise ValueError(f"Expected {expected}.")
        info = path.lstat()
        if not stat.S_ISREG(info.st_mode) or not 1 <= info.st_size <= MAX_PACKAGE:
            raise ValueError(f"Expected a regular nonempty file of at most 64 MiB for {expected}.")
        total += info.st_size
        if total > MAX_TOTAL:
            raise ValueError("Packages exceed the combined 128 MiB limit.")
        with path.open("rb") as stream:
            data = stream.read(info.st_size + 1)
        if len(data) != info.st_size:
            raise ValueError(f"Size changed while reading {expected}.")
        digest = hashlib.sha256(data).hexdigest()
        entries[sdk, version] = dict(sdk=sdk, version=version, size=len(data), sha256=digest)
        blobs[digest + ".blob"] = data

    # Reordering the command-line arguments must not change the signed bytes.
    manifest = dict(schemaVersion=1, expiresAt=expires_at,
                    artifacts=[entries[key] for key in sorted(entries)])
    files = {**blobs, "manifest.json": (json.dumps(manifest, indent=2) + "\n").encode("utf-8")}
    return files


def stage(output, files):
    output.mkdir(mode=0o700)
    created = []
    try:
        # Publish manifest.json last. Never replace an existing catalog or sign here.
        for name, data in files.items():
            path = output / name
            with path.open("xb") as stream:
                created.append(path)
                stream.write(data)
    except BaseException:
        for path in reversed(created):
            path.unlink(missing_ok=True)
        output.rmdir()
        raise


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--output", type=Path, required=True, help="A new directory under a trusted parent")
    parser.add_argument("--expires-at", required=True, help="UTC timestamp, e.g. 2030-01-01T00:00:00Z")
    parser.add_argument("--package", metavar=("SDK", "VERSION", "PATH"), nargs=3, required=True,
                        action="append", help="Repeat for each tested version")
    args = parser.parse_args()
    try:
        files = prepare(args.package, args.expires_at, datetime.now(UTC))
        stage(args.output, files)
    except (ValueError, OSError) as error:
        sys.exit(f"Staging failed: {error}")
    print(f"Staged {len(args.package)} packages. Review and sign manifest.json separately.")


if __name__ == "__main__":
    main()
